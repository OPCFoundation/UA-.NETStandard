// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    public partial class AsyncCustomNodeManager
    {
        /// <inheritdoc/>
        /// <remarks>
        /// Calls <see cref="AddNodeAsync(OperationContext, AddNodesItem, CancellationToken)"/> for
        /// every operation.
        /// </remarks>
        public virtual async ValueTask AddNodesAsync(
            OperationContext context,
            ReadOnlyMemory<AddNodeOperation> operations,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < operations.Length; ii++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddNodeOperation operation = operations.Span[ii];
                try
                {
                    (ServiceResult result, NodeId addedNodeId) = await InvokeItemAsync(
                        context,
                        itemContext => AddNodeAsync(itemContext, operation.Item, cancellationToken))
                        .ConfigureAwait(false);
                    if (ServiceResult.IsBad(result))
                    {
                        operation.SetError(result);
                    }
                    else
                    {
                        operation.SetResult(addedNodeId, result);
                    }
                }
                catch (Exception exception) when (IsOperationFailure(exception, cancellationToken))
                {
                    operation.SetException(exception);
                }
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Calls <see cref="DeleteNodeAsync(OperationContext, DeleteNodesItem, CancellationToken)"/> for
        /// every operation.
        /// </remarks>
        public virtual async ValueTask DeleteNodesAsync(
            OperationContext context,
            ReadOnlyMemory<DeleteNodeOperation> operations,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < operations.Length; ii++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DeleteNodeOperation operation = operations.Span[ii];
                try
                {
                    operation.SetError(await InvokeItemAsync(
                        context,
                        itemContext => DeleteNodeAsync(itemContext, operation.Item, cancellationToken))
                        .ConfigureAwait(false));
                }
                catch (Exception exception) when (IsOperationFailure(exception, cancellationToken))
                {
                    operation.SetException(exception);
                }
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Calls <see cref="AddReferenceAsync(OperationContext, AddReferencesItem, CancellationToken)"/> for
        /// every operation.
        /// </remarks>
        public virtual async ValueTask AddReferencesAsync(
            OperationContext context,
            ReadOnlyMemory<AddReferenceOperation> operations,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < operations.Length; ii++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddReferenceOperation operation = operations.Span[ii];
                try
                {
                    operation.SetError(await AddReferenceAsync(context, operation.Item, cancellationToken)
                        .ConfigureAwait(false));
                }
                catch (Exception exception) when (IsOperationFailure(exception, cancellationToken))
                {
                    operation.SetException(exception);
                }
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Calls <see cref="DeleteReferenceAsync(OperationContext, DeleteReferencesItem, CancellationToken)"/>
        /// for every operation.
        /// </remarks>
        public virtual async ValueTask DeleteReferencesAsync(
            OperationContext context,
            ReadOnlyMemory<DeleteReferenceOperation> operations,
            CancellationToken cancellationToken = default)
        {
            for (int ii = 0; ii < operations.Length; ii++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DeleteReferenceOperation operation = operations.Span[ii];
                try
                {
                    operation.SetError(await DeleteReferenceAsync(context, operation.Item, cancellationToken)
                        .ConfigureAwait(false));
                }
                catch (Exception exception) when (IsOperationFailure(exception, cancellationToken))
                {
                    operation.SetException(exception);
                }
            }
        }

        /// <summary>
        /// Calls the override of one item with a context of its own, whose permit to change the address
        /// space ends when the call returns. An item can so not change it while the next one runs.
        /// </summary>
        /// <typeparam name="T">The type of the result.</typeparam>
        private static async ValueTask<T> InvokeItemAsync<T>(
            OperationContext context,
            Func<OperationContext, ValueTask<T>> invoke)
        {
            if (context?.Execution.NodeManagerCallbackPermit is not { } callPermit)
            {
                return await invoke(context!).ConfigureAwait(false);
            }

            var permit = new NodeManagerCallbackPermit(callPermit);
            try
            {
                using var itemContext = new OperationContext(context, permit);
                return await invoke(itemContext).ConfigureAwait(false);
            }
            finally
            {
                await permit.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Whether an exception fails one operation; a cancellation of the request ends the call.
        /// </summary>
        private static bool IsOperationFailure(Exception exception, CancellationToken cancellationToken)
        {
            return exception is not OutOfMemoryException &&
                !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);
        }
    }
}
