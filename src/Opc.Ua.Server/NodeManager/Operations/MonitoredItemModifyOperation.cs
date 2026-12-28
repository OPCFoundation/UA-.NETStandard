// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// One data monitored item of a ModifyMonitoredItems request, passed to the node
    /// manager the monitored item is bound to.
    /// </summary>
    /// <remarks>
    /// The dispatcher groups the items of a request by the node manager each monitored
    /// item is bound to and passes each node manager only its own items. The operation
    /// result starts as <see cref="StatusCodes.BadMonitoredItemIdInvalid"/>.
    /// </remarks>
    public readonly struct MonitoredItemModifyOperation
    {
        /// <summary>
        /// Creates the view of one operation of a request.
        /// </summary>
        /// <param name="batch">The storage of the request.</param>
        /// <param name="index">The index of the operation in the request.</param>
        internal MonitoredItemModifyOperation(OperationBatch<MonitoredItemModifyRequest, bool> batch, int index)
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
        /// The modification to apply.
        /// </summary>
        public MonitoredItemModifyRequest Request => m_batch.Requests[m_index];

        /// <summary>
        /// The monitored item to modify, bound to the node manager that receives the operation.
        /// </summary>
        public IMonitoredItem MonitoredItem => m_batch.MonitoredItems![m_index];

        /// <summary>
        /// The result of the monitoring filter, or <c>null</c>.
        /// </summary>
        public MonitoringFilterResult? FilterResult => m_batch.FilterResults![m_index];

        /// <summary>
        /// The operation result. <c>null</c> is Good.
        /// </summary>
        public ServiceResult? Error => m_batch.Errors[m_index];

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

        private readonly OperationBatch<MonitoredItemModifyRequest, bool> m_batch;
        private readonly int m_index;
    }
}
