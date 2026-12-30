// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Passes single node management changes to a node manager, for server components that
    /// change nodes or references of another node manager outside of a service request.
    /// </summary>
    /// <remarks>
    /// The node manager is called directly: no permission is checked, and no inverse reference
    /// is added or removed.
    /// </remarks>
    public static class NodeManagementExtensions
    {
        /// <summary>
        /// Adds one node to the node manager.
        /// </summary>
        /// <param name="nodeManager">The node manager that owns the namespace of the node.</param>
        /// <param name="context">The operation context.</param>
        /// <param name="item">The node.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The result and the NodeId of the added node.</returns>
        public static async ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeAsync(
            this IAsyncNodeManager nodeManager,
            OperationContext context,
            AddNodesItem item,
            CancellationToken cancellationToken = default)
        {
            var change = new NodeManagementChange<AddNodesItem>(
                0, item, nodeManager, handle: null, StatusCodes.BadNotSupported);
            await nodeManager.AddNodesAsync(
                context, new AddNodeOperation[] { new(change) }, cancellationToken).ConfigureAwait(false);
            change.ThrowIfFailed();
            return (change.Result, change.AddedNodeId);
        }

        /// <summary>
        /// Deletes one node of the node manager.
        /// </summary>
        /// <param name="nodeManager">The node manager that owns the node.</param>
        /// <param name="context">The operation context.</param>
        /// <param name="item">The node.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The result.</returns>
        public static async ValueTask<ServiceResult> DeleteNodeAsync(
            this IAsyncNodeManager nodeManager,
            OperationContext context,
            DeleteNodesItem item,
            CancellationToken cancellationToken = default)
        {
            NodeHandle? handle = await nodeManager.GetManagerHandleAsync(item.NodeId, cancellationToken)
                .ConfigureAwait(false);
            if (handle == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }
            var change = new NodeManagementChange<DeleteNodesItem>(
                0, item, nodeManager, handle, StatusCodes.BadNodeIdUnknown);
            await nodeManager.DeleteNodesAsync(
                context, new DeleteNodeOperation[] { new(change) }, cancellationToken).ConfigureAwait(false);
            change.ThrowIfFailed();
            return change.Result;
        }

        /// <summary>
        /// Adds one reference to a node of the node manager.
        /// </summary>
        /// <param name="nodeManager">The node manager that owns the node.</param>
        /// <param name="context">The operation context.</param>
        /// <param name="item">The reference.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The result.</returns>
        public static async ValueTask<ServiceResult> AddReferenceAsync(
            this IAsyncNodeManager nodeManager,
            OperationContext context,
            AddReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            NodeHandle? handle = await nodeManager.GetManagerHandleAsync(item.SourceNodeId, cancellationToken)
                .ConfigureAwait(false);
            if (handle == null)
            {
                return StatusCodes.BadSourceNodeIdInvalid;
            }
            var change = new NodeManagementChange<AddReferencesItem>(
                0, item, nodeManager, handle, StatusCodes.BadSourceNodeIdInvalid);
            await nodeManager.AddReferencesAsync(
                context, new AddReferenceOperation[] { new(change) }, cancellationToken).ConfigureAwait(false);
            change.ThrowIfFailed();
            return change.Result;
        }

        /// <summary>
        /// Deletes one reference of a node of the node manager.
        /// </summary>
        /// <param name="nodeManager">The node manager that owns the node.</param>
        /// <param name="context">The operation context.</param>
        /// <param name="item">The reference.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The result.</returns>
        public static async ValueTask<ServiceResult> DeleteReferenceAsync(
            this IAsyncNodeManager nodeManager,
            OperationContext context,
            DeleteReferencesItem item,
            CancellationToken cancellationToken = default)
        {
            NodeHandle? handle = await nodeManager.GetManagerHandleAsync(item.SourceNodeId, cancellationToken)
                .ConfigureAwait(false);
            if (handle == null)
            {
                return StatusCodes.BadSourceNodeIdInvalid;
            }
            var change = new NodeManagementChange<DeleteReferencesItem>(
                0, item, nodeManager, handle, StatusCodes.BadSourceNodeIdInvalid);
            await nodeManager.DeleteReferencesAsync(
                context, new DeleteReferenceOperation[] { new(change) }, cancellationToken).ConfigureAwait(false);
            change.ThrowIfFailed();
            return change.Result;
        }
    }
}
