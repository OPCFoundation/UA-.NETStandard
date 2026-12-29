// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The session and the authorization epoch a delivery on behalf of a request (such as
    /// condition refresh) is admitted for. An event is queued only while the subscriber's
    /// session and authorization are still these, so events collected for one user never
    /// reach the queue after the session changed to another.
    /// </summary>
    internal sealed class EventDeliveryAdmission
    {
        /// <summary>
        /// Creates the admission of a request.
        /// </summary>
        public EventDeliveryAdmission(ISession? session, NotificationAuthorization? authorization)
        {
            Session = session;
            Authorization = authorization;
            BindsRequest = true;
        }

        private EventDeliveryAdmission(RootRestrictionSnapshot roots)
        {
            Roots = roots;
        }

        /// <summary>
        /// The admission of <paramref name="context"/>.
        /// </summary>
        public static EventDeliveryAdmission From(OperationContext context)
        {
            return new EventDeliveryAdmission(context.Session, context.NotificationAuthorization);
        }

        /// <summary>
        /// An admission bound to no request that holds only while the root notifier
        /// restrictions <paramref name="roots"/> a registration was chosen by are unchanged.
        /// </summary>
        public static EventDeliveryAdmission ForRoots(RootRestrictionSnapshot roots)
        {
            return new EventDeliveryAdmission(roots);
        }

        /// <summary>The session of the request.</summary>
        public ISession? Session { get; }

        /// <summary>The authorization epoch of the request.</summary>
        public NotificationAuthorization? Authorization { get; }

        /// <summary>Whether the admission is bound to the session and epoch of a request.</summary>
        public bool BindsRequest { get; }

        /// <summary>
        /// The root notifier restrictions the delivering registration was chosen by, if it
        /// was chosen among several.
        /// </summary>
        public RootRestrictionSnapshot? Roots { get; }
    }

    /// <summary>
    /// The access restrictions of the root notifiers an all-events registration was chosen
    /// among, the effective restrictions they had for the subscriber and the generation of the
    /// namespace defaults, when it was chosen. A change of any after the choice (for example
    /// during the awaited role check) can make another root the stricter one, so an event is
    /// then not queued through the chosen one.
    /// </summary>
    internal sealed class RootRestrictionSnapshot
    {
        /// <summary>
        /// Captures the current restrictions of <paramref name="roots"/>. Taken before the
        /// namespace defaults are read, so a change while they are read is seen.
        /// </summary>
        public RootRestrictionSnapshot(
            IServerInternal server,
            IEventMonitoredItem monitoredItem,
            IReadOnlyList<NodeState> roots)
        {
            m_server = server;
            m_monitoredItem = monitoredItem;
            m_generation = NamespaceDefaultPermissionReader.Generation;
            m_roots = new NodeState[roots.Count];
            m_restrictions = new AccessRestrictionType?[roots.Count];
            m_effective = new AccessRestrictionType[roots.Count];
            for (int ii = 0; ii < roots.Count; ii++)
            {
                m_roots[ii] = roots[ii];
                m_restrictions[ii] = roots[ii].AccessRestrictions;
            }
        }

        /// <summary>
        /// Records the effective restrictions the choice was made with, one per root.
        /// </summary>
        public void Complete(AccessRestrictionType[] effective)
        {
            Array.Copy(effective, m_effective, m_effective.Length);
        }

        /// <summary>
        /// Whether no root's AccessRestrictions and no namespace default changed since capture.
        /// A default that a read callback supplies is not versioned, so the defaults of roots
        /// that inherit them are read again with the subscriber context, without awaiting: a
        /// default that cannot be read so, or that reads differently, fails the check.
        /// </summary>
        public bool IsCurrent()
        {
            if (NamespaceDefaultPermissionReader.Generation != m_generation)
            {
                return false;
            }
            for (int ii = 0; ii < m_roots.Length; ii++)
            {
                if (m_roots[ii].AccessRestrictions != m_restrictions[ii])
                {
                    return false;
                }
            }
            OperationContext? context = null;
            try
            {
                ServerSystemContext? systemContext = null;
                for (int ii = 0; ii < m_roots.Length; ii++)
                {
                    if (m_restrictions[ii].HasValue)
                    {
                        continue;
                    }
                    context ??= MonitoredReadAuthorization.CreateContext(m_monitoredItem);
                    systemContext ??= new ServerSystemContext(m_server, context);
                    NamespaceDefaultPermissions defaults = NamespaceDefaultPermissionReader.Read(
                        m_server, systemContext, m_roots[ii].NodeId.NamespaceIndex);
                    if (ServiceResult.IsBad(defaults.Status) ||
                        defaults.DefaultAccessRestrictions != m_effective[ii])
                    {
                        return false;
                    }
                }
            }
            finally
            {
                context?.Dispose();
            }
            return true;
        }

        private readonly IServerInternal m_server;
        private readonly IEventMonitoredItem m_monitoredItem;
        private readonly NodeState[] m_roots;
        private readonly AccessRestrictionType?[] m_restrictions;
        private readonly AccessRestrictionType[] m_effective;
        private readonly long m_generation;
    }

    /// <summary>
    /// The one event fan-out engine of the server. Every entry point that queues an event on
    /// event monitored items goes through it, so each applies the same checks: the audit gate,
    /// the subscriber's session and identity, the notifier's access restrictions and
    /// <see cref="PermissionType.ReceiveEvents"/> on the EventType and the SourceNode
    /// (Part 3 §8.55). Audit events therefore stay SecurityAdmin-only on every path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An event reported on a notifier reaches its items through the notifier's
    /// <see cref="MonitoredNode2"/> channel and consumer. The other entry points
    /// (<see cref="EventManager.ReportEventAsync"/> and condition refresh) deliver on the
    /// caller through <see cref="DeliverAsync(IServerInternal, IAsyncNodeManager, IFilterTarget, IList{IEventMonitoredItem}, CancellationToken)"/>,
    /// which hands every item to the <see cref="MonitoredNode2"/> of the notifier it monitors.
    /// That shares the filter evaluation of items with an equal filter and the cached
    /// permission verdicts with the channel path.
    /// </para>
    /// <para>
    /// An item that monitors no notifier of this server (for example an item of another
    /// implementation) gets the checks that do not depend on a notifier. A session that no
    /// SessionManager created gets no grants on either path.
    /// </para>
    /// </remarks>
    internal static class EventDeliveryEngine
    {
        /// <summary>
        /// Whether <paramref name="target"/> is an audit event, or a snapshot of one.
        /// </summary>
        public static bool IsAuditEvent(IFilterTarget target)
        {
            return target is AuditEventState ||
                (target is InstanceStateSnapshot snapshot && snapshot.Handle is AuditEventState);
        }

        /// <summary>
        /// Whether an audit event may be delivered to <paramref name="monitoredItem"/>: auditing
        /// is on and the subscriber's accepted endpoint is confidential.
        /// </summary>
        public static bool IsAuditEventVisible(IServerInternal? server, IEventMonitoredItem monitoredItem)
        {
            return server is { Auditing: true } &&
                MonitoredReadAuthorization.IsConfidential(
                    MonitoredReadAuthorization.GetEndpoint(monitoredItem.Session));
        }

        /// <summary>
        /// Whether <paramref name="session"/> is set but was not created by a SessionManager.
        /// Such a session gets no grants.
        /// </summary>
        public static bool IsUnknownSession(ISession? session)
        {
            return session is not null && Session.Resolve(session) is null;
        }

        /// <summary>
        /// Combines the session and authorization a permission verdict was computed for with
        /// the admission of the request: without an admission the verdict's are used; with
        /// one, the verdict must be for the same session and authorization epoch. Either way
        /// the authorization must still be current: a receiver that is not an
        /// <see cref="EventMonitoredItem"/> has no admission check of its own when queuing, so
        /// a revocation during the permission check must not let a stale approval through.
        /// An admission that holds root restrictions also requires them to be unchanged.
        /// </summary>
        public static bool TryAdmit(
            EventDeliveryAdmission? admission,
            ISession? session,
            NotificationAuthorization? authorization,
            out ISession? admittedSession,
            out NotificationAuthorization? admittedAuthorization)
        {
            if (admission?.Roots is { } roots && !roots.IsCurrent())
            {
                admittedSession = null;
                admittedAuthorization = null;
                return false;
            }
            if (admission is not { BindsRequest: true })
            {
                admittedSession = session;
                admittedAuthorization = authorization;
            }
            else
            {
                admittedSession = admission.Session;
                admittedAuthorization = admission.Authorization;
                if (!ReferenceEquals(admission.Session, session) ||
                    !ReferenceEquals(admission.Authorization, authorization))
                {
                    return false;
                }
            }
            return NotificationAuthorization.IsCurrent(admittedSession, admittedAuthorization);
        }

        /// <summary>
        /// Whether a good verdict that <see cref="TryAdmit"/> refused, because the
        /// subscriber's authorization moved after it was computed (a role or identity change of
        /// any session marks every identity stale), is checked again for the current one. An
        /// admission bound to a request is final, as are changed root restrictions; the retries
        /// are bounded so a stream of changes cannot hold the delivery.
        /// </summary>
        public static bool CanRevalidate(EventDeliveryAdmission? admission, int attempt)
        {
            return attempt < kMaxRevalidations &&
                admission is not { BindsRequest: true } &&
                admission?.Roots?.IsCurrent() != false;
        }

        private const int kMaxRevalidations = 3;

        /// <summary>
        /// Delivers one event to <paramref name="monitoredItems"/> on the caller.
        /// </summary>
        /// <param name="server">
        /// The server, for the audit gate and the identity refresh of items that monitor no
        /// notifier. Without one, such items get no audit events and no event while their
        /// identity is stale.
        /// </param>
        /// <param name="nodeManager">
        /// The node manager that checks the role permissions for items that monitor no
        /// notifier. Without one (and without <see cref="IMonitoredItem.NodeManager"/>), such
        /// items get no event.
        /// </param>
        /// <param name="e">The event.</param>
        /// <param name="monitoredItems">The candidate receivers.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public static async ValueTask DeliverAsync(
            IServerInternal? server,
            IAsyncNodeManager? nodeManager,
            IFilterTarget e,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken)
        {
            // the common case: every item monitors the same notifier.
            MonitoredNode2? notifier = null;
            bool single = true;
            foreach (IEventMonitoredItem monitoredItem in monitoredItems)
            {
                if (monitoredItem == null)
                {
                    continue;
                }
                (MonitoredNode2? current, bool denied, RootRestrictionSnapshot? roots) = await ResolveNotifierAsync(
                    monitoredItem, nodeManager, cancellationToken).ConfigureAwait(false);
                if (current == null ||
                    denied ||
                    roots != null ||
                    (notifier != null && !ReferenceEquals(current, notifier)))
                {
                    single = false;
                    break;
                }
                notifier = current;
            }
            if (single)
            {
                if (notifier != null)
                {
                    await notifier.DeliverEventAsync(e, monitoredItems, null, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return;
            }

            Dictionary<MonitoredNode2, List<IEventMonitoredItem>>? groups = null;
            foreach (IEventMonitoredItem monitoredItem in monitoredItems)
            {
                if (monitoredItem == null)
                {
                    continue;
                }
                (MonitoredNode2? current, bool denied, RootRestrictionSnapshot? roots) = await ResolveNotifierAsync(
                    monitoredItem, nodeManager, cancellationToken).ConfigureAwait(false);
                if (denied)
                {
                    continue;
                }
                if (current != null && roots != null)
                {
                    // chosen among several roots: queued only while their restrictions hold.
                    await current.DeliverEventAsync(
                        e, monitoredItem, EventDeliveryAdmission.ForRoots(roots), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }
                if (current == null)
                {
                    await DeliverUnboundAsync(server, nodeManager, e, monitoredItem, null, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }
                // MonitoredNode2 keeps reference equality.
                groups ??= [];
                if (!groups.TryGetValue(current, out List<IEventMonitoredItem>? group))
                {
                    groups.Add(current, group = []);
                }
                group.Add(monitoredItem);
            }
            if (groups != null)
            {
                foreach (KeyValuePair<MonitoredNode2, List<IEventMonitoredItem>> group in groups)
                {
                    await group.Key.DeliverEventAsync(e, group.Value, null, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Delivers one event to one item on behalf of a request, through the
        /// <see cref="MonitoredNode2"/> of the notifier the event was collected from.
        /// </summary>
        /// <param name="server">The server, as for the list overload.</param>
        /// <param name="nodeManager">The node manager, as for the list overload.</param>
        /// <param name="e">The event.</param>
        /// <param name="monitoredItem">The receiver.</param>
        /// <param name="notifier">
        /// The registration of the item on the notifier, or null when the item has none.
        /// </param>
        /// <param name="admission">The session and authorization of the request.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public static ValueTask DeliverAsync(
            IServerInternal? server,
            IAsyncNodeManager? nodeManager,
            IFilterTarget e,
            IEventMonitoredItem monitoredItem,
            MonitoredNode2? notifier,
            EventDeliveryAdmission? admission,
            CancellationToken cancellationToken)
        {
            return notifier != null
                ? notifier.DeliverEventAsync(e, monitoredItem, admission, cancellationToken)
                : DeliverUnboundAsync(server, nodeManager, e, monitoredItem, admission, cancellationToken);
        }

        /// <summary>
        /// The <see cref="MonitoredNode2"/> registration that checks an event of
        /// <paramref name="sourceManager"/> for the item (items linked through
        /// <see cref="IMonitoredItemManager.SubscribeToEvents"/> have no handle link):
        /// <list type="number">
        /// <item>the one the item's handle links;</item>
        /// <item>for an item that monitors all events, its registration on the root notifiers
        /// of <paramref name="sourceManager"/>, which own the event;</item>
        /// <item>its registration on the notifier it monitors in its own node manager, then in
        /// <paramref name="sourceManager"/>.</item>
        /// </list>
        /// <c>Denied</c> is set when the item is registered on several root notifiers and none
        /// of them has every effective access restriction (namespace defaults included) of the
        /// others: the event is then not delivered rather than checked against the weaker
        /// restrictions. <c>Roots</c> holds the restrictions a registration chosen among
        /// several roots was chosen by. The cancellation token is checked for every item, a
        /// denied one included, and an item whose resolution fails is denied alone, so the
        /// other receivers still get the event.
        /// </summary>
        private static async ValueTask<(MonitoredNode2? Notifier, bool Denied, RootRestrictionSnapshot? Roots)>
            ResolveNotifierAsync(
            IEventMonitoredItem monitoredItem,
            IAsyncNodeManager? sourceManager,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await ResolveNotifierCoreAsync(monitoredItem, sourceManager, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (
                error is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
            {
                // not delivered as unbound either: the item's notifier could not be established.
                TelemetryExtensions.CreateLogger<EventManager>(null).EventReceiverFailed(error, monitoredItem.Id);
                return (null, true, null);
            }
        }

        private static async ValueTask<(MonitoredNode2? Notifier, bool Denied, RootRestrictionSnapshot? Roots)>
            ResolveNotifierCoreAsync(
            IEventMonitoredItem monitoredItem,
            IAsyncNodeManager? sourceManager,
            CancellationToken cancellationToken)
        {
            if (monitoredItem.ManagerHandle?.MonitoredNode is { } linked)
            {
                return (linked, false, null);
            }
            var source = sourceManager as AsyncCustomNodeManager;
            if (source != null && monitoredItem.NodeId == ObjectIds.Server)
            {
                (MonitoredNode2? root, bool ambiguous, RootRestrictionSnapshot? roots) = await source
                    .FindRootEventNotifierAsync(monitoredItem, cancellationToken)
                    .ConfigureAwait(false);
                if (root != null || ambiguous)
                {
                    return (root, ambiguous, roots);
                }
            }
            var owner = monitoredItem.NodeManager as AsyncCustomNodeManager;
            MonitoredNode2? registered = owner?.FindEventNotifier(monitoredItem.NodeId, monitoredItem.Id);
            if (registered == null && source != null && !ReferenceEquals(source, owner))
            {
                registered = source.FindEventNotifier(monitoredItem.NodeId, monitoredItem.Id);
            }
            return (registered, false, null);
        }

        /// <summary>
        /// Delivers an event to an item that monitors no notifier of this server.
        /// </summary>
        private static async ValueTask DeliverUnboundAsync(
            IServerInternal? server,
            IAsyncNodeManager? nodeManager,
            IFilterTarget e,
            IEventMonitoredItem monitoredItem,
            EventDeliveryAdmission? admission,
            CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsAuditEvent(e) && !IsAuditEventVisible(server, monitoredItem))
                {
                    return;
                }
                IAsyncNodeManager? owner = nodeManager ?? monitoredItem.NodeManager;
                if (owner == null)
                {
                    return;
                }
                for (int attempt = 0; ; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ISession? session = monitoredItem.Session;
                    bool currentIdentity = server != null
                        ? MonitoredReadAuthorization.TryRefreshIdentity(server, session)
                        : session?.HasStaleIdentity() != true;
                    if (!currentIdentity || IsUnknownSession(session))
                    {
                        return;
                    }
                    NotificationAuthorization? authorization = NotificationAuthorization.Capture(session);
                    ServiceResult result = await owner
                        .ValidateEventRolePermissionsAsync(monitoredItem, e, cancellationToken)
                        .ConfigureAwait(false);
                    // An Uncertain verdict is not a denial, so it must not drop the event.
                    if (ServiceResult.IsBad(result))
                    {
                        return;
                    }
                    if (TryAdmit(admission, session, authorization,
                        out ISession? admittedSession, out NotificationAuthorization? admittedAuthorization))
                    {
                        if (MonitoredItemFastPath.TryGetNative(monitoredItem, out EventMonitoredItem? concreteItem))
                        {
                            concreteItem.QueueEventIfCurrent(admittedSession, admittedAuthorization, e, null, null);
                        }
                        // a custom receiver checks no session at insertion: the event authorized for
                        // one session must not reach the session it moved to meanwhile.
                        else if (ReferenceEquals(monitoredItem.Session, admittedSession))
                        {
                            monitoredItem.QueueEvent(e);
                        }
                        return;
                    }
                    if (!CanRevalidate(admission, attempt))
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (
                error is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
            {
                TelemetryExtensions.CreateLogger<EventManager>(null).EventReceiverFailed(error, monitoredItem.Id);
            }
        }
    }
}
