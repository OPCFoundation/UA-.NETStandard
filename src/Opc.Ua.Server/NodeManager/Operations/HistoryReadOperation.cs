// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// One node of a HistoryRead request, routed to the node manager that owns the node.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dispatcher routes every operation of a request to exactly one node manager
    /// before any node manager is called, checks its permissions, and passes each node
    /// manager only its own operations. An operation is a view of one index of the
    /// request: the node manager reads the request and the handle the routing resolved,
    /// and writes the outcome with the Set methods. The dispatcher returns the results
    /// in request order.
    /// </para>
    /// <para>
    /// The operation result starts as <see cref="StatusCodes.BadNodeIdUnknown"/>: an
    /// operation the node manager leaves alone is answered with it.
    /// </para>
    /// </remarks>
    public readonly struct HistoryReadOperation
    {
        /// <summary>
        /// Creates the view of one operation of a request.
        /// </summary>
        /// <param name="batch">The storage of the request.</param>
        /// <param name="index">The index of the operation in the request.</param>
        internal HistoryReadOperation(OperationBatch<HistoryReadValueId, HistoryReadResult> batch, int index)
        {
            m_batch = batch;
            m_index = index;
        }

        /// <summary>
        /// The index of the operation in the request.
        /// </summary>
        public int Index => m_index;

        /// <summary>
        /// The node whose history to read.
        /// </summary>
        public HistoryReadValueId Request => m_batch.Requests[m_index];

        /// <summary>
        /// The handle the routing resolved for the node of the operation: the value the
        /// node manager returned from <see cref="IAsyncNodeManager.GetManagerHandleAsync"/>.
        /// For an <see cref="AsyncCustomNodeManager"/> it may also be the in-memory
        /// <see cref="NodeState"/> of the node, resolved without a handle.
        /// </summary>
        public object? Handle => m_batch.Handles![m_index];

        /// <summary>
        /// The history read, or <c>null</c> until it is set.
        /// </summary>
        public HistoryReadResult? Result => m_batch.Results![m_index];

        /// <summary>
        /// The operation result. <c>null</c> is Good.
        /// </summary>
        public ServiceResult? Error => m_batch.Errors[m_index];

        /// <summary>
        /// Sets the history read and the operation result.
        /// </summary>
        /// <param name="result">The history read.</param>
        /// <param name="error">The operation result; <c>null</c> for Good.</param>
        public void SetResult(HistoryReadResult result, ServiceResult? error = null)
        {
            m_batch.Results![m_index] = result;
            m_batch.Errors[m_index] = error ?? ServiceResult.Good;
        }

        /// <summary>
        /// Sets the operation result.
        /// </summary>
        /// <param name="error">The operation result; <c>null</c> or Good for success.</param>
        public void SetError(ServiceResult? error)
        {
            m_batch.Errors[m_index] = error ?? ServiceResult.Good;
        }

        private readonly OperationBatch<HistoryReadValueId, HistoryReadResult> m_batch;
        private readonly int m_index;
    }
}
