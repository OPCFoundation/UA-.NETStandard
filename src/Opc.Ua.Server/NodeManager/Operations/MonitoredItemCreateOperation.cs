// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// One data monitored item of a CreateMonitoredItems request, routed to the node
    /// manager that owns the node.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dispatcher routes every operation of a request to exactly one node manager
    /// before any node manager is called, checks its permissions, and passes each node
    /// manager only its own operations. Event monitored items are created by the master
    /// node manager and never reach a node manager through this operation.
    /// </para>
    /// <para>
    /// The operation result starts as <see cref="StatusCodes.BadNodeIdUnknown"/>: an
    /// operation the node manager leaves alone is answered with it.
    /// </para>
    /// </remarks>
    public readonly struct MonitoredItemCreateOperation
    {
        /// <summary>
        /// Creates the view of one operation of a request.
        /// </summary>
        /// <param name="batch">The storage of the request.</param>
        /// <param name="index">The index of the operation in the request.</param>
        internal MonitoredItemCreateOperation(OperationBatch<MonitoredItemCreateRequest, bool> batch, int index)
        {
            m_batch = batch;
            m_index = index;
        }

        /// <summary>
        /// The index of the operation in the request.
        /// </summary>
        public int Index => m_index;

        /// <summary>
        /// The monitored item to create.
        /// </summary>
        public MonitoredItemCreateRequest Request => m_batch.Requests[m_index];

        /// <summary>
        /// The handle the routing resolved for the node of the operation: the value the
        /// node manager returned from <see cref="IAsyncNodeManager.GetManagerHandleAsync"/>.
        /// For an <see cref="AsyncCustomNodeManager"/> it may also be the in-memory
        /// <see cref="NodeState"/> of the node, resolved without a handle.
        /// </summary>
        public object? Handle => m_batch.Handles![m_index];

        /// <summary>
        /// The monitored item created, or <c>null</c> until it is set.
        /// </summary>
        public IMonitoredItem? MonitoredItem => m_batch.MonitoredItems![m_index];

        /// <summary>
        /// The result of the monitoring filter, or <c>null</c>.
        /// </summary>
        public MonitoringFilterResult? FilterResult => m_batch.FilterResults![m_index];

        /// <summary>
        /// The operation result. <c>null</c> is Good.
        /// </summary>
        public ServiceResult? Error => m_batch.Errors[m_index];

        /// <summary>
        /// Sets the monitored item created and the operation result.
        /// </summary>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="error">The operation result; <c>null</c> for Good.</param>
        public void SetResult(IMonitoredItem monitoredItem, ServiceResult? error = null)
        {
            m_batch.MonitoredItems![m_index] = monitoredItem;
            m_batch.Errors[m_index] = error ?? ServiceResult.Good;
        }

        /// <summary>
        /// Sets the result of the monitoring filter.
        /// </summary>
        /// <param name="filterResult">The filter result, or <c>null</c>.</param>
        public void SetFilterResult(MonitoringFilterResult? filterResult)
        {
            m_batch.FilterResults![m_index] = filterResult!;
        }

        /// <summary>
        /// Sets the operation result.
        /// </summary>
        /// <param name="error">The operation result; <c>null</c> or Good for success.</param>
        public void SetError(ServiceResult? error)
        {
            m_batch.Errors[m_index] = error ?? ServiceResult.Good;
        }

        private readonly OperationBatch<MonitoredItemCreateRequest, bool> m_batch;
        private readonly int m_index;
    }
}
