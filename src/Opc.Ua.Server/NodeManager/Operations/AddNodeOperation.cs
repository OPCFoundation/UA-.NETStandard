// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One node of an AddNodes request, routed to the node manager that owns the namespace of
    /// the new node.
    /// </summary>
    /// <remarks>
    /// The namespace is the one of the requested NodeId, or of the BrowseName when the server
    /// assigns the NodeId. The dispatcher has validated the parent, the reference type and the
    /// permissions. An operation the node manager leaves alone is answered with
    /// <see cref="StatusCodes.BadNotSupported"/>.
    /// </remarks>
    public readonly struct AddNodeOperation
    {
        /// <summary>
        /// Creates the view of one change.
        /// </summary>
        /// <param name="change">The storage of the change.</param>
        internal AddNodeOperation(NodeManagementChange<AddNodesItem> change)
        {
            m_change = change;
        }

        /// <summary>
        /// The index of the operation in the request.
        /// </summary>
        public int Index => m_change.Index;

        /// <summary>
        /// The request item.
        /// </summary>
        public AddNodesItem Item => m_change.Item;

        /// <summary>
        /// Reports the added node.
        /// </summary>
        /// <param name="addedNodeId">The NodeId of the node.</param>
        public void SetResult(NodeId addedNodeId)
        {
            m_change.SetResult(ServiceResult.Good, addedNodeId);
        }

        /// <summary>
        /// Reports the added node with a Good subcode or an Uncertain status.
        /// </summary>
        /// <param name="addedNodeId">The NodeId of the node.</param>
        /// <param name="result">The operation result, which is not Bad.</param>
        public void SetResult(NodeId addedNodeId, ServiceResult result)
        {
            m_change.SetResult(result, addedNodeId);
        }

        /// <summary>
        /// Fails the operation: the node was not added.
        /// </summary>
        /// <param name="error">The operation result, which is not Good.</param>
        public void SetError(ServiceResult error)
        {
            m_change.SetResult(error);
        }

        /// <summary>
        /// Fails the operation with an exception.
        /// </summary>
        internal void SetException(Exception exception)
        {
            m_change.SetException(exception);
        }

        private readonly NodeManagementChange<AddNodesItem> m_change;
    }
}
