// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One node of a DeleteNodes request, routed to the node manager that owns the node.
    /// </summary>
    /// <remarks>
    /// The dispatcher has checked the permissions. An earlier operation of the same call can have
    /// deleted the node; the result is then <see cref="StatusCodes.BadNodeIdUnknown"/>, which is
    /// also the result of an operation the node manager leaves alone.
    /// </remarks>
    public readonly struct DeleteNodeOperation
    {
        /// <summary>
        /// Creates the view of one change.
        /// </summary>
        /// <param name="change">The storage of the change.</param>
        internal DeleteNodeOperation(NodeManagementChange<DeleteNodesItem> change)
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
        public DeleteNodesItem Item => m_change.Item;

        /// <summary>
        /// The handle the owning node manager returned from
        /// <see cref="IAsyncNodeManager.GetManagerHandleAsync"/> for the node.
        /// </summary>
        public NodeHandle Handle => m_change.Handle!;

        /// <summary>
        /// Sets the operation result.
        /// </summary>
        /// <param name="error">The operation result; <c>null</c> or Good for success.</param>
        public void SetError(ServiceResult? error)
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

        private readonly NodeManagementChange<DeleteNodesItem> m_change;
    }
}
