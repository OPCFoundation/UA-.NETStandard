// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.ExceptionServices;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The storage of one item of a node management request that a node manager receives as an
    /// operation.
    /// </summary>
    /// <typeparam name="TItem">The request item type.</typeparam>
    internal sealed class NodeManagementChange<TItem>
    {
        /// <summary>
        /// Creates the change of one request item.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        /// <param name="item">The request item.</param>
        /// <param name="owner">The node manager that receives the change.</param>
        /// <param name="handle">The handle of the changed node, or <c>null</c> for a new node.</param>
        /// <param name="defaultError">The result when the node manager leaves the operation alone.</param>
        public NodeManagementChange(
            int index,
            TItem item,
            IAsyncNodeManager owner,
            NodeHandle? handle,
            StatusCode defaultError)
        {
            Index = index;
            Item = item;
            Owner = owner;
            Handle = handle;
            m_defaultError = defaultError;
        }

        /// <summary>
        /// The index of the operation in the request.
        /// </summary>
        public int Index { get; }

        /// <summary>
        /// The request item.
        /// </summary>
        public TItem Item { get; }

        /// <summary>
        /// The node manager that receives the change.
        /// </summary>
        public IAsyncNodeManager Owner { get; }

        /// <summary>
        /// The handle of the changed node, or <c>null</c> for a new node.
        /// </summary>
        public NodeHandle? Handle { get; }

        /// <summary>
        /// The NodeId of an added node.
        /// </summary>
        public NodeId AddedNodeId { get; private set; }

        /// <summary>
        /// The result of the change.
        /// </summary>
        public ServiceResult Result => m_result ?? m_defaultError;

        /// <summary>
        /// The exception that failed the change, or <c>null</c>.
        /// </summary>
        public Exception? Exception { get; private set; }

        /// <summary>
        /// Whether the node manager reported a result.
        /// </summary>
        public bool HasOutcome => Exception != null || m_result != null;

        /// <summary>
        /// Whether the call to the owner ended without an outcome of this change. The exception
        /// is then the failure of the call and says nothing about the change itself.
        /// </summary>
        public bool IsUnfinished { get; private set; }

        /// <summary>
        /// Whether the node manager made the change.
        /// </summary>
        public bool Succeeded => Exception == null && !ServiceResult.IsBad(Result);

        /// <summary>
        /// Sets the result of the change.
        /// </summary>
        /// <param name="result">The result; <c>null</c> or Good for success.</param>
        /// <param name="addedNodeId">The NodeId of an added node.</param>
        public void SetResult(ServiceResult? result, NodeId addedNodeId = default)
        {
            m_result = result ?? ServiceResult.Good;
            AddedNodeId = addedNodeId;
        }

        /// <summary>
        /// Fails the change with an exception.
        /// </summary>
        public void SetException(Exception exception)
        {
            Exception = exception;
        }

        /// <summary>
        /// Records that the call to the owner failed before it reported an outcome of this change.
        /// </summary>
        /// <param name="exception">The failure of the call.</param>
        public void SetUnfinished(Exception exception)
        {
            SetException(exception);
            IsUnfinished = true;
        }

        /// <summary>
        /// Rethrows the exception that failed the change, if any.
        /// </summary>
        public void ThrowIfFailed()
        {
            if (Exception != null)
            {
                ExceptionDispatchInfo.Capture(Exception).Throw();
            }
        }

        private readonly StatusCode m_defaultError;
        private ServiceResult? m_result;
    }
}
