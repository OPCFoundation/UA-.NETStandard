// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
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
                MonitoredNode2? current = GetNotifier(monitoredItem);
                if (current == null || (notifier != null && !ReferenceEquals(current, notifier)))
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
                    await notifier.DeliverEventAsync(e, monitoredItems, cancellationToken).ConfigureAwait(false);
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
                MonitoredNode2? current = GetNotifier(monitoredItem);
                if (current == null)
                {
                    await DeliverUnboundAsync(server, nodeManager, e, monitoredItem, cancellationToken)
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
                    await group.Key.DeliverEventAsync(e, group.Value, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Delivers one event to one item on the caller.
        /// </summary>
        /// <inheritdoc cref="DeliverAsync(IServerInternal, IAsyncNodeManager, IFilterTarget, IList{IEventMonitoredItem}, CancellationToken)"/>
        public static ValueTask DeliverAsync(
            IServerInternal? server,
            IAsyncNodeManager? nodeManager,
            IFilterTarget e,
            IEventMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            MonitoredNode2? notifier = GetNotifier(monitoredItem);
            return notifier != null
                ? notifier.DeliverEventAsync(e, monitoredItem, cancellationToken)
                : DeliverUnboundAsync(server, nodeManager, e, monitoredItem, cancellationToken);
        }

        /// <summary>
        /// The notifier whose <see cref="MonitoredNode2"/> owns the item, or null.
        /// </summary>
        private static MonitoredNode2? GetNotifier(IEventMonitoredItem monitoredItem)
        {
            return monitoredItem.ManagerHandle?.MonitoredNode;
        }

        /// <summary>
        /// Delivers an event to an item that monitors no notifier of this server.
        /// </summary>
        private static async ValueTask DeliverUnboundAsync(
            IServerInternal? server,
            IAsyncNodeManager? nodeManager,
            IFilterTarget e,
            IEventMonitoredItem monitoredItem,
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
                if (ServiceResult.IsBad(result))
                {
                    return;
                }
                if (MonitoredItemFastPath.TryGetNative(monitoredItem, out EventMonitoredItem? concreteItem))
                {
                    concreteItem.QueueEventIfCurrent(session, authorization, e, null, null);
                }
                else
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
