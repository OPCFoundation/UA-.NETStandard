// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BitFaster.Caching;
using BitFaster.Caching.Lfu;
using BitFaster.Caching.Lru;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;

namespace Opc.Ua.Client
{
    /// <summary>
    /// This node cache is a real cache and consists of three LRU caches.
    /// These caches contain nodes and references (Read and browse).
    /// Cache entries expire after not being accessed for a certain time.
    /// The cache is thread-safe and can be accessed by multiple readers.
    /// It is also limited to a capacity at which point least recently used
    /// entries will be evicted.
    /// </summary>
    public sealed class NodeCache : INodeCache, IDisposable
    {
        /// <summary>
        /// Create cache
        /// </summary>
        public NodeCache(
            INodeCacheContext context,
            ITelemetryContext telemetry,
            TimeSpan? cacheExpiry = null,
            int capacity = 4096)
        {
            m_context = context;
            m_logger = telemetry.CreateLogger<NodeCache>();
            m_capacity = capacity;
            m_stampsUntilSweep = capacity;
            cacheExpiry ??= TimeSpan.FromMinutes(5);

            BitFaster.Caching.Lru.Builder.AtomicAsyncConcurrentLruBuilder<
                NodeId,
                CacheValue<INode>
            > nodesBuilder = new ConcurrentLruBuilder<NodeId, CacheValue<INode>>()
                .WithAtomicGetOrAdd()
                .AsAsyncCache()
                .WithCapacity(capacity)
                .WithKeyComparer(NodeIdComparer.Default)
                .WithExpireAfterAccess(cacheExpiry.Value)
                .WithMetrics();
            BitFaster.Caching.Lru.Builder.AtomicAsyncConcurrentLruBuilder<
                NodeId,
                CacheValue<ArrayOf<ReferenceDescription>>
            > refsBuilder = new ConcurrentLruBuilder<NodeId, CacheValue<ArrayOf<ReferenceDescription>>>()
                .WithAtomicGetOrAdd()
                .AsAsyncCache()
                .WithCapacity(capacity)
                .WithKeyComparer(NodeIdComparer.Default)
                .WithExpireAfterAccess(cacheExpiry.Value)
                .WithMetrics();
            BitFaster.Caching.Lru.Builder.AtomicAsyncConcurrentLruBuilder<
                NodeId,
                DataValue
            > valuesBuilder = new ConcurrentLruBuilder<NodeId, DataValue>()
                .WithAtomicGetOrAdd()
                .AsAsyncCache()
                .WithCapacity(capacity)
                .WithKeyComparer(NodeIdComparer.Default)
                .WithExpireAfterAccess(cacheExpiry.Value)
                .WithMetrics();
            m_nodes = nodesBuilder.Build();
            m_values = valuesBuilder.Build();
            m_refs = refsBuilder.Build();

            m_meter = telemetry.CreateMeter();
            RegisterMetrics(m_meter, "nodes", m_nodes);
            RegisterMetrics(m_meter, "values", m_values);
            RegisterMetrics(m_meter, "references", m_refs);
        }

        /// <summary>
        /// Dispose the underlying meter.
        /// </summary>
        public void Dispose()
        {
            m_meter.Dispose();
        }

        private static void RegisterMetrics<TKey, TValue>(
            Meter meter,
            string cacheTag,
            IAsyncCache<TKey, TValue> cache)
            where TKey : notnull
        {
            KeyValuePair<string, object?>[] tag =
            [
                new KeyValuePair<string, object?>("cache", cacheTag)
            ];

            meter.CreateObservableCounter(
                "opc.ua.client.nodecache.hits",
                () =>
                {
                    Optional<ICacheMetrics> metrics = cache.Metrics;
                    return new Measurement<long>(metrics.HasValue ? metrics.Value!.Hits : 0, tag);
                },
                description: "Number of cache hits in the OPC UA client node cache.");

            meter.CreateObservableCounter(
                "opc.ua.client.nodecache.misses",
                () =>
                {
                    Optional<ICacheMetrics> metrics = cache.Metrics;
                    return new Measurement<long>(metrics.HasValue ? metrics.Value!.Misses : 0, tag);
                },
                description: "Number of cache misses in the OPC UA client node cache.");

            meter.CreateObservableCounter(
                "opc.ua.client.nodecache.evictions",
                () =>
                {
                    Optional<ICacheMetrics> metrics = cache.Metrics;
                    return new Measurement<long>(metrics.HasValue ? metrics.Value!.Evicted : 0, tag);
                },
                description: "Number of evictions from the OPC UA client node cache.");

            meter.CreateObservableGauge(
                "opc.ua.client.nodecache.size",
                () => new Measurement<long>(cache.Count, tag),
                description: "Current number of entries in the OPC UA client node cache.");
        }

        /// <summary>
        /// Node metrics
        /// </summary>
        public ICacheMetrics? NodesMetrics => m_nodes.Metrics.Value;

        /// <summary>
        /// Value metrics
        /// </summary>
        public ICacheMetrics? ValuesMetrics => m_values.Metrics.Value;

        /// <summary>
        /// References metrics
        /// </summary>
        public ICacheMetrics? ReferencesMetrics => m_refs.Metrics.Value;

        /// <inheritdoc/>
        public NamespaceTable NamespaceUris => m_context.NamespaceUris;

        /// <summary>
        /// Gets the source for session-owned metadata when only this cache was supplied to a tracker.
        /// </summary>
        internal ISessionClient? Session => (m_context as NodeCacheContext)?.Session;

        /// <summary>
        /// Allows tests to complete a competing fetch between a cache miss and the ownership claim.
        /// </summary>
        internal Func<NodeId, Task>? BeforeFetchClaimForTest { get; set; }

        /// <inheritdoc/>
        public async ValueTask<INode> GetNodeAsync(NodeId nodeId, CancellationToken ct)
        {
            if (nodeId.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid);
            }
            m_discovery.Value?.Track(nodeId);
            for (int attempt = 0; ; attempt++)
            {
                CheckFetchAttempt(attempt, ct);
                CacheStamp generation = GetCacheStamp(nodeId);
                if (TryGetNode(nodeId, generation, out INode? node))
                {
                    return node;
                }

                if (BeforeFetchClaimForTest is { } beforeClaim)
                {
                    await beforeClaim(nodeId).ConfigureAwait(false);
                }
                bool isOwner;
                PendingFetch<NodeFetchResult> pending;
                lock (m_cacheLock)
                {
                    if (!IsCurrent(generation))
                    {
                        continue;
                    }
                    if (TryGetNode(nodeId, generation, out node))
                    {
                        return node;
                    }
                    pending = ClaimFetch(m_pendingNodes, nodeId, generation, null, out isOwner);
                }
                if (isOwner)
                {
                    _ = FetchNodeToCacheAsync(nodeId, pending);
                }
                NodeFetchResult fetched;
                try
                {
                    fetched = await pending.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    ReleaseWaiter(pending);
                }
                if (IsCurrent(pending.Generation))
                {
                    if (!isOwner && m_discovery.Value != null)
                    {
                        RememberDiscoveredNode(nodeId, new CacheValue<INode>(pending.Generation, fetched.Node));
                        if (!fetched.References.IsNull)
                        {
                            RememberDiscoveredReferences(
                                nodeId,
                                new CacheValue<ArrayOf<ReferenceDescription>>(pending.Generation, fetched.References));
                        }
                    }
                    return fetched.Node;
                }
            }
        }

        /// <inheritdoc/>
        public async ValueTask<ArrayOf<INode>> GetNodesAsync(
            ArrayOf<NodeId> nodeIds,
            CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                CheckFetchAttempt(attempt, ct);
                var result = new List<INode?>(nodeIds.Count);
                var notFound = new List<NodeId>();
                var generations = new Dictionary<NodeId, CacheStamp>(NodeIdComparer.Default);
                foreach (NodeId nodeId in nodeIds)
                {
                    m_discovery.Value?.Track(nodeId);
                    CacheStamp generation = GetCacheStamp(nodeId);
                    generations.TryAdd(nodeId, generation);
                    if (TryGetNode(nodeId, generation, out INode? node))
                    {
                        result.Add(node);
                        continue;
                    }
                    notFound.Add(nodeId);
                    result.Add(null);
                }
                if (notFound.Count != 0)
                {
                    await FetchRemainingAsync(notFound, result, generations, ct).ConfigureAwait(false);
                }
                if (generations.Values.All(IsCurrent))
                {
                    Debug.Assert(!result.Any(r => r == null)); // None now should be null
                    return result.ToArrayOf()!;
                }
            }
        }

        /// <inheritdoc/>
        public ValueTask<DataValue> GetValueAsync(NodeId nodeId, CancellationToken ct)
        {
            m_discovery.Value?.Track(nodeId);
            return m_values.TryGet(nodeId, out DataValue dataValue)
                ? new ValueTask<DataValue>(dataValue)
                : FindAsyncCore(nodeId, ct);
            ValueTask<DataValue> FindAsyncCore(NodeId nodeId, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                INodeCacheContext context = m_context;
                CancellationToken lifetime = ValueFetchLifetime;
                return new ValueTask<DataValue>(m_values.GetOrAddAsync(
                    nodeId,
                    async key => await context.FetchValueAsync(null, key, lifetime)
                        .ConfigureAwait(false)).AsTask().WaitAsync(ct));
            }
        }

        /// <inheritdoc/>
        public ValueTask<ArrayOf<DataValue>> GetValuesAsync(
            ArrayOf<NodeId> nodeIds,
            CancellationToken ct)
        {
            int count = nodeIds.Count;
            var result = new List<DataValue>(nodeIds.Count);
            if (count != 0)
            {
                // Track the slots to fill explicitly: an empty DataValue is a
                // legal cached or returned value, so it cannot double as the
                // marker of a missing slot.
                var notFound = new List<NodeId>();
                var missingIndices = new List<int>();
                foreach (NodeId nodeId in nodeIds)
                {
                    m_discovery.Value?.Track(nodeId);
                    if (m_values.TryGet(nodeId, out DataValue dataValue))
                    {
                        result.Add(dataValue);
                        continue;
                    }
                    notFound.Add(nodeId);
                    missingIndices.Add(result.Count);
                    result.Add(default);
                }
                if (notFound.Count != 0)
                {
                    return FetchRemainingAsync(notFound, missingIndices, result, ct);
                }
            }
            return new ValueTask<ArrayOf<DataValue>>(result.ToArrayOf());
        }

        /// <inheritdoc/>
        public ValueTask<ArrayOf<INode>> GetReferencesAsync(
            NodeId nodeId,
            NodeId referenceTypeId,
            bool isInverse,
            bool includeSubtypes,
            CancellationToken ct)
        {
            // Only an exact reference type can be answered on the caller's
            // thread. Classifying subtypes may have to walk the type hierarchy
            // over the network, and doing that synchronously is a
            // sync-over-async wait that can starve the thread pool.
            return !includeSubtypes &&
                TryGetReferences(nodeId, out ArrayOf<ReferenceDescription> references)
                ? GetNodesAsync(
                    SelectTargets(references, isInverse, t => t == referenceTypeId),
                    ct)
                : FindReferencesAsyncCore(nodeId, referenceTypeId, isInverse, includeSubtypes, ct);

            async ValueTask<ArrayOf<INode>> FindReferencesAsyncCore(
                NodeId nodeId,
                NodeId referenceTypeId,
                bool isInverse,
                bool includeSubtypes,
                CancellationToken ct)
            {
                if (includeSubtypes)
                {
                    await LoadTypeHierarchyAsync([referenceTypeId], ct).ConfigureAwait(false);
                }
                ArrayOf<ReferenceDescription> references = await GetOrAddReferencesAsync(nodeId, ct)
                    .ConfigureAwait(false);
                HashSet<NodeId> matching = await ResolveMatchingReferenceTypesAsync(
                    references,
                    [referenceTypeId],
                    includeSubtypes,
                    [],
                    ct).ConfigureAwait(false);
                return await GetNodesAsync(
                    SelectTargets(references, isInverse, matching.Contains),
                    ct)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public ValueTask<ArrayOf<INode>> GetReferencesAsync(
            ArrayOf<NodeId> nodeIds,
            ArrayOf<NodeId> referenceTypeIds,
            bool isInverse,
            bool includeSubtypes,
            CancellationToken ct)
        {
            return FindReferencesAsyncCore(
                nodeIds,
                referenceTypeIds,
                isInverse,
                includeSubtypes,
                ct);

            async ValueTask<ArrayOf<INode>> FindReferencesAsyncCore(
                ArrayOf<NodeId> nodeIds,
                ArrayOf<NodeId> referenceTypeIds,
                bool isInverse,
                bool includeSubtypes,
                CancellationToken ct)
            {
                if (includeSubtypes && !IsTypeHierarchyLoaded(referenceTypeIds))
                {
                    await LoadTypeHierarchyAsync(referenceTypeIds, ct).ConfigureAwait(false);
                }

                // Walk the inputs in the caller's order - and only in that
                // order. Emitting the targets of the already cached inputs
                // first and the freshly fetched ones afterwards reorders the
                // result, which silently mispairs it for every consumer that
                // matches results back to inputs positionally.
                Dictionary<NodeId, ArrayOf<ReferenceDescription>> bySource =
                    await GetReferenceSetsAsync(nodeIds, ct).ConfigureAwait(false);
                var targetIds = new List<NodeId>();
                // How each reference type classifies, shared across the
                // inputs: they mostly use the same handful of types.
                var classified = new Dictionary<NodeId, bool>();
                for (int i = 0; i < nodeIds.Count; i++)
                {
                    NodeId nodeId = nodeIds[i];
                    if (nodeId.IsNull)
                    {
                        continue;
                    }
                    ArrayOf<ReferenceDescription> references = bySource[nodeId];
                    HashSet<NodeId> matching = await ResolveMatchingReferenceTypesAsync(
                        references,
                        referenceTypeIds,
                        includeSubtypes,
                        classified,
                        ct).ConfigureAwait(false);
                    targetIds.AddRange(SelectTargets(references, isInverse, matching.Contains));
                }
                return await GetNodesAsync(targetIds.ToArrayOf(), ct).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public ValueTask LoadTypeHierarchyAsync(
            ArrayOf<NodeId> typeIds,
            CancellationToken ct)
        {
            // The visited set is not just an optimisation: a server answering
            // HasSubtype with a cycle would otherwise recurse until the process
            // runs out of stack.
            return LoadTypeHierarchyCoreAsync(typeIds, [], ct);
        }

        /// <summary>
        /// The deepest type hierarchy that is walked below a type. Deeper
        /// hierarchies fail with <see cref="StatusCodes.BadQueryTooComplex"/>
        /// when they are loaded, and are not searched further when a reference
        /// type is looked up by name.
        /// </summary>
        public const int MaxTypeHierarchyDepth = 256;

        private async ValueTask LoadTypeHierarchyCoreAsync(
            ArrayOf<NodeId> typeIds,
            HashSet<NodeId> visited,
            CancellationToken ct)
        {
            // One level of subtypes per pass, iteratively: the depth of the
            // hierarchy is chosen by the server.
            ArrayOf<NodeId> pending = typeIds;
            for (int depth = 0; ; depth++)
            {
                pending = pending.Filter(id => !id.IsNull && visited.Add(id));
                if (pending.Count == 0)
                {
                    return;
                }
                if (depth > MaxTypeHierarchyDepth)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadQueryTooComplex,
                        "The type hierarchy is deeper than {0} levels.",
                        MaxTypeHierarchyDepth);
                }

                ArrayOf<INode> nodes = await GetReferencesAsync(
                    pending,
                    [ReferenceTypeIds.HasSubtype],
                    false,
                    false,
                    ct)
                .ConfigureAwait(false);
                if (nodes.Count == 0)
                {
                    return;
                }
                pending = nodes.ConvertAll(n => ToNodeId(n.NodeId));
            }
        }

        /// <summary>
        /// Selects the target node ids of the references that point the
        /// requested way and whose reference type
        /// <paramref name="isMatchingType"/> accepts. Pure lookups: all
        /// classification that may need the network happens beforehand in
        /// <see cref="ResolveMatchingReferenceTypesAsync"/>.
        /// </summary>
        private ArrayOf<NodeId> SelectTargets(
            ArrayOf<ReferenceDescription> references,
            bool isInverse,
            Func<NodeId, bool> isMatchingType)
        {
            return references
                .Filter(r => r.IsForward == !isInverse && isMatchingType(r.ReferenceTypeId))
                .ConvertAll(r => ToNodeId(r.NodeId))
                .Filter(n => !n.IsNull);
        }

        /// <summary>
        /// Resolves which reference types used by <paramref name="references"/>
        /// are one of <paramref name="referenceTypeIds"/> or, with
        /// <paramref name="includeSubtypes"/>, a subtype of one.
        /// </summary>
        /// <remarks>
        /// This runs asynchronously and before any filtering on purpose. The
        /// filter used to classify each reference with a synchronous subtype
        /// walk that blocked on the network whenever a type was not cached.
        /// Against the atomic reference cache that wait can depend on a fetch
        /// already in flight for the same type, whose own continuations need a
        /// thread-pool thread - with enough such waits the pool starves and
        /// the browse never completes.
        /// </remarks>
        /// <param name="references">The references to classify.</param>
        /// <param name="referenceTypeIds">The requested reference types.</param>
        /// <param name="includeSubtypes">Whether subtypes also match.</param>
        /// <param name="classified">Classification of each reference type
        /// seen so far; shared by a caller that resolves several reference
        /// sets against the same requested types.</param>
        /// <param name="ct">Cancellation token.</param>
        private async ValueTask<HashSet<NodeId>> ResolveMatchingReferenceTypesAsync(
            ArrayOf<ReferenceDescription> references,
            ArrayOf<NodeId> referenceTypeIds,
            bool includeSubtypes,
            Dictionary<NodeId, bool> classified,
            CancellationToken ct)
        {
            var matching = new HashSet<NodeId>();
            for (int i = 0; i < references.Count; i++)
            {
                NodeId referenceTypeId = references[i].ReferenceTypeId;
                if (!classified.TryGetValue(referenceTypeId, out bool isMatch))
                {
                    for (int j = 0; j < referenceTypeIds.Count && !isMatch; j++)
                    {
                        NodeId requested = referenceTypeIds[j];
                        isMatch = referenceTypeId == requested ||
                            (includeSubtypes &&
                                await IsSubTypeLenientAsync(referenceTypeId, requested, ct)
                                    .ConfigureAwait(false));
                    }
                    classified[referenceTypeId] = isMatch;
                }
                if (isMatch)
                {
                    matching.Add(referenceTypeId);
                }
            }
            return matching;
        }

        /// <summary>
        /// Whether <paramref name="subTypeId"/> is <paramref name="superTypeId"/>
        /// or a subtype of it. A type the server refuses to browse counts as
        /// having no supertype, so it cannot fail the whole operation.
        /// </summary>
        private async ValueTask<bool> IsSubTypeLenientAsync(
            NodeId subTypeId,
            NodeId superTypeId,
            CancellationToken ct)
        {
            if (subTypeId == superTypeId)
            {
                return true;
            }
            // Iterative with cycle detection: a server answering HasSubtype
            // with a cycle would otherwise walk forever. The visited set is
            // only allocated once the walk goes deeper than any real hierarchy
            // does, because this runs per reference type; past that point only
            // a repeated NodeId ends the walk, so a legitimately deep custom
            // hierarchy is never cut short.
            int depth = 0;
            HashSet<NodeId>? visited = null;
            NodeId current = subTypeId;
            while (!current.IsNull)
            {
                ArrayOf<ReferenceDescription> references = await GetOrAddReferencesLenientAsync(current, ct)
                    .ConfigureAwait(false);
                current = GetSuperTypeFromReferences(references);
                if (current.IsNull)
                {
                    return false;
                }
                if (current == superTypeId)
                {
                    return true;
                }
                if (++depth > kTypeHierarchyDepthBeforeCycleTracking &&
                    !(visited ??= [subTypeId]).Add(current))
                {
                    m_logger.CycleDetectedInTypeHierarchy(subTypeId);
                    return false;
                }
            }
            return false;
        }

        /// <summary>
        /// <see cref="GetOrAddReferencesAsync"/> for the bulk and hierarchy
        /// walks: a node the server refuses to browse is reported as having
        /// no references so it cannot fail the whole operation. Nothing is
        /// cached for it (the factory faulted), so a later direct lookup
        /// still surfaces the error and a later retry can still succeed.
        /// </summary>
        private async ValueTask<ArrayOf<ReferenceDescription>> GetOrAddReferencesLenientAsync(
            NodeId nodeId,
            CancellationToken ct)
        {
            try
            {
                return await GetOrAddReferencesAsync(nodeId, ct).ConfigureAwait(false);
            }
            catch (ServiceResultException sre) when (IsPerNodeBrowseFailure(sre.StatusCode))
            {
                m_logger.ReferencesUnavailableForNode(nodeId, sre.StatusCode);
                return [];
            }
        }

        /// <summary>
        /// Whether a status is one Browse reports for a single node rather
        /// than for the whole call. Only those may be absorbed as "this node
        /// contributes no references": a session, channel or timeout failure
        /// says nothing about the node and swallowing it would hand the caller
        /// a silently incomplete result for every remaining input as well.
        /// </summary>
        private static bool IsPerNodeBrowseFailure(StatusCode statusCode)
        {
            return statusCode == StatusCodes.BadNodeIdInvalid ||
                statusCode == StatusCodes.BadNodeIdUnknown ||
                statusCode == StatusCodes.BadNodeClassInvalid ||
                statusCode == StatusCodes.BadReferenceTypeIdInvalid ||
                statusCode == StatusCodes.BadBrowseDirectionInvalid ||
                statusCode == StatusCodes.BadUserAccessDenied ||
                statusCode == StatusCodes.BadSecurityModeInsufficient ||
                statusCode == StatusCodes.BadViewIdUnknown ||
                statusCode == StatusCodes.BadViewParameterMismatch ||
                statusCode == StatusCodes.BadViewVersionInvalid ||
                statusCode == StatusCodes.BadNotReadable ||
                statusCode == StatusCodes.BadNotSupported;
        }

        /// <inheritdoc/>
        public void Clear()
        {
            lock (m_cacheLock)
            {
                Interlocked.Increment(ref m_clearGeneration);
                m_nodeGenerations.Clear();
                m_stampsUntilSweep = m_capacity;
                InvalidateDiscoveries(NodeId.Null);
                m_nodes.Clear();
                m_values.Clear();
                m_refs.Clear();
            }
        }

        /// <inheritdoc/>
        public void InvalidateNode(NodeId nodeId)
        {
            if (nodeId.IsNull)
            {
                return;
            }
            lock (m_cacheLock)
            {
                if (m_nodeGenerations.TryRemove(nodeId, out WeakReference<CacheStamp>? reference) &&
                    reference.TryGetTarget(out CacheStamp? stamp))
                {
                    stamp.Invalidated = true;
                }
                InvalidateDiscoveries(nodeId);
                m_nodes.TryRemove(nodeId);
                m_values.TryRemove(nodeId);
                m_refs.TryRemove(nodeId);
            }
        }

        // IAsyncNodeTable / IAsyncTypeTable / INodeCache implementation

        /// <inheritdoc/>
        public StringTable ServerUris => m_context.ServerUris;

        /// <inheritdoc/>
        IAsyncTypeTable IAsyncNodeTable.TypeTree => this;

        /// <summary>
        /// Legacy synchronous type table adapter for backwards compatibility with
        /// callers that expect <see cref="ITypeTable"/>.
        /// </summary>
        public ITypeTable TypeTree => this.AsTypeTable();

        /// <summary>
        /// Cancels the underlying shared value fetch when the cache owner stops, not when one waiter leaves.
        /// </summary>
        internal CancellationToken ValueFetchLifetime { get; init; }

        /// <inheritdoc/>
        public async ValueTask<bool> ExistsAsync(ExpandedNodeId nodeId, CancellationToken ct)
        {
            return await FindAsync(nodeId, ct).ConfigureAwait(false) != null;
        }

        /// <inheritdoc/>
        public async ValueTask<INode?> FindAsync(ExpandedNodeId nodeId, CancellationToken ct)
        {
            if (nodeId.IsNull)
            {
                return null;
            }
            var localId = ExpandedNodeId.ToNodeId(nodeId, NamespaceUris);
            if (localId.IsNull)
            {
                return null;
            }
            try
            {
                return await GetNodeAsync(localId, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                m_logger.CouldNotFindNodeNodeIdError(
                    nodeId,
                    e.Message);
                return null;
            }
        }

        /// <inheritdoc/>
        /// <inheritdoc/>
        public async ValueTask<INode?> FindAsync(
            ExpandedNodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            bool includeSubtypes,
            QualifiedName browseName,
            CancellationToken ct)
        {
            NodeId localSourceId = ToNodeId(sourceId);
            if (localSourceId.IsNull)
            {
                return null;
            }
            ArrayOf<INode> nodes = await GetReferencesAsync(
                localSourceId, referenceTypeId, isInverse, includeSubtypes, ct)
                .ConfigureAwait(false);
            foreach (INode node in nodes.ToList())
            {
                if (node.BrowseName == browseName)
                {
                    return node;
                }
            }
            return null;
        }

        /// <inheritdoc/>
        public async ValueTask<ArrayOf<INode>> FindAsync(
            ExpandedNodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            bool includeSubtypes,
            CancellationToken ct)
        {
            NodeId localSourceId = ToNodeId(sourceId);
            if (localSourceId.IsNull)
            {
                return new List<INode>();
            }
            return await GetReferencesAsync(
                localSourceId, referenceTypeId, isInverse, includeSubtypes, ct)
                .ConfigureAwait(false);
        }

        /// <inheritdoc/>
        /// <summary>
        /// Populate a node's <see cref="Node.ReferenceTable"/> from references
        /// fetched from the server. Mirrors legacy NodeCache behavior so callers
        /// can introspect references without an extra round trip.
        /// </summary>
        private async ValueTask<ArrayOf<ReferenceDescription>> PopulateReferenceTableAsync(
            NodeId localId,
            Node node,
            CancellationToken ct,
            bool useCache = true)
        {
            try
            {
                ArrayOf<ReferenceDescription> references = useCache
                    ? await GetOrAddReferencesAsync(localId, ct).ConfigureAwait(false)
                    : await m_context.FetchReferencesAsync(null, localId, ct).ConfigureAwait(false);
                foreach (ReferenceDescription reference in references)
                {
                    ExpandedNodeId targetId = reference.NodeId;
                    if (targetId.IsAbsolute)
                    {
                        targetId = ExpandedNodeId.ToNodeId(targetId, NamespaceUris);
                    }
                    node.ReferenceTable.Add(
                        reference.ReferenceTypeId,
                        !reference.IsForward,
                        targetId);
                }
                return references;
            }
            catch (Exception e) when (e is not OperationCanceledException and not UnstableTypeDiscoveryException)
            {
                m_logger.CouldNotFetchReferencesNodeNodeId(
                    localId,
                    e.Message);
                return default;
            }
        }

        private async Task FetchNodeToCacheAsync(NodeId nodeId, PendingFetch<NodeFetchResult> pending)
        {
            CancellationToken ct = pending.Batch.Token;
            try
            {
                Node node = await m_context.FetchNodeAsync(
                    null,
                    nodeId,
                    NodeClass.Unspecified,
                    ct: ct).ConfigureAwait(false);
                ArrayOf<ReferenceDescription> references = await PopulateReferenceTableAsync(
                    nodeId, node, ct).ConfigureAwait(false);
                CacheNode(nodeId, node, pending.Generation, pending.Batch);
                pending.Completion.TrySetResult(new NodeFetchResult(node, references));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                pending.Completion.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                pending.Completion.TrySetException(ex);
            }
            finally
            {
                RemovePending(m_pendingNodes, nodeId, pending);
                pending.Batch.Release();
            }
        }

        /// <inheritdoc/>
        public async ValueTask<Node?> FetchNodeAsync(
            ExpandedNodeId nodeId,
            CancellationToken ct = default)
        {
            var localId = ExpandedNodeId.ToNodeId(nodeId, NamespaceUris);
            if (localId.IsNull)
            {
                return null;
            }
            try
            {
                // Force-refresh semantics: fetch directly from the server. We do not
                // update the LRU cache here because BitFaster's atomic-async LRU
                // exhibits hang behavior with sequential AddOrUpdate/GetOrAddAsync.
                Node node = await m_context.FetchNodeAsync(null, localId, ct: ct)
                    .ConfigureAwait(false);
                _ = await PopulateReferenceTableAsync(localId, node, ct, useCache: false).ConfigureAwait(false);
                return node;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                m_logger.CouldNotFetchNodeNodeIdError(
                    nodeId,
                    e.Message);
                return null;
            }
        }

        /// <inheritdoc/>
        public async ValueTask<ArrayOf<Node?>> FetchNodesAsync(
            ArrayOf<ExpandedNodeId> nodeIds,
            CancellationToken ct = default)
        {
            if (nodeIds.IsEmpty)
            {
                return [];
            }
            ArrayOf<NodeId> localIds =
                nodeIds.ConvertAll(id => ExpandedNodeId.ToNodeId(id, NamespaceUris));
            (ArrayOf<Node> nodes, ArrayOf<ServiceResult> errors) =
                await m_context.FetchNodesAsync(null, localIds, ct: ct)
                    .ConfigureAwait(false);

            // Populate each node's ReferenceTable so callers can introspect
            // references without extra round trips. Mirrors legacy NodeCache.
            (ArrayOf<ArrayOf<ReferenceDescription>> referenceList, ArrayOf<ServiceResult> refErrors) =
                await m_context.FetchReferencesAsync(null, localIds, ct).ConfigureAwait(false);

            var result = new List<Node?>(nodes.Count);
            for (int i = 0; i < nodes.Count; i++)
            {
                if (ServiceResult.IsBad(errors[i]))
                {
                    result.Add(null);
                    continue;
                }
                if (!ServiceResult.IsBad(refErrors[i]))
                {
                    foreach (ReferenceDescription reference in referenceList[i])
                    {
                        ExpandedNodeId targetId = reference.NodeId;
                        if (targetId.IsAbsolute)
                        {
                            targetId = ExpandedNodeId.ToNodeId(targetId, NamespaceUris);
                        }
                        nodes[i].ReferenceTable.Add(
                            reference.ReferenceTypeId,
                            !reference.IsForward,
                            targetId);
                    }
                }
                result.Add(nodes[i]);
            }
            return result;
        }

        /// <inheritdoc/>
        public async ValueTask<bool> IsKnownAsync(ExpandedNodeId typeId, CancellationToken ct)
        {
            return await FindAsync(typeId, ct).ConfigureAwait(false) != null;
        }

        /// <inheritdoc/>
        public async ValueTask<bool> IsKnownAsync(NodeId typeId, CancellationToken ct)
        {
            if (typeId.IsNull)
            {
                return false;
            }
            try
            {
                await GetNodeAsync(typeId, ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return false;
            }
        }

        /// <inheritdoc/>
        public ValueTask<NodeId> FindSuperTypeAsync(ExpandedNodeId typeId, CancellationToken ct)
        {
            return FindSuperTypeAsync(ToNodeId(typeId), ct);
        }

        /// <inheritdoc/>
        public ValueTask<NodeId> FindSuperTypeAsync(NodeId typeId, CancellationToken ct)
        {
            return TryGetReferences(typeId, out ArrayOf<ReferenceDescription> references)
                ? new ValueTask<NodeId>(GetSuperTypeFromReferences(references))
                : FindSuperTypeAsyncCore(typeId, ct);

            async ValueTask<NodeId> FindSuperTypeAsyncCore(NodeId typeId, CancellationToken ct)
            {
                ArrayOf<ReferenceDescription> references = await GetOrAddReferencesAsync(typeId, ct)
                    .ConfigureAwait(false);
                return GetSuperTypeFromReferences(references);
            }
        }

        /// <inheritdoc/>
        public async ValueTask<ArrayOf<NodeId>> FindSubTypesAsync(
            ExpandedNodeId typeId,
            CancellationToken ct)
        {
            NodeId localId = ToNodeId(typeId);
            if (localId.IsNull)
            {
                return new List<NodeId>();
            }
            ArrayOf<INode> subtypes = await GetReferencesAsync(
                localId, ReferenceTypeIds.HasSubtype, false, false, ct)
                .ConfigureAwait(false);
            return subtypes.ConvertAll(n => ToNodeId(n.NodeId)).Filter(n => !n.IsNull);
        }

        /// <inheritdoc/>
        public async ValueTask<bool> IsTypeOfAsync(
            ExpandedNodeId subTypeId,
            ExpandedNodeId superTypeId,
            CancellationToken ct)
        {
            if (subTypeId == superTypeId)
            {
                return true;
            }
            NodeId localSubTypeId = ToNodeId(subTypeId);
            NodeId localSuperTypeId = ToNodeId(superTypeId);
            if (localSubTypeId.IsNull || localSuperTypeId.IsNull)
            {
                return false;
            }
            return await IsTypeOfAsync(localSubTypeId, localSuperTypeId, ct)
                .ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async ValueTask<bool> IsTypeOfAsync(
            NodeId subTypeId,
            NodeId superTypeId,
            CancellationToken ct)
        {
            if (subTypeId == superTypeId)
            {
                return true;
            }
            NodeId current = subTypeId;
            HashSet<NodeId>? visited = null;
            while (!current.IsNull)
            {
                NodeId superType = await FindSuperTypeAsync(current, ct).ConfigureAwait(false);
                if (superType.IsNull)
                {
                    break;
                }
                if (superType == superTypeId)
                {
                    return true;
                }
                // Guard against a server reporting a cyclic subtype relation,
                // which would otherwise spin here forever.
                visited ??= [subTypeId];
                if (!visited.Add(superType))
                {
                    m_logger.CycleDetectedInTypeHierarchy(subTypeId);
                    break;
                }
                current = superType;
            }
            return false;
        }

        /// <inheritdoc/>
        public async ValueTask<QualifiedName> FindReferenceTypeNameAsync(
            NodeId referenceTypeId,
            CancellationToken ct)
        {
            if (referenceTypeId.IsNull)
            {
                return QualifiedName.Null;
            }
            try
            {
                INode node = await GetNodeAsync(referenceTypeId, ct).ConfigureAwait(false);
                return node.BrowseName;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return QualifiedName.Null;
            }
        }

        /// <inheritdoc/>
        public async ValueTask<NodeId> FindReferenceTypeAsync(
            QualifiedName browseName,
            CancellationToken ct)
        {
            if (browseName.IsNull)
            {
                return NodeId.Null;
            }
            return await FindReferenceTypeInHierarchyAsync(
                ReferenceTypeIds.References, browseName, ct)
                .ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async ValueTask<bool> IsEncodingOfAsync(
            ExpandedNodeId encodingId,
            ExpandedNodeId datatypeId,
            CancellationToken ct)
        {
            NodeId localEncodingId = ToNodeId(encodingId);
            if (localEncodingId.IsNull)
            {
                return false;
            }
            NodeId localDatatypeId = ToNodeId(datatypeId);
            // DataType --HasEncoding--> Encoding: inverse from encoding gives datatype
            ArrayOf<INode> dataTypes = await GetReferencesAsync(
                localEncodingId, ReferenceTypeIds.HasEncoding, true, false, ct)
                .ConfigureAwait(false);
            foreach (INode dataType in dataTypes.ToList())
            {
                if (ToNodeId(dataType.NodeId) == localDatatypeId)
                {
                    return true;
                }
            }
            return false;
        }

        /// <inheritdoc/>
        public async ValueTask<bool> IsEncodingForAsync(
            NodeId expectedTypeId,
            ExtensionObject value,
            CancellationToken ct)
        {
            if (value.IsNull)
            {
                return false;
            }
            NodeId encodingId = ToNodeId(value.TypeId);
            if (encodingId.IsNull)
            {
                return false;
            }
            if (expectedTypeId == encodingId)
            {
                return true;
            }
            // DataType --HasEncoding--> Encoding: inverse from encoding gives datatype
            ArrayOf<INode> dataTypes = await GetReferencesAsync(
                encodingId, ReferenceTypeIds.HasEncoding, true, false, ct)
                .ConfigureAwait(false);
            foreach (INode dataType in dataTypes.ToList())
            {
                if (ToNodeId(dataType.NodeId) == expectedTypeId)
                {
                    return true;
                }
            }
            return false;
        }

        /// <inheritdoc/>
        public async ValueTask<bool> IsEncodingForAsync(
            NodeId expectedTypeId,
            Variant value,
            CancellationToken ct)
        {
            if (value.IsNull)
            {
                return false;
            }
            if (expectedTypeId.IsNull)
            {
                return true;
            }
            NodeId actualTypeId = TypeInfo.GetDataTypeId(value, m_context.NamespaceUris);
            if (await IsTypeOfAsync(actualTypeId, expectedTypeId, ct).ConfigureAwait(false))
            {
                return true;
            }
            // allow matches for non-structure values where actual type is a supertype of expected
            if (actualTypeId != DataTypes.Structure)
            {
                return await IsTypeOfAsync(expectedTypeId, actualTypeId, ct)
                    .ConfigureAwait(false);
            }
            if (value.TryGetValue(out ExtensionObject extension))
            {
                return await IsEncodingForAsync(expectedTypeId, extension, ct)
                    .ConfigureAwait(false);
            }
            if (value.TryGetValue(out ArrayOf<ExtensionObject> extensions))
            {
                foreach (ExtensionObject ext in extensions.ToList())
                {
                    if (!await IsEncodingForAsync(expectedTypeId, ext, ct)
                        .ConfigureAwait(false))
                    {
                        return false;
                    }
                }
                return true;
            }
            return false;
        }

        /// <inheritdoc/>
        public async ValueTask<NodeId> FindDataTypeIdAsync(
            ExpandedNodeId encodingId,
            CancellationToken ct)
        {
            NodeId localId = ToNodeId(encodingId);
            if (localId.IsNull)
            {
                return NodeId.Null;
            }
            return await FindDataTypeIdAsync(localId, ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async ValueTask<NodeId> FindDataTypeIdAsync(
            NodeId encodingId,
            CancellationToken ct)
        {
            if (encodingId.IsNull)
            {
                return NodeId.Null;
            }
            // DataType --HasEncoding--> Encoding: inverse from encoding gives datatype
            ArrayOf<INode> dataTypes = await GetReferencesAsync(
                encodingId, ReferenceTypeIds.HasEncoding, true, false, ct)
                .ConfigureAwait(false);
            if (dataTypes.Count > 0)
            {
                return ToNodeId(dataTypes[0].NodeId);
            }
            return NodeId.Null;
        }

        /// <summary>
        /// Selects reference targets and enforces the caller's limit before fetching target attributes.
        /// </summary>
        internal async ValueTask<ArrayOf<INode>> GetBoundedReferencesAsync(
            ArrayOf<NodeId> sources, NodeId referenceType, bool isInverse, int maximum,
            Func<ReferenceDescription, bool>? include, CancellationToken ct)
        {
            Dictionary<NodeId, ArrayOf<ReferenceDescription>> bySource = await GetReferenceSetsAsync(sources, ct)
                .ConfigureAwait(false);
            var targets = new List<NodeId>();
            foreach (NodeId source in sources)
            {
                // GetReferenceSetsAsync omits sources whose namespace URI has no local mapping.
                if (source.IsNull)
                {
                    continue;
                }
                foreach (ReferenceDescription reference in bySource[source])
                {
                    if (reference.IsForward == isInverse ||
                        reference.ReferenceTypeId != referenceType ||
                        (include != null && !include(reference)))
                    {
                        continue;
                    }
                    NodeId target = ToNodeId(reference.NodeId);
                    if (target.IsNull)
                    {
                        continue;
                    }
                    if (targets.Count == maximum)
                    {
                        throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                            "Too many reference targets for the configured discovery limit.");
                    }
                    targets.Add(target);
                }
            }
            return await GetNodesAsync(targets.ToArrayOf(), ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Searches the reference type hierarchy starting from
        /// <paramref name="startNodeId"/> depth first, in the order the
        /// subtypes are returned, for a node whose BrowseName matches
        /// <paramref name="browseName"/>. The walk keeps its own stack, and
        /// does not descend below <see cref="MaxTypeHierarchyDepth"/>.
        /// </summary>
        private async ValueTask<NodeId> FindReferenceTypeInHierarchyAsync(
            NodeId startNodeId,
            QualifiedName browseName,
            CancellationToken ct)
        {
            if (startNodeId.IsNull)
            {
                return NodeId.Null;
            }
            var visited = new HashSet<NodeId>();
            var stack = new Stack<(NodeId NodeId, int Depth)>();
            stack.Push((startNodeId, 0));
            while (stack.Count > 0)
            {
                (NodeId nodeId, int depth) = stack.Pop();
                if (!visited.Add(nodeId))
                {
                    continue;
                }

                INode node;
                try
                {
                    node = await GetNodeAsync(nodeId, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // the subtree of a node that cannot be read is not searched.
                    continue;
                }
                if (node.BrowseName == browseName)
                {
                    return nodeId;
                }
                if (depth >= MaxTypeHierarchyDepth)
                {
                    continue;
                }
                ArrayOf<INode> subtypes = await GetReferencesAsync(
                    nodeId, ReferenceTypeIds.HasSubtype, false, false, ct)
                    .ConfigureAwait(false);

                // pushed in reverse, so the first subtype is searched first.
                for (int ii = subtypes.Count - 1; ii >= 0; ii--)
                {
                    NodeId subtypeId = ToNodeId(subtypes[ii].NodeId);
                    if (!subtypeId.IsNull && !visited.Contains(subtypeId))
                    {
                        stack.Push((subtypeId, depth + 1));
                    }
                }
            }
            return NodeId.Null;
        }

        /// <summary>
        /// Retains successful lookups across the discovery and registration passes of a single load.
        /// </summary>
        internal IDisposable BeginDiscovery()
        {
            return new Discovery(this, m_discovery);
        }

        /// <summary>
        /// Gets a browse completed in the current discovery scope, without initiating another one.
        /// </summary>
        internal bool TryGetDiscoveredReferences(NodeId id, out ArrayOf<ReferenceDescription> references)
        {
            Discovery? discovery = m_discovery.Value;
            if (discovery != null &&
                discovery.References.TryGetValue(id, out CacheValue<ArrayOf<ReferenceDescription>> entry) &&
                IsCurrent(entry.Generation))
            {
                references = entry.Value;
                return true;
            }
            references = default;
            return false;
        }

        /// <summary>
        /// A target's name is usable only while the target has not been invalidated since Browse.
        /// </summary>
        internal bool IsEncodingNameCurrent(ReferenceDescription reference)
        {
            return m_encodingTargets.TryGetValue(reference, out CacheStamp? target) && IsCurrent(target);
        }

        /// <summary>
        /// Get or add references to cache
        /// </summary>
        private async ValueTask<ArrayOf<ReferenceDescription>> GetOrAddReferencesAsync(
            NodeId nodeId,
            CancellationToken ct)
        {
            if (nodeId.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid);
            }
            for (int attempt = 0; ; attempt++)
            {
                CheckFetchAttempt(attempt, ct);
                CacheStamp generation = GetCacheStamp(nodeId);
                if (TryGetReferences(nodeId, out ArrayOf<ReferenceDescription> references))
                {
                    return references;
                }

                if (BeforeFetchClaimForTest is { } beforeClaim)
                {
                    await beforeClaim(nodeId).ConfigureAwait(false);
                }
                PendingFetch<ArrayOf<ReferenceDescription>>? pending = ClaimReferences(
                    nodeId, generation, null, out references, out bool isOwner);
                if (pending == null)
                {
                    if (IsCurrent(generation))
                    {
                        return references;
                    }
                    continue;
                }
                if (isOwner)
                {
                    _ = FetchReferencesAsync([nodeId], [pending]);
                }
                try
                {
                    references = await pending.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    ReleaseWaiter(pending);
                }
                if (IsCurrent(pending.Generation))
                {
                    RememberDiscoveredReferences(
                        nodeId,
                        new CacheValue<ArrayOf<ReferenceDescription>>(pending.Generation, references));
                    return references;
                }
            }
        }

        private PendingFetch<ArrayOf<ReferenceDescription>>? ClaimReferences(
            NodeId id,
            CacheStamp generation,
            FetchBatch? owned,
            out ArrayOf<ReferenceDescription> references,
            out bool isOwner)
        {
            lock (m_cacheLock)
            {
                // Publication and removal of a completed fetch can both follow the initial miss.
                if (TryGetReferences(id, out references) || !IsCurrent(generation))
                {
                    isOwner = false;
                    return null;
                }
                return ClaimFetch(m_pendingReferences, id, generation, owned, out isOwner);
            }
        }

        private void NormalizeReferences(ArrayOf<ReferenceDescription> references, long browseGeneration)
        {
            foreach (ReferenceDescription reference in references)
            {
                if (reference.NodeId.IsAbsolute)
                {
                    reference.NodeId = ToNodeId(reference.NodeId);
                }
                if (reference.IsForward &&
                    reference.ReferenceTypeId == ReferenceTypeIds.HasEncoding &&
                    !reference.NodeId.IsNull &&
                    !string.IsNullOrEmpty(reference.BrowseName.Name))
                {
                    // Keep the target stamp alive only as long as the description. If the model
                    // changed in flight, we cannot prove the returned name is still current.
                    CacheStamp target = GetCacheStamp(ToNodeId(reference.NodeId));
                    if (browseGeneration == Volatile.Read(ref m_browseGeneration))
                    {
                        m_encodingTargets.GetValue(reference, _ => target);
                    }
                }
            }
        }

        /// <summary>
        /// Keep hits and fetched references together even when the batch exceeds the LRU capacity.
        /// The session browser splits the misses at the server limits and follows continuation points.
        /// </summary>
        private async ValueTask<Dictionary<NodeId, ArrayOf<ReferenceDescription>>> GetReferenceSetsAsync(
            ArrayOf<NodeId> nodeIds,
            CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                CheckFetchAttempt(attempt, ct);
                var results = new Dictionary<NodeId, ArrayOf<ReferenceDescription>>(nodeIds.Count);
                var pending = new List<(NodeId Id, PendingFetch<ArrayOf<ReferenceDescription>> Fetch)>();
                var ownedIds = new List<NodeId>();
                var ownedFetches = new List<PendingFetch<ArrayOf<ReferenceDescription>>>();
                FetchBatch? owned = null;
                var generations = new Dictionary<NodeId, CacheStamp>(NodeIdComparer.Default);
                for (int i = 0; i < nodeIds.Count; i++)
                {
                    NodeId id = nodeIds[i];
                    if (id.IsNull || generations.ContainsKey(id))
                    {
                        continue;
                    }
                    CacheStamp generation = GetCacheStamp(id);
                    generations.Add(id, generation);
                    if (TryGetReferences(id, out ArrayOf<ReferenceDescription> references))
                    {
                        results.Add(id, references);
                        continue;
                    }

                    if (BeforeFetchClaimForTest is { } beforeClaim)
                    {
                        await beforeClaim(id).ConfigureAwait(false);
                    }
                    PendingFetch<ArrayOf<ReferenceDescription>>? fetch = ClaimReferences(
                        id, generation, owned, out references, out bool isOwner);
                    if (fetch == null)
                    {
                        results.Add(id, references);
                        continue;
                    }
                    pending.Add((id, fetch));
                    if (isOwner)
                    {
                        owned = fetch.Batch;
                        ownedIds.Add(id);
                        ownedFetches.Add(fetch);
                    }
                }

                if (ownedIds.Count > 0)
                {
                    _ = FetchReferencesAsync(ownedIds.ToArrayOf(), ownedFetches);
                }

                try
                {
                    foreach ((NodeId id, PendingFetch<ArrayOf<ReferenceDescription>> fetch) in pending)
                    {
                        try
                        {
                            ArrayOf<ReferenceDescription> references = await fetch.Completion.Task
                                .WaitAsync(ct)
                                .ConfigureAwait(false);
                            if (IsCurrent(fetch.Generation))
                            {
                                RememberDiscoveredReferences(
                                    id,
                                    new CacheValue<ArrayOf<ReferenceDescription>>(fetch.Generation, references));
                            }
                            results[id] = references;
                        }
                        catch (ServiceResultException sre) when (IsPerNodeBrowseFailure(sre.StatusCode))
                        {
                            m_logger.ReferencesUnavailableForNode(id, sre.StatusCode);
                            results[id] = [];
                        }
                    }
                }
                finally
                {
                    foreach ((NodeId Id, PendingFetch<ArrayOf<ReferenceDescription>> Fetch) entry in pending)
                    {
                        ReleaseWaiter(entry.Fetch);
                    }
                }

                if (generations.Values.All(IsCurrent))
                {
                    return results;
                }
            }
        }

        private async Task FetchReferencesAsync(
            ArrayOf<NodeId> nodeIds,
            IList<PendingFetch<ArrayOf<ReferenceDescription>>> pending)
        {
            FetchBatch batch = pending[0].Batch;
            CancellationToken ct = batch.Token;
            long browseGeneration = Volatile.Read(ref m_browseGeneration);
            try
            {
                if (nodeIds.Count == 1)
                {
                    ArrayOf<ReferenceDescription> references = await m_context
                        .FetchReferencesAsync(null, nodeIds[0], ct)
                        .ConfigureAwait(false);
                    NormalizeReferences(references, browseGeneration);
                    CacheReferences(nodeIds[0], references, pending[0]);
                    pending[0].Completion.TrySetResult(references);
                    return;
                }

                ResultSet<ArrayOf<ReferenceDescription>> response = await m_context
                    .FetchReferencesAsync(null, nodeIds, ct)
                    .ConfigureAwait(false);
                for (int i = 0; i < nodeIds.Count; i++)
                {
                    NodeId id = nodeIds[i];
                    ServiceResult error = response.Errors[i];
                    if (ServiceResult.IsBad(error))
                    {
                        pending[i].Completion.TrySetException(new ServiceResultException(error));
                        continue;
                    }

                    ArrayOf<ReferenceDescription> references = response.Results[i];
                    NormalizeReferences(references, browseGeneration);
                    CacheReferences(id, references, pending[i]);
                    pending[i].Completion.TrySetResult(references);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                foreach (PendingFetch<ArrayOf<ReferenceDescription>> fetch in pending)
                {
                    fetch.Completion.TrySetCanceled(ct);
                }
            }
            catch (Exception ex)
            {
                foreach (PendingFetch<ArrayOf<ReferenceDescription>> fetch in pending)
                {
                    fetch.Completion.TrySetException(ex);
                }
            }
            finally
            {
                for (int i = 0; i < nodeIds.Count; i++)
                {
                    RemovePending(m_pendingReferences, nodeIds[i], pending[i]);
                }
                batch.Release();
            }
        }

        /// <summary>
        /// Fetch remaining nodes not yet in the result list
        /// </summary>
        private async ValueTask<ArrayOf<INode>> FetchRemainingAsync(
            List<NodeId> remainingIds,
            List<INode?> result,
            Dictionary<NodeId, CacheStamp> generations,
            CancellationToken ct)
        {
            Debug.Assert(result.Count(r => r == null) == remainingIds.Count);

            var indices = new Dictionary<NodeId, int>(remainingIds.Count);
            var localIds = new List<NodeId>(remainingIds.Count);
            foreach (NodeId id in remainingIds)
            {
                if (indices.TryAdd(id, localIds.Count))
                {
                    localIds.Add(id);
                }
            }
            (ArrayOf<Node> nodes, ArrayOf<ServiceResult> readErrors) =
                await m_context.FetchNodesAsync(null, localIds, ct: ct)
                    .ConfigureAwait(false);

            Debug.Assert(nodes.Count == localIds.Count);
            Debug.Assert(readErrors.Count == localIds.Count);

            var toBrowse = new List<NodeId>();
            for (int i = 0; i < localIds.Count; i++)
            {
                if (!ServiceResult.IsBad(readErrors[i]) && nodes[i].ReferenceTable.Count == 0)
                {
                    toBrowse.Add(localIds[i]);
                }
            }
            Dictionary<NodeId, ArrayOf<ReferenceDescription>> bySource =
                await GetReferenceSetsAsync(toBrowse.ToArrayOf(), ct).ConfigureAwait(false);
            for (int index = 0; index < localIds.Count; index++)
            {
                if (!ServiceResult.IsBad(readErrors[index]))
                {
                    if (bySource.TryGetValue(localIds[index], out ArrayOf<ReferenceDescription> references))
                    {
                        foreach (ReferenceDescription reference in references)
                        {
                            nodes[index].ReferenceTable.Add(
                                reference.ReferenceTypeId,
                                !reference.IsForward,
                                reference.NodeId);
                        }
                    }
                    CacheNode(localIds[index], nodes[index], generations[localIds[index]]);
                }
                else
                {
                    // The placeholder that goes into the result carries
                    // NodeClass Unspecified and no attributes. It is not
                    // cached, but without this it is indistinguishable from a
                    // node the server genuinely described that way.
                    m_logger.NodeReadFailedPlaceholderReturned(
                        localIds[index],
                        readErrors[index].StatusCode);
                }
            }
            int missingIndex = 0;
            for (int i = 0; i < result.Count; i++)
            {
                if (result[i] == null)
                {
                    result[i] = nodes[indices[remainingIds[missingIndex++]]];
                }
            }
            Debug.Assert(!result.Any(r => r == null)); // None now should be null
            return result.ToArrayOf()!;
        }

        /// <summary>
        /// Fetch remaining nodes not yet in the result list
        /// </summary>
        private async ValueTask<ArrayOf<DataValue>> FetchRemainingAsync(
            List<NodeId> remainingIds,
            List<int> missingIndices,
            List<DataValue> result,
            CancellationToken ct)
        {
            Debug.Assert(missingIndices.Count == remainingIds.Count);

            // fetch nodes and references from server.
            (ArrayOf<DataValue> values, ArrayOf<ServiceResult> readErrors) =
                await m_context.FetchValuesAsync(null, remainingIds.ToArrayOf(), ct: ct)
                .ConfigureAwait(false);

            Debug.Assert(values.Count == remainingIds.Count);
            Debug.Assert(readErrors.Count == remainingIds.Count);
            for (int index = 0; index < remainingIds.Count; index++)
            {
                if (ServiceResult.IsBad(readErrors[index]))
                {
                    values = values.ReplaceItem(
                        values[index].WithStatus(readErrors[index].StatusCode),
                        index);
                }

                if (StatusCode.IsGood(values[index].StatusCode))
                {
                    // Add to cache
                    m_values.AddOrUpdate(remainingIds[index], values[index]);
                }
                result[missingIndices[index]] = values[index];
            }
            return result.ToArrayOf();
        }

        /// <summary>
        /// Check whether type hierarchy is loaded
        /// </summary>
        private bool IsTypeHierarchyLoaded(ArrayOf<NodeId> typeIds)
        {
            // One level per pass, so a cached hierarchy deeper than the limit
            // is reported as not loaded and the loader applies the limit.
            // Cyclic HasSubtype answers end at the visited set.
            var level = typeIds.Filter(nodeId => !nodeId.IsNull).ToList();
            var visited = new HashSet<NodeId>();
            for (int depth = 0; level.Count > 0; depth++)
            {
                var next = new List<NodeId>();
                foreach (NodeId typeId in level)
                {
                    if (!visited.Add(typeId))
                    {
                        continue;
                    }
                    if (depth > MaxTypeHierarchyDepth ||
                        !TryGetReferences(typeId, out ArrayOf<ReferenceDescription> references))
                    {
                        return false;
                    }
                    foreach (ReferenceDescription reference in references)
                    {
                        if (reference.ReferenceTypeId == ReferenceTypeIds.HasSubtype &&
                            reference.IsForward &&
                            !reference.NodeId.IsAbsolute)
                        {
                            next.Add(ToNodeId(reference.NodeId));
                        }
                    }
                }
                level = next;
            }
            return true;
        }

        /// <summary>
        /// Get supertype from references
        /// </summary>
        private NodeId GetSuperTypeFromReferences(ArrayOf<ReferenceDescription> references)
        {
            ArrayOf<NodeId> superTypes = references
                .Filter(r => !r.IsForward && r.ReferenceTypeId == ReferenceTypeIds.HasSubtype)
                .ConvertAll(r => ExpandedNodeId.ToNodeId(r.NodeId, NamespaceUris));
            return superTypes.IsEmpty ? NodeId.Null : superTypes.Span[0];
        }

        /// <summary>
        /// Convert an expanded node id to a node id. Resolves the namespace URI
        /// against <see cref="NamespaceUris"/> for absolute identifiers; returns
        /// <see cref="NodeId.Null"/> if the URI is unknown.
        /// </summary>
        private NodeId ToNodeId(ExpandedNodeId expandedNodeId)
        {
            return ExpandedNodeId.ToNodeId(expandedNodeId, NamespaceUris);
        }

        private bool TryGetNode(NodeId id, CacheStamp generation, [NotNullWhen(true)] out INode? node)
        {
            Discovery? discovery = m_discovery.Value;
            if (discovery != null &&
                discovery.Nodes.TryGetValue(id, out CacheValue<INode> entry) &&
                entry.Generation == generation &&
                IsCurrent(generation))
            {
                node = entry.Value;
                return true;
            }
            if (!m_nodes.TryGet(id, out CacheValue<INode> cached) ||
                cached.Generation != generation ||
                !IsCurrent(generation))
            {
                node = null;
                return false;
            }
            node = cached.Value;
            RememberDiscoveredNode(id, cached);
            return true;
        }

        private bool TryGetReferences(NodeId id, out ArrayOf<ReferenceDescription> references)
        {
            if (TryGetDiscoveredReferences(id, out references))
            {
                return true;
            }
            m_discovery.Value?.Track(id);
            if (!m_refs.TryGet(id, out CacheValue<ArrayOf<ReferenceDescription>> cached) ||
                !IsCurrent(cached.Generation))
            {
                references = default;
                return false;
            }
            references = cached.Value;
            RememberDiscoveredReferences(id, cached);
            return true;
        }

        private void RememberDiscoveredNode(NodeId id, CacheValue<INode> node)
        {
            Discovery? discovery = m_discovery.Value;
            if (discovery != null)
            {
                discovery.Nodes[id] = node;
            }
        }

        private void RememberDiscoveredReferences(
            NodeId id,
            CacheValue<ArrayOf<ReferenceDescription>> references)
        {
            Discovery? discovery = m_discovery.Value;
            if (discovery != null)
            {
                // Cache hits and joined requests did not necessarily run NormalizeReferences
                // in this load. The encoding name can be used without reading its target.
                foreach (ReferenceDescription reference in references.Value)
                {
                    if (reference.IsForward &&
                        reference.ReferenceTypeId == ReferenceTypeIds.HasEncoding &&
                        !reference.NodeId.IsNull)
                    {
                        discovery.Track(reference.NodeId.InnerNodeId);
                    }
                }
                discovery.References[id] = references;
            }
        }

        private void InvalidateDiscoveries(NodeId id)
        {
            // Targets are unknown until Browse returns. Keep the in-flight name check
            // conservative without restarting loads that do not depend on the changed node.
            Interlocked.Increment(ref m_browseGeneration);
            foreach (Discovery discovery in m_activeDiscoveries)
            {
                discovery.Invalidate(id);
            }
        }

        private CacheStamp GetCacheStamp(NodeId id)
        {
            if (m_nodeGenerations.TryGetValue(id, out WeakReference<CacheStamp>? reference) &&
                reference.TryGetTarget(out CacheStamp? stamp))
            {
                return stamp;
            }

            lock (m_cacheLock)
            {
                if (m_nodeGenerations.TryGetValue(id, out reference) && reference.TryGetTarget(out stamp))
                {
                    return stamp;
                }

                // Only entries, active loads and outstanding fetches own stamps. Amortize the
                // sweep over at least as many new lookups as there are live stamps.
                if (--m_stampsUntilSweep == 0)
                {
                    foreach (KeyValuePair<NodeId, WeakReference<CacheStamp>> entry in m_nodeGenerations)
                    {
                        if (!entry.Value.TryGetTarget(out _))
                        {
                            m_nodeGenerations.TryRemove(entry.Key, out _);
                        }
                    }
                    m_stampsUntilSweep = Math.Max(m_capacity, m_nodeGenerations.Count);
                }

                stamp = new CacheStamp(m_clearGeneration);
                m_nodeGenerations[id] = new WeakReference<CacheStamp>(stamp);
                return stamp;
            }
        }

        private void CheckFetchAttempt(int attempt, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (attempt >= ComplexTypeSystem.MaxDiscoveryAttempts && m_discovery.Value != null)
            {
                throw new UnstableTypeDiscoveryException();
            }
        }

        private bool IsCurrent(CacheStamp stamp)
        {
            return !stamp.Invalidated && stamp.ClearGeneration == Volatile.Read(ref m_clearGeneration);
        }

        private void CacheNode(NodeId id, INode node, CacheStamp generation, FetchBatch? batch = null)
        {
            lock (m_cacheLock)
            {
                if (!IsCurrent(generation) || batch?.Waiters == 0)
                {
                    return;
                }
                var cached = new CacheValue<INode>(generation, node);
                m_nodes.AddOrUpdate(id, cached);
                RememberDiscoveredNode(id, cached);
            }
        }

        private void CacheReferences(
            NodeId id,
            ArrayOf<ReferenceDescription> references,
            PendingFetch<ArrayOf<ReferenceDescription>> pending)
        {
            lock (m_cacheLock)
            {
                if (!IsCurrent(pending.Generation) || pending.Batch.Waiters == 0)
                {
                    return;
                }
                var cached = new CacheValue<ArrayOf<ReferenceDescription>>(pending.Generation, references);
                m_refs.AddOrUpdate(id, cached);
            }
        }

        /// <summary>
        /// Claim under m_cacheLock so a new waiter cannot join a batch after its last waiter leaves.
        /// </summary>
        /// <typeparam name="T">The value produced by the pending fetch.</typeparam>
        private static PendingFetch<T> ClaimFetch<T>(
            Dictionary<NodeId, PendingFetch<T>> pendingOperations,
            NodeId id,
            CacheStamp generation,
            FetchBatch? owned,
            out bool isOwner)
        {
            if (pendingOperations.TryGetValue(id, out PendingFetch<T>? existing) &&
                existing.Generation == generation &&
                existing.Batch.Waiters > 0 &&
                !existing.Completion.Task.IsFaulted)
            {
                isOwner = false;
                existing.Batch.Waiters++;
                return existing;
            }
            isOwner = true;
            var created = new PendingFetch<T>(generation, owned);
            created.Batch.Waiters++;
            pendingOperations[id] = created;
            return created;
        }

        private void RemovePending<T>(
            Dictionary<NodeId, PendingFetch<T>> pendingOperations,
            NodeId id,
            PendingFetch<T> pending)
        {
            lock (m_cacheLock)
            {
                if (pendingOperations.TryGetValue(id, out PendingFetch<T>? current) && current == pending)
                {
                    pendingOperations.Remove(id);
                }
            }
        }

        private void ReleaseWaiter<T>(PendingFetch<T> pending)
        {
            lock (m_cacheLock)
            {
                if (--pending.Batch.Waiters != 0)
                {
                    return;
                }
            }
            // Cancellation callbacks can re-enter the cache.
            pending.Batch.Release(cancelIfRunning: !pending.Completion.Task.IsCompleted);
        }

        /// <summary>
        /// An async flow owns its snapshot. A nested load restores the caller's snapshot on exit.
        /// </summary>
        private sealed class Discovery : IComplexTypeLoadScope
        {
            public Discovery(NodeCache owner, AsyncLocal<Discovery?> current)
            {
                m_owner = owner;
                m_current = current;
                m_previous = current.Value;
                lock (owner.m_cacheLock)
                {
                    owner.m_activeDiscoveries.Add(this);
                }
                current.Value = this;
            }

            public long Generation => Volatile.Read(ref m_generation);

            public ConcurrentDictionary<NodeId, CacheValue<INode>> Nodes { get; } = new();

            public ConcurrentDictionary<NodeId, CacheValue<ArrayOf<ReferenceDescription>>> References { get; } = new();

            public void Track(NodeId id)
            {
                lock (m_owner.m_cacheLock)
                {
                    m_inputs.Add(id);
                }
            }

            public void Invalidate(NodeId id)
            {
                if (id.IsNull || m_inputs.Contains(id))
                {
                    Interlocked.Increment(ref m_generation);
                }
            }

            public void Dispose()
            {
                m_current.Value = m_previous;
                lock (m_owner.m_cacheLock)
                {
                    m_owner.m_activeDiscoveries.Remove(this);
                    m_inputs.Clear();
                }
                Nodes.Clear();
                References.Clear();
            }

            private readonly NodeCache m_owner;
            private readonly AsyncLocal<Discovery?> m_current;
            private readonly Discovery? m_previous;
            private readonly HashSet<NodeId> m_inputs = new(NodeIdComparer.Default);
            private long m_generation;
        }

        /// <summary>
        /// Identifies one cache state without invalidating unrelated nodes.
        /// </summary>
        private sealed class CacheStamp(long clearGeneration)
        {
            public long ClearGeneration { get; } = clearGeneration;

            public volatile bool Invalidated;
        }

        private readonly record struct CacheValue<T>(CacheStamp Generation, T Value);

        private readonly record struct NodeFetchResult(INode Node, ArrayOf<ReferenceDescription> References);

        /// <summary>
        /// All nodes in one server request share a cancellation token. The fetch and the last
        /// waiter each release it once so disposal cannot race a cancellation callback.
        /// </summary>
        private sealed class FetchBatch : IDisposable
        {
            public int Waiters { get; set; }

            public CancellationToken Token => m_source.Token;

            public void Release(bool cancelIfRunning = false)
            {
                try
                {
                    if (cancelIfRunning && Volatile.Read(ref m_released) == 0)
                    {
                        m_source.Cancel();
                    }
                }
                finally
                {
                    if (Interlocked.Exchange(ref m_released, 1) != 0)
                    {
                        Dispose();
                    }
                }
            }

            public void Dispose()
            {
                m_source.Dispose();
            }

            private readonly CancellationTokenSource m_source = new();
            private int m_released;
        }

        private sealed class PendingFetch<T>(CacheStamp generation, FetchBatch? batch)
        {
            public CacheStamp Generation { get; } = generation;

            public FetchBatch Batch { get; } = batch ?? new FetchBatch();

            public TaskCompletionSource<T> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// Levels the synchronous type-of walk climbs before it starts
        /// tracking visited nodes. Deeper than any real type hierarchy, so
        /// the common case stays allocation free; it is not a bound on the
        /// walk, only on where exact cycle detection starts.
        /// </summary>
        private const int kTypeHierarchyDepthBeforeCycleTracking = 64;

        private readonly AsyncLocal<Discovery?> m_discovery = new();
        private readonly HashSet<Discovery> m_activeDiscoveries = [];
        private readonly Lock m_cacheLock = new();
        private readonly int m_capacity;

        private readonly ConcurrentDictionary<NodeId, WeakReference<CacheStamp>> m_nodeGenerations =
            new(NodeIdComparer.Default);

        private readonly ConditionalWeakTable<ReferenceDescription, CacheStamp> m_encodingTargets = new();

        private readonly Dictionary<NodeId, PendingFetch<NodeFetchResult>> m_pendingNodes =
            new(NodeIdComparer.Default);

        private readonly Dictionary<NodeId, PendingFetch<ArrayOf<ReferenceDescription>>>
            m_pendingReferences = new(NodeIdComparer.Default);

        private long m_browseGeneration;
        private long m_clearGeneration;
        private int m_stampsUntilSweep;
        private readonly IAsyncCache<NodeId, CacheValue<INode>> m_nodes;
        private readonly IAsyncCache<NodeId, CacheValue<ArrayOf<ReferenceDescription>>> m_refs;
        private readonly IAsyncCache<NodeId, DataValue> m_values;
        private readonly INodeCacheContext m_context;
        private readonly Meter m_meter;
        private readonly ILogger m_logger;
    }

    /// <summary>
    /// Source-generated log messages for <see cref="NodeCache"/>.
    /// </summary>
    internal static partial class NodeCacheLog
    {
        [LoggerMessage(EventId = ClientEventIds.NodeCache + 0, Level = LogLevel.Error,
            Message = "Could not find node {NodeId}: {Error}")]
        public static partial void CouldNotFindNodeNodeIdError(
            this ILogger logger,
            ExpandedNodeId nodeId,
            [SensitiveText] string error);

        [LoggerMessage(EventId = ClientEventIds.NodeCache + 1, Level = LogLevel.Error,
            Message = "Could not fetch references for node {NodeId}: {Error}")]
        public static partial void CouldNotFetchReferencesNodeNodeId(
            this ILogger logger,
            NodeId nodeId,
            [SensitiveText] string error);

        [LoggerMessage(EventId = ClientEventIds.NodeCache + 2, Level = LogLevel.Error,
            Message = "Could not fetch node {NodeId}: {Error}")]
        public static partial void CouldNotFetchNodeNodeIdError(
            this ILogger logger,
            ExpandedNodeId nodeId,
            [SensitiveText] string error);

        [LoggerMessage(EventId = ClientEventIds.NodeCache + 3, Level = LogLevel.Warning,
            Message = "Cycle detected while walking the type hierarchy of {NodeId}; " +
                "the server reported a subtype relation that loops back on itself.")]
        public static partial void CycleDetectedInTypeHierarchy(
            this ILogger logger,
            NodeId nodeId);

        [LoggerMessage(EventId = ClientEventIds.NodeCache + 4, Level = LogLevel.Warning,
            Message = "Reading node {NodeId} failed with {StatusCode}; a placeholder " +
                "node with NodeClass Unspecified is returned for it.")]
        public static partial void NodeReadFailedPlaceholderReturned(
            this ILogger logger,
            NodeId nodeId,
            StatusCode statusCode);

        [LoggerMessage(EventId = ClientEventIds.NodeCache + 5, Level = LogLevel.Warning,
            Message = "Browsing node {NodeId} failed with {StatusCode}; it is treated " +
                "as having no references for this operation and is not cached.")]
        public static partial void ReferencesUnavailableForNode(
            this ILogger logger,
            NodeId nodeId,
            StatusCode statusCode);
    }
}
