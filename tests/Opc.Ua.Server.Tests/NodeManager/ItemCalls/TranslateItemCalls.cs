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
    /// The steps of a TranslateBrowsePathsToNodeIds request as one call per step, for mocked
    /// node managers.
    /// </summary>
    public interface ITranslateItemCalls
    {
        ValueTask TranslateBrowsePathAsync(
            OperationContext context,
            NodeHandle sourceHandle,
            RelativePathElement relativePath,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds,
            CancellationToken cancellationToken);
    }

    internal static class TranslateItemCallsExtensions
    {
        /// <summary>
        /// Gets the mock that receives every translate operation of the node manager as a call
        /// of its own.
        /// </summary>
        public static Mock<ITranslateItemCalls> TranslateCalls(this Mock<IAsyncNodeManager> mock)
        {
            if (!ItemCallMocks<ITranslateItemCalls>.GetOrCreate(mock, out Mock<ITranslateItemCalls> calls))
            {
                return calls;
            }
            mock.Setup(value => value.TranslateBrowsePathsAsync(
                    It.IsAny<OperationContext>(),
                    It.IsAny<ReadOnlyMemory<TranslateOperation>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (
                    OperationContext context,
                    ReadOnlyMemory<TranslateOperation> operations,
                    CancellationToken cancellationToken) =>
                {
                    for (int ii = 0; ii < operations.Length; ii++)
                    {
                        TranslateOperation operation = operations.Span[ii];
                        var targets = new List<ExpandedNodeId>();
                        var unresolved = new List<NodeId>();
                        await calls.Object.TranslateBrowsePathAsync(
                            context, operation.Handle, operation.Element, targets, unresolved, cancellationToken)
                            .ConfigureAwait(false);
                        targets.ForEach(operation.AddTarget);
                        unresolved.ForEach(operation.AddUnresolvedTarget);
                    }
                });
            return calls;
        }
    }
}
