// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The items of a node management request as one call per item, for mocked node managers.
    /// </summary>
    public interface INodeManagementItemCalls
    {
        ValueTask<(ServiceResult result, NodeId addedNodeId)> AddNodeAsync(
            OperationContext context, AddNodesItem item, CancellationToken cancellationToken);

        ValueTask<ServiceResult> DeleteNodeAsync(
            OperationContext context, DeleteNodesItem item, CancellationToken cancellationToken);

        ValueTask<ServiceResult> AddReferenceAsync(
            OperationContext context, AddReferencesItem item, CancellationToken cancellationToken);

        ValueTask<ServiceResult> DeleteReferenceAsync(
            OperationContext context, DeleteReferencesItem item, CancellationToken cancellationToken);
    }

    internal static class NodeManagementItemCallsExtensions
    {
        /// <summary>
        /// Gets the mock that receives every node management operation of the node manager as a
        /// call of its own. A call without a setup succeeds.
        /// </summary>
        public static Mock<INodeManagementItemCalls> NodeManagementCalls<TManager>(this Mock<TManager> mock)
            where TManager : class, IAsyncNodeManager
        {
            if (!ItemCallMocks<INodeManagementItemCalls>.GetOrCreate(mock, out Mock<INodeManagementItemCalls> calls))
            {
                return calls;
            }
            mock.Setup(value => value.AddNodesAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<ReadOnlyMemory<AddNodeOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context, ReadOnlyMemory<AddNodeOperation> operations, CancellationToken ct) =>
                    ForEachAsync(
                        operations,
                        async operation =>
                        {
                            (ServiceResult result, NodeId addedNodeId) = await calls.Object
                                .AddNodeAsync(context, operation.Item, ct).ConfigureAwait(false);
                            if (ServiceResult.IsBad(result))
                            {
                                operation.SetError(result);
                            }
                            else
                            {
                                operation.SetResult(addedNodeId, result);
                            }
                        },
                        (operation, exception) => operation.SetException(exception),
                        ct));
            mock.Setup(value => value.DeleteNodesAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<ReadOnlyMemory<DeleteNodeOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context, ReadOnlyMemory<DeleteNodeOperation> operations, CancellationToken ct) =>
                    ForEachAsync(
                        operations,
                        async operation => operation.SetError(await calls.Object
                            .DeleteNodeAsync(context, operation.Item, ct).ConfigureAwait(false) ?? ServiceResult.Good),
                        (operation, exception) => operation.SetException(exception),
                        ct));
            mock.Setup(value => value.AddReferencesAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<ReadOnlyMemory<AddReferenceOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context, ReadOnlyMemory<AddReferenceOperation> operations, CancellationToken ct) =>
                    ForEachAsync(
                        operations,
                        async operation => operation.SetError(await calls.Object
                            .AddReferenceAsync(context, operation.Item, ct).ConfigureAwait(false) ?? ServiceResult.Good),
                        (operation, exception) => operation.SetException(exception),
                        ct));
            mock.Setup(value => value.DeleteReferencesAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<ReadOnlyMemory<DeleteReferenceOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext context, ReadOnlyMemory<DeleteReferenceOperation> operations, CancellationToken ct) =>
                    ForEachAsync(
                        operations,
                        async operation => operation.SetError(await calls.Object
                            .DeleteReferenceAsync(context, operation.Item, ct).ConfigureAwait(false) ?? ServiceResult.Good),
                        (operation, exception) => operation.SetException(exception),
                        ct));
            return calls;
        }

        private static async ValueTask ForEachAsync<TOperation>(
            ReadOnlyMemory<TOperation> operations,
            Func<TOperation, Task> call,
            Action<TOperation, Exception> fail,
            CancellationToken cancellationToken)
        {
            for (int ii = 0; ii < operations.Length; ii++)
            {
                TOperation operation = operations.Span[ii];
                try
                {
                    await call(operation).ConfigureAwait(false);
                }
                catch (Exception exception)
                    when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    fail(operation, exception);
                }
            }
        }
    }
}
