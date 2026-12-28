// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Observes the monitoring and session events of an in-memory node manager.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Added to a manager's definition with
    /// <see cref="AddressSpaceDefinitionBuilder.Observe(NodeManagerObserver)"/>; a manager
    /// may have several, called in registration order. It replaces overriding the
    /// monitoring hooks of <see cref="AsyncCustomNodeManager"/> for managers that
    /// are configured without a subclass (<see cref="Fluent.FluentNodeManagerFactory"/>).
    /// </para>
    /// <para>
    /// The members run on the request path of the operation that caused them; keep
    /// them short and do not call back into the manager's services.
    /// </para>
    /// </remarks>
    public abstract class NodeManagerObserver
    {
        /// <summary>
        /// A data change monitored item was created on a node of the manager.
        /// </summary>
        public virtual void OnMonitoredItemCreated(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
        }

        /// <summary>
        /// A data change monitored item was modified.
        /// </summary>
        public virtual ValueTask OnMonitoredItemModifiedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// A data change monitored item was deleted.
        /// </summary>
        public virtual ValueTask OnMonitoredItemDeletedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// The monitoring mode of a data change monitored item changed.
        /// </summary>
        public virtual ValueTask OnMonitoringModeChangedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// An existing monitored item moved to the manager, because the manager replaced the one
        /// that owned the item or because the node of the item came back.
        /// </summary>
        /// <remarks>
        /// The item was not created again: <see cref="OnMonitoredItemCreated"/> is not called.
        /// An exception refuses the item.
        /// </remarks>
        public virtual ValueTask OnMonitoredItemAttachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// A monitored item left the manager without being deleted, because the manager is
        /// replaced or removed.
        /// </summary>
        public virtual ValueTask OnMonitoredItemDetachedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// Monitored items of the manager moved to another session with their subscription.
        /// </summary>
        public virtual ValueTask OnMonitoredItemsTransferredAsync(
            ServerSystemContext context,
            IReadOnlyList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// A session is closing. All observers are called, also when one of them fails.
        /// </summary>
        public virtual ValueTask OnSessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken)
        {
            return default;
        }
    }
}
