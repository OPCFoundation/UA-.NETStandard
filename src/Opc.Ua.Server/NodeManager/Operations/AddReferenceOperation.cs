// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// One reference to add to a node, routed to the node manager that owns the source node of
    /// the reference.
    /// </summary>
    /// <remarks>
    /// The dispatcher has validated the reference and checked the permissions. For a target in this
    /// server it adds the inverse reference with a second operation to the node manager that owns
    /// the target, and undoes this operation when that fails. The result is Good only when the
    /// reference was added, and <see cref="StatusCodes.BadDuplicateReferenceNotAllowed"/> when it
    /// already existed; checking and adding must be atomic. An operation the node manager leaves
    /// alone is answered with <see cref="StatusCodes.BadSourceNodeIdInvalid"/>.
    /// </remarks>
    public readonly struct AddReferenceOperation
    {
        /// <summary>
        /// Creates the view of one change.
        /// </summary>
        /// <param name="change">The storage of the change.</param>
        internal AddReferenceOperation(NodeManagementChange<AddReferencesItem> change)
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
        public AddReferencesItem Item => m_change.Item;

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

        private readonly NodeManagementChange<AddReferencesItem> m_change;
    }
}
