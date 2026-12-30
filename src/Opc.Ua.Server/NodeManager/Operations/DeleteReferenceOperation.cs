// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One reference to delete from a node, routed to the node manager that owns the source node
    /// of the reference.
    /// </summary>
    /// <remarks>
    /// The dispatcher has checked the permissions. For a bidirectional delete it removes the inverse
    /// reference with a second operation to the node manager that owns the target, so
    /// <see cref="DeleteReferencesItem.DeleteBidirectional"/> is not set, and undoes this operation
    /// when that fails. The result is <see cref="StatusCodes.BadNoMatch"/> when the reference does
    /// not exist. An operation the node manager leaves alone is answered with
    /// <see cref="StatusCodes.BadSourceNodeIdInvalid"/>.
    /// </remarks>
    public readonly struct DeleteReferenceOperation
    {
        /// <summary>
        /// Creates the view of one change.
        /// </summary>
        /// <param name="change">The storage of the change.</param>
        internal DeleteReferenceOperation(NodeManagementChange<DeleteReferencesItem> change)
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
        public DeleteReferencesItem Item => m_change.Item;

        /// <summary>
        /// The handle the owning node manager returned from
        /// <see cref="IAsyncNodeManager.GetManagerHandleAsync"/> for the source node.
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

        private readonly NodeManagementChange<DeleteReferencesItem> m_change;
    }
}
