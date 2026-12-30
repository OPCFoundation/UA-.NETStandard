// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Server
{
    /// <summary>
    /// One method call of a Call request, routed to the node manager that owns the object.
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
    /// <para>
    /// An operation is valid until the node manager call it was passed to completes:
    /// afterwards its storage serves another request.
    /// </para>
    /// </remarks>
    public readonly struct CallOperation
    {
        /// <summary>
        /// Creates the view of one operation of a request.
        /// </summary>
        /// <param name="batch">The storage of the request.</param>
        /// <param name="index">The index of the operation in the request.</param>
        internal CallOperation(OperationBatch<CallMethodRequest, CallMethodResult> batch, int index)
        {
            m_batch = batch;
            m_index = index;
        }

        /// <summary>
        /// Creates a view whose results are charged to the response byte budget of a request, for
        /// node managers that do not build their results with <see cref="MethodCallResultBuilder"/>.
        /// </summary>
        /// <param name="operation">The operation.</param>
        /// <param name="chargedRequest">The request the outputs are charged to.</param>
        internal CallOperation(CallOperation operation, OperationContext chargedRequest)
            : this(operation.m_batch, operation.m_index)
        {
            m_chargedRequest = chargedRequest;
        }

        /// <summary>
        /// The index of the operation in the request.
        /// </summary>
        public int Index => m_index;

        /// <summary>
        /// The method to call.
        /// </summary>
        public CallMethodRequest Request => m_batch.Requests[m_index];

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
        /// The method the routing resolved for the call: the Method that is the HasComponent
        /// target of the object, which can differ from the requested MethodId when the request
        /// names the declaration of the type. <c>null</c> when the owner found no method for the
        /// object.
        /// </summary>
        /// <remarks>
        /// The dispatcher checked the Call permission of a client request on the object and on
        /// this method before the node manager is called.
        /// </remarks>
        public MethodState? Method => m_batch.Methods?[m_index];

        /// <summary>
        /// The result of the call, or <c>null</c> until it is set.
        /// </summary>
        public CallMethodResult? Result => m_batch.Results![m_index];

        /// <summary>
        /// The operation result. <c>null</c> is Good.
        /// </summary>
        public ServiceResult? Error => m_batch.Errors[m_index];

        /// <summary>
        /// Sets the result of the call and the operation result.
        /// </summary>
        /// <param name="result">The result of the call.</param>
        /// <param name="error">The operation result; <c>null</c> for Good.</param>
        public void SetResult(CallMethodResult result, ServiceResult? error = null)
        {
            // a response over the budget is not sent, so its outputs are not kept.
            if (!TryCharge(result))
            {
                result = new CallMethodResult();
                error = StatusCodes.BadResponseTooLarge;
            }
            m_batch.Results![m_index] = result;
            m_batch.Errors[m_index] = error ?? ServiceResult.Good;
        }

        /// <summary>
        /// Retains outputs for final selection only while the shared batch has room for them.
        /// </summary>
        internal bool TryRetainOutputs(long size, long limit)
        {
            if (m_batch.TryRetain(size, limit))
            {
                return true;
            }
            // The dispatcher must not invoke the same application projection again.
            m_batch.RecordInlineCost(m_index, -1);
            return false;
        }

        /// <summary>
        /// Sets the operation result.
        /// </summary>
        /// <param name="error">The operation result; <c>null</c> or Good for success.</param>
        public void SetError(ServiceResult? error)
        {
            m_batch.Errors[m_index] = error ?? ServiceResult.Good;
        }

        /// <summary>
        /// Charges the outputs of a result to the response byte budget of the charged request, which already
        /// holds the framing of every result.
        /// </summary>
        /// <returns><c>false</c> when the outputs exceed the budget.</returns>
        private bool TryCharge(CallMethodResult? result)
        {
            return m_chargedRequest == null ||
                result == null ||
                m_chargedRequest.Execution.ResponseBytesRemaining < 0 ||
                m_chargedRequest.Execution.TryChargeResponse(
                    ResponseSizeEstimator.Estimate(result.OutputArguments) -
                    ResponseSizeEstimator.MinCallMethodResultSize);
        }

        private readonly OperationBatch<CallMethodRequest, CallMethodResult> m_batch;
        private readonly int m_index;
        private readonly OperationContext? m_chargedRequest;
    }
}
