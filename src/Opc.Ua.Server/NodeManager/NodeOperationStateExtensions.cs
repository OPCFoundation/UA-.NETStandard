// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Calls a node manager directly, outside the dispatch of a request, with
    /// the processing state of the operations created for the call.
    /// </summary>
    /// <remarks>
    /// The server dispatches a request with one state array shared by all
    /// node managers. A caller that invokes one node manager directly, for
    /// example a test or a node manager that forwards to another, can use
    /// these overloads instead: they create the state of each operation with
    /// its parsed index range (<see cref="NodeOperationState.Create(ArrayOf{ReadValueId})"/>)
    /// and return it, so the caller can see which operations were processed.
    /// </remarks>
    public static class NodeOperationStateExtensions
    {
        /// <summary>
        /// Reads the values of the nodes with new processing state.
        /// </summary>
        /// <returns>The processing state of the operations.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="nodeManager"/> is <c>null</c>.</exception>
        public static async ValueTask<NodeOperationState[]> ReadAsync(
            this IReadAsyncNodeManager nodeManager,
            OperationContext context,
            double maxAge,
            ArrayOf<ReadValueId> nodesToRead,
            IList<DataValue> values,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            if (nodeManager == null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            NodeOperationState[] states = NodeOperationState.Create(nodesToRead);
            await nodeManager.ReadAsync(context, maxAge, nodesToRead, states, values, errors, cancellationToken)
                .ConfigureAwait(false);
            return states;
        }

        /// <summary>
        /// Writes the values of the nodes with new processing state.
        /// </summary>
        /// <returns>The processing state of the operations.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="nodeManager"/> is <c>null</c>.</exception>
        public static async ValueTask<NodeOperationState[]> WriteAsync(
            this IWriteAsyncNodeManager nodeManager,
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            IList<ServiceResult> errors,
            CancellationToken cancellationToken = default)
        {
            if (nodeManager == null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            NodeOperationState[] states = NodeOperationState.Create(nodesToWrite);
            await nodeManager.WriteAsync(context, nodesToWrite, states, errors, cancellationToken)
                .ConfigureAwait(false);
            return states;
        }
    }
}
