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
        }

        /// <summary>
        /// The admission of <paramref name="context"/>.
        /// </summary>
        public static EventDeliveryAdmission From(OperationContext context)
        {
            return new EventDeliveryAdmission(context.Session, context.NotificationAuthorization);
        }

        /// <summary>The session of the request.</summary>
        public ISession? Session { get; }

        /// <summary>The authorization epoch of the request.</summary>
        public NotificationAuthorization? Authorization { get; }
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
        /// </summary>
        public static bool TryAdmit(
            EventDeliveryAdmission? admission,
            ISession? session,
            NotificationAuthorization? authorization,
            out ISession? admittedSession,
            out NotificationAuthorization? admittedAuthorization)
        {
            if (admission == null)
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
                (MonitoredNode2? current, bool denied) = await ResolveNotifierAsync(
                    monitoredItem, nodeManager, cancellationToken).ConfigureAwait(false);
                if (current == null || denied || (notifier != null && !ReferenceEquals(current, notifier)))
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
                (MonitoredNode2? current, bool denied) = await ResolveNotifierAsync(
                    monitoredItem, nodeManager, cancellationToken).ConfigureAwait(false);
                if (denied)
                {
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
        /// restrictions.
        /// </summary>
        private static async ValueTask<(MonitoredNode2? Notifier, bool Denied)> ResolveNotifierAsync(
            IEventMonitoredItem monitoredItem,
            IAsyncNodeManager? sourceManager,
            CancellationToken cancellationToken)
        {
            if (monitoredItem.ManagerHandle?.MonitoredNode is { } linked)
            {
                return (linked, false);
            }
            var source = sourceManager as AsyncCustomNodeManager;
            if (source != null && monitoredItem.NodeId == ObjectIds.Server)
            {
                (MonitoredNode2? root, bool ambiguous) = await source
                    .FindRootEventNotifierAsync(monitoredItem, cancellationToken)
                    .ConfigureAwait(false);
                if (root != null || ambiguous)
                {
                    return (root, ambiguous);
                }
            }
            var owner = monitoredItem.NodeManager as AsyncCustomNodeManager;
            MonitoredNode2? registered = owner?.FindEventNotifier(monitoredItem.NodeId, monitoredItem.Id);
            if (registered == null && source != null && !ReferenceEquals(source, owner))
            {
                registered = source.FindEventNotifier(monitoredItem.NodeId, monitoredItem.Id);
            }
            return (registered, false);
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
                ISession? session = monitoredItem.Session;
                bool currentIdentity = server != null
                    ? MonitoredReadAuthorization.TryRefreshIdentity(server, session)
                    : session?.HasStaleIdentity() != true;
                if (!currentIdentity || IsUnknownSession(session))
                {
                    return;
                }
                IAsyncNodeManager? owner = nodeManager ?? monitoredItem.NodeManager;
                if (owner == null)
                {
                    return;
                }
                NotificationAuthorization? authorization = NotificationAuthorization.Capture(session);
                ServiceResult result = await owner
                    .ValidateEventRolePermissionsAsync(monitoredItem, e, cancellationToken)
                    .ConfigureAwait(false);
                // An Uncertain verdict is not a denial, so it must not drop the event.
                if (ServiceResult.IsBad(result) ||
                    !TryAdmit(admission, session, authorization,
                        out ISession? admittedSession, out NotificationAuthorization? admittedAuthorization))
                {
                    return;
                }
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
