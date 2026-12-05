// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// One update of a HistoryUpdate request, routed to the node manager that owns the node.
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
    public readonly struct HistoryUpdateOperation
    {
        /// <summary>
        /// Creates the view of one operation of a request.
        /// </summary>
        /// <param name="batch">The storage of the request.</param>
        /// <param name="index">The index of the operation in the request.</param>
        internal HistoryUpdateOperation(OperationBatch<HistoryUpdateDetails, HistoryUpdateResult> batch, int index)
        {
            m_batch = batch;
            m_index = index;
        }

        /// <summary>
        /// The index of the operation in the request.
        /// </summary>
        public int Index => m_index;

        /// <summary>
        /// The update to apply.
        /// </summary>
        public HistoryUpdateDetails Request => m_batch.Requests[m_index];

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
        /// The result of the update, or <c>null</c> until it is set.
        /// </summary>
        public HistoryUpdateResult? Result => m_batch.Results![m_index];

        /// <summary>
        /// The operation result. <c>null</c> is Good.
        /// </summary>
        public ServiceResult? Error => m_batch.Errors[m_index];

        /// <summary>
        /// Sets the result of the update and the operation result.
        /// </summary>
        /// <param name="result">The result of the update.</param>
        /// <param name="error">The operation result; <c>null</c> for Good.</param>
        public void SetResult(HistoryUpdateResult result, ServiceResult? error = null)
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

        private readonly OperationBatch<HistoryUpdateDetails, HistoryUpdateResult> m_batch;
        private readonly int m_index;
    }
}
