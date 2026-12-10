// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The per-request storage behind the operation structs of one service call: the
    /// request items, the handles the routing resolved, and the result arrays that
    /// become the response. Every operation struct is a view of one index.
    /// </summary>
    /// <remarks>
    /// The dispatcher creates one batch per service call. Node managers that run
    /// concurrently write distinct indices only, so the arrays need no locking.
    /// </remarks>
    /// <typeparam name="TRequest">The request item type.</typeparam>
    /// <typeparam name="TResult">The result type of an operation.</typeparam>
    internal sealed class OperationBatch<TRequest, TResult>
    {
        /// <summary>
        /// Creates the storage of one service call.
        /// </summary>
        /// <param name="requests">The request items, indexed by request order.</param>
        /// <param name="handles">The resolved handles, or <c>null</c> when the service has none.</param>
        /// <param name="nodes">
        /// The in-memory nodes the routing resolved without a handle, or <c>null</c> when the
        /// service has none.
        /// </param>
        /// <param name="results">The results, or <c>null</c> when the service has none.</param>
        /// <param name="errors">The operation results.</param>
        /// <param name="filterResults">The monitoring filter results, or <c>null</c>.</param>
        /// <param name="monitoredItems">The monitored items, or <c>null</c>.</param>
        public OperationBatch(
            ArrayOf<TRequest> requests,
            NodeHandle?[]? handles,
            NodeState?[]? nodes,
            TResult[]? results,
            ServiceResult[] errors,
            MonitoringFilterResult[]? filterResults = null,
            IList<IMonitoredItem>? monitoredItems = null)
        {
            Requests = requests;
            Handles = handles;
            Nodes = nodes;
            Results = results;
            Errors = errors;
            FilterResults = filterResults;
            MonitoredItems = monitoredItems;
        }

        /// <summary>
        /// The request items.
        /// </summary>
        public ArrayOf<TRequest> Requests { get; }

        /// <summary>
        /// The parsed index ranges of the request items, by request index, or <c>null</c>
        /// when the creator of the batch did not parse them; the operation then parses the
        /// index range of its request when it is asked for it.
        /// </summary>
        public NumericRange[]? IndexRanges { get; init; }

        /// <summary>
        /// Returns the parsed index range of the request item at <paramref name="index"/>.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        /// <param name="indexRange">The index range string of the request item.</param>
        public NumericRange GetIndexRange(int index, string? indexRange)
        {
            if (IndexRanges is { } indexRanges)
            {
                return indexRanges[index];
            }
            return ParseIndexRange(indexRange);
        }

        /// <summary>
        /// Parses an index range that was validated before; an invalid or empty range
        /// yields the empty range.
        /// </summary>
        /// <param name="indexRange">The index range string.</param>
        public static NumericRange ParseIndexRange(string? indexRange)
        {
            if (string.IsNullOrEmpty(indexRange) ||
                ServiceResult.IsBad(NumericRange.Validate(indexRange!, out NumericRange range)))
            {
                return default;
            }
            return range;
        }

        /// <summary>
        /// The handles the owners returned for the routed nodes, by request index; a
        /// <c>null</c> entry where the routing resolved the in-memory node instead.
        /// </summary>
        public NodeHandle?[]? Handles { get; }

        /// <summary>
        /// The in-memory nodes the routing resolved without a handle, by request index.
        /// </summary>
        public NodeState?[]? Nodes { get; }

        /// <summary>
        /// The methods the routing resolved for the calls of a Call request, by request index;
        /// <c>null</c> for the other services.
        /// </summary>
        public MethodState?[]? Methods { get; init; }

        /// <summary>
        /// Gets the handle of an operation.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        public NodeHandle? GetHandle(int index)
        {
            return Handles?[index];
        }

        /// <summary>
        /// Gets the node of an operation: the in-memory node the routing resolved, or the
        /// node of a validated handle; <c>null</c> when the handle still has to be validated.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        public NodeState? GetNode(int index)
        {
            NodeState? node = Nodes?[index];
            if (node != null)
            {
                return node;
            }
            NodeHandle? handle = Handles?[index];
            return handle is { Validated: true } ? handle.Node : null;
        }

        /// <summary>
        /// The results, by request index.
        /// </summary>
        public TResult[]? Results { get; }

        /// <summary>
        /// The operation results, by request index. A <c>null</c> entry is Good.
        /// </summary>
        public ServiceResult[] Errors { get; }

        /// <summary>
        /// The monitoring filter results, by request index.
        /// </summary>
        public MonitoringFilterResult[]? FilterResults { get; }

        /// <summary>
        /// The monitored items, by request index.
        /// </summary>
        public IList<IMonitoredItem>? MonitoredItems { get; }
    }
}
