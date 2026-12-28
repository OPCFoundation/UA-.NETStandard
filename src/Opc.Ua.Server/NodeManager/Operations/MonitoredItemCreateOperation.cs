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
        /// The storage of the request, which identifies the operation together with the
        /// <see cref="Index"/>.
        /// </summary>
        internal object Batch => m_batch;

        /// <summary>
        /// The monitored item to create.
        /// </summary>
        public MonitoredItemCreateRequest Request => m_batch.Requests[m_index];

        /// <summary>
        /// The handle the owning node manager returned from
        /// <see cref="IAsyncNodeManager.GetManagerHandleAsync"/> for the node of the operation;
        /// <c>null</c> when the routing resolved the in-memory node directly (see <see cref="Node"/>).
        /// </summary>
        public NodeHandle? Handle => m_batch.GetHandle(m_index);

        /// <summary>
        /// The in-memory node of the operation when the routing resolved it without a handle,
        /// or the node of an already validated <see cref="Handle"/>; <c>null</c> when the
        /// handle still has to be validated. At least one of <see cref="Handle"/> and
        /// <see cref="Node"/> is set.
        /// </summary>
        public NodeState? Node => m_batch.GetNode(m_index);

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
