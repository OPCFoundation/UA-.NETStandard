// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One persisted data monitored item that is restored at server startup, routed to the
    /// node manager that owns the monitored node.
    /// </summary>
    /// <remarks>
    /// The node manager restores the item with <see cref="SetMonitoredItem"/>, or drops it
    /// with <see cref="SetError"/>. An operation without an outcome is restored as an item
    /// without a node, like an item whose node no node manager owns: it reports
    /// <see cref="StatusCodes.BadNodeIdUnknown"/> until the node is there again.
    /// </remarks>
    public readonly struct MonitoredItemRestoreOperation
    {
        /// <summary>
        /// Creates the view of one item.
        /// </summary>
        /// <param name="batch">The storage of the restore.</param>
        /// <param name="index">The index of the item.</param>
        internal MonitoredItemRestoreOperation(MonitoredItemRestoreBatch batch, int index)
        {
            m_batch = batch;
            m_index = index;
        }

        /// <summary>
        /// The index of the item in the restored subscription.
        /// </summary>
        public int Index => m_index;

        /// <summary>
        /// The handle the owning node manager returned from
        /// <see cref="IAsyncNodeManager.GetManagerHandleAsync"/> for the monitored node.
        /// </summary>
        public NodeHandle Handle => m_batch.Handles[m_index]!;

        /// <summary>
        /// The persisted item.
        /// </summary>
        public IStoredMonitoredItem StoredItem => m_batch.StoredItems[m_index];

        /// <summary>
        /// Sets the restored monitored item. The caller of the restore owns it from here on.
        /// </summary>
        /// <param name="monitoredItem">The restored monitored item.</param>
        public void SetMonitoredItem(IMonitoredItem monitoredItem)
        {
            m_batch.MonitoredItems[m_index] = monitoredItem ??
                throw new ArgumentNullException(nameof(monitoredItem));
            m_batch.HasOutcome[m_index] = true;
        }

        /// <summary>
        /// Drops the item: the node manager owns the node and cannot restore the item.
        /// </summary>
        /// <param name="error">The reason.</param>
        /// <exception cref="ArgumentNullException"><paramref name="error"/> is <c>null</c>.</exception>
        public void SetError(ServiceResult error)
        {
            m_batch.Errors[m_index] = error ?? throw new ArgumentNullException(nameof(error));
            m_batch.HasOutcome[m_index] = true;
        }

        private readonly MonitoredItemRestoreBatch m_batch;
        private readonly int m_index;
    }
}
