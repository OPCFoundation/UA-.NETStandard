// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The per-request storage behind the operation structs of one service call: the
    /// request items, the handles the routing resolved, and the result arrays that
    /// become the response. Every operation struct is a view of one index.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dispatcher rents one batch per service call (see <see cref="Rent"/>) and
    /// returns it once every node manager call of the request has completed. Node
    /// managers that run concurrently write distinct indices only, so the arrays need
    /// no locking.
    /// </para>
    /// <para>
    /// An operation struct is valid only during the node manager call it was passed to:
    /// afterwards its batch serves another request, as the arrays behind it do.
    /// </para>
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
        /// Creates an empty batch for the pool.
        /// </summary>
        private OperationBatch()
        {
            Errors = [];
        }

        /// <summary>
        /// Rents the storage of one service call from the pool of the batch type, or
        /// creates it when the pool has none. Give it back with <see cref="Return"/> once
        /// no node manager call of the request uses it any more.
        /// </summary>
        /// <param name="requests">The request items, indexed by request order.</param>
        /// <param name="handles">The resolved handles, or <c>null</c> when the service has none.</param>
        /// <param name="nodes">
        /// The in-memory nodes the routing resolved without a handle, or <c>null</c> when the
        /// service has none.
        /// </param>
        /// <param name="results">The results, or <c>null</c> when the service has none.</param>
        /// <param name="errors">The operation results.</param>
        /// <param name="indexRanges">
        /// The parsed index ranges, or <c>null</c> when no request item has one.
        /// </param>
        /// <param name="methods">The resolved methods of a Call request, or <c>null</c>.</param>
        public static OperationBatch<TRequest, TResult> Rent(
            ArrayOf<TRequest> requests,
            NodeHandle?[]? handles,
            NodeState?[]? nodes,
            TResult[]? results,
            ServiceResult[] errors,
            NumericRange[]? indexRanges,
            MethodState?[]? methods = null)
        {
            OperationBatch<TRequest, TResult>?[] pool = s_pool;
            OperationBatch<TRequest, TResult>? batch = null;
            uint start = (uint)Environment.CurrentManagedThreadId;
            for (uint ii = 0; ii < (uint)pool.Length; ii++)
            {
                ref OperationBatch<TRequest, TResult>? slot = ref pool[(start + ii) % (uint)pool.Length];
                OperationBatch<TRequest, TResult>? candidate = Volatile.Read(ref slot);
                if (candidate != null &&
                    ReferenceEquals(Interlocked.CompareExchange(ref slot, null, candidate), candidate))
                {
                    batch = candidate;
                    break;
                }
            }

            batch ??= new OperationBatch<TRequest, TResult>();
            batch.Requests = requests;
            batch.Handles = handles;
            batch.Nodes = nodes;
            batch.Results = results;
            batch.Errors = errors;
            batch.m_indexRanges = indexRanges;
            batch.m_methods = methods;
            return batch;
        }

        /// <summary>
        /// Releases what a batch of <see cref="Rent"/> references and returns it to the
        /// pool, if the pool has room. Neither the batch nor an operation of it may be used
        /// afterwards.
        /// </summary>
        public void Return()
        {
            Requests = default;
            Handles = null;
            Nodes = null;
            Results = null;
            Errors = [];
            FilterResults = null;
            MonitoredItems = null;
            m_indexRanges = null;
            m_methods = null;
            m_callCompletions = null;
            m_retainedBytes = 0;
            m_inlineCosts = null;
            m_retainedReads = null;

            OperationBatch<TRequest, TResult>?[] pool = s_pool;
            uint start = (uint)Environment.CurrentManagedThreadId;
            for (uint ii = 0; ii < (uint)pool.Length; ii++)
            {
                ref OperationBatch<TRequest, TResult>? slot = ref pool[(start + ii) % (uint)pool.Length];
                if (Volatile.Read(ref slot) == null &&
                    Interlocked.CompareExchange(ref slot, this, null) == null)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// The request items.
        /// </summary>
        public ArrayOf<TRequest> Requests { get; private set; }

        /// <summary>
        /// The parsed index ranges of the request items, by request index, or <c>null</c>
        /// when the creator of the batch did not parse them; the operation then parses the
        /// index range of its request when it is asked for it.
        /// </summary>
        public NumericRange[]? IndexRanges
        {
            get => m_indexRanges;
            init => m_indexRanges = value;
        }

        /// <summary>
        /// Returns the parsed index range of the request item at <paramref name="index"/>.
        /// </summary>
        /// <param name="index">The index of the operation in the request.</param>
        /// <param name="indexRange">The index range string of the request item.</param>
        public NumericRange GetIndexRange(int index, string? indexRange)
        {
            if (m_indexRanges is { } indexRanges)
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
        public NodeHandle?[]? Handles { get; private set; }

        /// <summary>
        /// The in-memory nodes the routing resolved without a handle, by request index.
        /// </summary>
        public NodeState?[]? Nodes { get; private set; }

        /// <summary>
        /// The methods the routing resolved for the calls of a Call request, by request index;
        /// <c>null</c> for the other services.
        /// </summary>
        public MethodState?[]? Methods
        {
            get => m_methods;
            init => m_methods = value;
        }

        /// <summary>
        /// Gets deferred completions in request order, only for Calls that staged a dependent result.
        /// </summary>
        internal Action<bool>?[]? CallCompletions => m_callCompletions;

        /// <summary>
        /// Each owner writes only its own indices. Owners may run concurrently.
        /// </summary>
        internal void DeferCallCompletion(int index, Action<bool> completion)
        {
            Action<bool>?[]? completions = Volatile.Read(ref m_callCompletions);
            if (completions is null)
            {
                var created = new Action<bool>?[Requests.Count];
                completions = Interlocked.CompareExchange(ref m_callCompletions, created, null) ?? created;
            }
            completions[index] = completion;
        }

        /// <summary>
        /// Bounds retained optional payloads across concurrently executing owners. Mandatory
        /// results are budgeted separately so a later required value can displace an earlier one.
        /// </summary>
        internal bool TryRetain(long bytes, long limit)
        {
            long current = Volatile.Read(ref m_retainedBytes);
            while (bytes <= limit - current)
            {
                long observed = Interlocked.CompareExchange(ref m_retainedBytes, current + bytes, current);
                if (observed == current)
                {
                    return true;
                }
                current = observed;
            }
            return false;
        }

        /// <summary>
        /// The extra encoded bytes per optional read. A negative entry marks a payload already
        /// omitted or a method projection already attempted during dispatch.
        /// </summary>
        internal long[]? InlineCosts => Volatile.Read(ref m_inlineCosts);

        /// <summary>
        /// Records the representation decision by index without retaining the node.
        /// </summary>
        internal void RecordInlineCost(int index, long cost)
        {
            long[]? costs = InlineCosts;
            if (costs == null)
            {
                costs = new long[Requests.Count];
                costs = Interlocked.CompareExchange(ref m_inlineCosts, costs, null) ?? costs;
            }
            costs[index] = cost;
        }

        /// <summary>
        /// Keeps the least expensive optional reads across all owners. An evicted value
        /// cannot re-enter the cheapest prefix when later results consume more space.
        /// </summary>
        internal void RetainRead(DataValue[] values, int index, long cost, long limit)
        {
            if (cost > limit)
            {
                values[index] = ResponseSizeEstimator.OmitInlineValue(values[index]);
                RecordInlineCost(index, -1);
                return;
            }
            GetReadRetention().Add(this, values, index, cost, limit);
        }

        /// <summary>
        /// Reserves space for an optional raw result until its turn to run middleware.
        /// All owners of the request share the same read-ahead allowance.
        /// </summary>
        internal bool TryReserveReadAhead(long bytes, long limit)
        {
            return bytes <= limit && GetReadRetention().TryReserve(bytes, limit);
        }

        /// <summary>
        /// Returns a reservation before fitting the completed value.
        /// </summary>
        internal void ReleaseReadAhead(long bytes)
        {
            m_retainedReads!.Release(bytes);
        }

        private ReadRetention GetReadRetention()
        {
            ReadRetention? retention = Volatile.Read(ref m_retainedReads);
            if (retention == null)
            {
                retention = new ReadRetention();
                retention = Interlocked.CompareExchange(ref m_retainedReads, retention, null) ?? retention;
            }
            return retention;
        }

        /// <summary>
        /// Serializes only optional-read accounting. No application code runs under this lock.
        /// </summary>
        private sealed class ReadRetention
        {
            public bool TryReserve(long bytes, long limit)
            {
                lock (m_gate)
                {
                    if (bytes > limit - m_total - m_pending)
                    {
                        return false;
                    }
                    m_pending += bytes;
                    return true;
                }
            }

            public void Release(long bytes)
            {
                lock (m_gate)
                {
                    m_pending -= bytes;
                }
            }

            public void Add(
                OperationBatch<TRequest, TResult> batch, DataValue[] values, int index, long cost, long limit)
            {
                lock (m_gate)
                {
                    batch.RecordInlineCost(index, cost);
                    m_total += cost;
                    m_costs.Add((cost, index));
                    while (m_total > limit)
                    {
                        (long largest, int position) = m_costs.Max;
                        m_costs.Remove((largest, position));
                        m_total -= largest;
                        values[position] = ResponseSizeEstimator.OmitInlineValue(values[position]);
                        batch.RecordInlineCost(position, -1);
                    }
                }
            }

            private readonly Lock m_gate = new();
            private readonly SortedSet<(long Cost, int Index)> m_costs = [];
            private long m_total;
            private long m_pending;
        }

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
        public TResult[]? Results { get; private set; }

        /// <summary>
        /// The operation results, by request index. A <c>null</c> entry is Good.
        /// </summary>
        public ServiceResult[] Errors { get; private set; }

        /// <summary>
        /// The monitoring filter results, by request index.
        /// </summary>
        public MonitoringFilterResult[]? FilterResults { get; private set; }

        /// <summary>
        /// The monitored items, by request index.
        /// </summary>
        public IList<IMonitoredItem>? MonitoredItems { get; private set; }

        /// <summary>
        /// The pooled batches of the batch type; an empty slot is <c>null</c>. A dispatch
        /// rents one batch per service call, so the pool covers the requests in flight up
        /// to its size; a batch that finds no free slot is left to the collector.
        /// </summary>
        private static readonly OperationBatch<TRequest, TResult>?[] s_pool =
            new OperationBatch<TRequest, TResult>?[Math.Min(64, Environment.ProcessorCount * 2)];

        private NumericRange[]? m_indexRanges;
        private MethodState?[]? m_methods;
        private Action<bool>?[]? m_callCompletions;
        private long m_retainedBytes;
        private long[]? m_inlineCosts;
        private ReadRetention? m_retainedReads;
    }
}
