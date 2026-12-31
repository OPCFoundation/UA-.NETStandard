// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Tracks complete sets of NodeIds by namespace URI and exact generation on one server.
    /// </summary>
    internal sealed class NodeIdReservations
    {
        /// <summary>
        /// Creates a claim table, optionally attached to the server's current routing view.
        /// </summary>
        internal NodeIdReservations(NodeManagerRoutingTable? routes = null)
        {
            m_routes = routes;
        }

        /// <summary>
        /// Gets or sets the master lookup that takes precedence over all routing-table owners.
        /// A custom lookup cannot prove an exact owner without running application code.
        /// </summary>
        internal INodeManagerHandleLookup? HandleLookup
        {
            get => Volatile.Read(ref m_handleLookup);
            set
            {
                lock (m_lock)
                {
                    if (value is not null && m_leaseCount != 0)
                    {
                        throw new ServiceResultException(StatusCodes.BadResourceUnavailable, RetainedNodeMessage);
                    }
                    Volatile.Write(ref m_handleLookup, value);
                }
            }
        }

        /// <summary>
        /// Reserves all requested identifiers or leaves the table unchanged.
        /// A prepared replacement can overlap its slot's current generation, not another candidate.
        /// </summary>
        internal Reservation Reserve(
            NodeManagerGeneration generation,
            NamespaceTable namespaces,
            ArrayOf<NodeId> nodeIds,
            Dictionary<NodeId, NodeState>? nodes = null)
        {
            IAsyncNodeManager resource = NodeManagerGenerationRegistry.GetIdentity(generation.NodeManager);
            var claims = new Dictionary<(string NamespaceUri, NodeId Identifier), Claim>();
            foreach (NodeId nodeId in nodeIds)
            {
                (string NamespaceUri, NodeId Identifier) key = GetKey(namespaces, nodeId);
                NodeState? node = null;
                nodes?.TryGetValue(nodeId, out node);
                if (claims.ContainsKey(key))
                {
                    throw new ServiceResultException(StatusCodes.BadNodeIdExists);
                }
                claims.Add(key, new Claim(generation, resource, node));
            }

            var reservation = new Reservation(this, generation, [.. claims.Keys]);
            lock (m_lock)
            {
                generation.AttachNodeIdReservations(this);
                NodeManagerGenerationState state = generation.Gate.State;
                if (state is not (NodeManagerGenerationState.Prepared or NodeManagerGenerationState.Live))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                NodeManagerGeneration? predecessor = state == NodeManagerGenerationState.Prepared
                    ? generation.Slot.Current
                    : null;
                foreach ((string NamespaceUri, NodeId Identifier) key in claims.Keys)
                {
                    if (!m_claims.TryGetValue(key, out List<Claim>? owners))
                    {
                        continue;
                    }
                    foreach (Claim owner in owners)
                    {
                        if (!ReferenceEquals(owner.Generation, predecessor))
                        {
                            throw new ServiceResultException(StatusCodes.BadNodeIdExists);
                        }
                    }
                }
                foreach (KeyValuePair<(string NamespaceUri, NodeId Identifier), Claim> entry in claims)
                {
                    if (!m_claims.TryGetValue(entry.Key, out List<Claim>? owners))
                    {
                        owners = [];
                        m_claims.Add(entry.Key, owners);
                    }
                    owners.Add(entry.Value);
                }
            }
            return reservation;
        }

        /// <summary>
        /// Releases only the specified generation's claims, after its physical cleanup is verified.
        /// </summary>
        internal void Release(NodeManagerGeneration generation)
        {
            lock (m_lock)
            {
                if (generation.Gate.State is not (NodeManagerGenerationState.Retiring or
                    NodeManagerGenerationState.Disposed or NodeManagerGenerationState.Aborted))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                var empty = new List<(string NamespaceUri, NodeId Identifier)>();
                foreach (KeyValuePair<(string NamespaceUri, NodeId Identifier), List<Claim>> entry in m_claims)
                {
                    entry.Value.RemoveAll(owner => ReferenceEquals(owner.Generation, generation));
                    if (entry.Value.Count == 0)
                    {
                        empty.Add(entry.Key);
                    }
                }
                foreach ((string NamespaceUri, NodeId Identifier) key in empty)
                {
                    m_claims.Remove(key);
                }
            }
        }

        /// <summary>
        /// Serializes indexing against claim admission; claimed IDs may index only the reserved instance.
        /// </summary>
        /// <returns>The other instance the node displaced from the dictionary, if any.</returns>
        internal NodeState? Index(
            IAsyncNodeManager manager,
            NamespaceTable namespaces,
            PredefinedNodeDictionary dictionary,
            NodeState node,
            NodeId serviceReservation)
        {
            string? uri = namespaces.GetString(node.NodeId.NamespaceIndex);
            IAsyncNodeManager resource = NodeManagerGenerationRegistry.GetIdentity(manager);
            lock (m_lock)
            {
                if (IsRetainedNode(manager, node.NodeId))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState, RetainedNodeMessage);
                }
                bool allowReplacement = serviceReservation.IsNull;
                if (uri is not null &&
                    m_claims.TryGetValue(
                        (uri, node.NodeId.WithNamespaceIndex(0)), out List<Claim>? owners))
                {
                    bool found = false;
                    foreach (Claim claim in owners)
                    {
                        if (ReferenceEquals(claim.Node, node) &&
                            ReferenceEquals(claim.Resource, resource) &&
                            claim.Generation.Gate.State is
                                NodeManagerGenerationState.Prepared or NodeManagerGenerationState.Live)
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        throw new ServiceResultException(StatusCodes.BadNodeIdExists);
                    }
                    allowReplacement = false;
                }
                var writer = new PredefinedNodeDictionary.GuardedWriter(dictionary);
                if (allowReplacement)
                {
                    return writer.AddOrReplace(node.NodeId, node);
                }
                else if (!writer.TryAdd(node.NodeId, node) &&
                    (serviceReservation == node.NodeId ||
                        !dictionary.TryGetValue(node.NodeId, out NodeState? existing) ||
                        !ReferenceEquals(existing, node)))
                {
                    throw new ServiceResultException(StatusCodes.BadNodeIdExists);
                }
                return null;
            }
        }

        /// <summary>
        /// Serializes replacement and exact removal with first admission, using the same gate as indexing.
        /// </summary>
        /// <typeparam name="TResult">The result returned by the index operation.</typeparam>
        internal TResult Mutate<TResult>(
            IAsyncNodeManager owner,
            PredefinedNodeDictionary dictionary,
            NodeState node,
            Func<PredefinedNodeDictionary.GuardedWriter, NodeState, TResult> mutate)
        {
            lock (m_lock)
            {
                var writer = new PredefinedNodeDictionary.GuardedWriter(dictionary, IsRetainedNode(owner, node.NodeId));
                return mutate(writer, node);
            }
        }

        /// <summary>
        /// Serializes direct writes with first admission using the dictionary key, which need not
        /// equal the supplied node's NodeId. Only the prepared index operation runs under the gate.
        /// </summary>
        /// <typeparam name="TState">The already prepared value or conditional update.</typeparam>
        /// <typeparam name="TResult">The result of the dictionary operation.</typeparam>
        internal TResult Mutate<TState, TResult>(
            IAsyncNodeManager owner,
            PredefinedNodeDictionary dictionary,
            NodeId key,
            TState state,
            Func<PredefinedNodeDictionary.GuardedWriter, NodeId, TState, TResult> mutate)
        {
            lock (m_lock)
            {
                var writer = new PredefinedNodeDictionary.GuardedWriter(dictionary, IsRetainedNode(owner, key));
                return mutate(writer, key, state);
            }
        }

        /// <summary>
        /// A clear cannot introduce a shadow, but it must not remove a retained owner's entries.
        /// </summary>
        internal void Clear(IAsyncNodeManager owner, PredefinedNodeDictionary.GuardedWriter writer)
        {
            lock (m_lock)
            {
                foreach (NodeManagerGeneration generation in m_retained.Keys)
                {
                    if (generation.Represents(owner))
                    {
                        throw new ServiceResultException(StatusCodes.BadInvalidState, RetainedNodeMessage);
                    }
                }
                writer.Clear();
            }
        }

        /// <summary>
        /// Retains the current instance while the caller holds the route stable. Index writers only take
        /// the claim gate, so the instance must be resolved again inside this critical section.
        /// </summary>
        internal IDisposable? TryRetain(NodeManagerGeneration generation, NodeState node, Func<NodeState?> resolve)
        {
            lock (m_lock)
            {
                if (m_handleLookup is not null ||
                    !RoutesResolve(generation, node.NodeId) ||
                    !ReferenceEquals(resolve(), node) ||
                    (generation.NodeManager is AsyncCustomNodeManager manager &&
                        !ReferenceEquals(manager.FindNodeWithDefaultLookup(node.NodeId), node)))
                {
                    return null;
                }
                if (!m_retained.TryGetValue(generation, out Dictionary<NodeId, int>? nodes))
                {
                    nodes = [];
                    m_retained.Add(generation, nodes);
                }
                nodes.TryGetValue(node.NodeId, out int count);
                nodes[node.NodeId] = checked(count + 1);
                m_leaseCount++;
                return new RetainedNodeLease(this, generation, node.NodeId);
            }
        }

        /// <summary>
        /// Refuses a subtree mutation or owner shutdown when a requested node is retained.
        /// </summary>
        internal void CheckRetainedNodes(NodeManagerGeneration generation, HashSet<NodeId>? ids = null)
        {
            lock (m_lock)
            {
                if (!m_retained.TryGetValue(generation, out Dictionary<NodeId, int>? nodes))
                {
                    return;
                }
                if (ids is null)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState, RetainedNodeMessage);
                }
                foreach (NodeId id in ids)
                {
                    if (nodes.ContainsKey(id))
                    {
                        throw new ServiceResultException(StatusCodes.BadInvalidState, RetainedNodeMessage);
                    }
                }
            }
        }

        /// <summary>
        /// Prevents an index write from invalidating the next routing image between validation and
        /// publication or abandonment. A reservation also constrains leases admitted after it is made.
        /// </summary>
        internal IDisposable? ProtectRetainedRoutes(
            NodeManagerRoutingTable.RoutingSnapshot next,
            bool reserved = false)
        {
            // Only a reservation outlives the route writer, which excludes first admission.
            if (!reserved && Volatile.Read(ref m_leaseCount) == 0)
            {
                return null;
            }
            lock (m_lock)
            {
                foreach (KeyValuePair<NodeManagerGeneration, Dictionary<NodeId, int>> entry in m_retained)
                {
                    foreach (NodeId id in entry.Value.Keys)
                    {
                        if (!NodeManagerRoutingTable.RouteResolves(next, entry.Key, id))
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadResourceUnavailable,
                                "A retained node still depends on this route.");
                        }
                    }
                }
                var protection = new RouteProtection(this, next);
                m_pendingRoutes.Add(protection);
                return protection;
            }
        }

        /// <summary>
        /// Drops outstanding holds at final shutdown and returns the number of unreleased leases.
        /// </summary>
        internal int DropRetainedNodes()
        {
            lock (m_lock)
            {
                int total = m_leaseCount;
                m_retained.Clear();
                m_leaseCount = 0;
                return total;
            }
        }

        private bool IsRetainedNode(IAsyncNodeManager owner, NodeId id)
        {
            // Admission holds the route writer and then this gate. Never take the route writer here.
            foreach (KeyValuePair<NodeManagerGeneration, Dictionary<NodeId, int>> entry in m_retained)
            {
                if (entry.Value.ContainsKey(id) &&
                    (entry.Key.Represents(owner) || !RoutesResolve(entry.Key, id, owner)))
                {
                    return true;
                }
            }
            return false;
        }

        private bool RoutesResolve(NodeManagerGeneration generation, NodeId id, IAsyncNodeManager? indexing = null)
        {
            if (m_routes is null || !NodeManagerRoutingTable.RouteResolves(m_routes.Revision, generation, id, indexing))
            {
                return false;
            }
            foreach (RouteProtection pending in m_pendingRoutes)
            {
                if (!NodeManagerRoutingTable.RouteResolves(pending.Snapshot, generation, id, indexing))
                {
                    return false;
                }
            }
            return true;
        }

        private void ReleaseRetainedNode(NodeManagerGeneration generation, NodeId id)
        {
            lock (m_lock)
            {
                if (!m_retained.TryGetValue(generation, out Dictionary<NodeId, int>? nodes))
                {
                    return; // The server already cleared all routes.
                }
                int count = nodes[id];
                m_leaseCount--;
                if (count > 1)
                {
                    nodes[id] = count - 1;
                }
                else
                {
                    nodes.Remove(id);
                    if (nodes.Count == 0)
                    {
                        m_retained.Remove(generation);
                    }
                }
            }
        }

        /// <summary>
        /// Releases an explicitly deleted node only while its exact generation still serves.
        /// </summary>
        internal void ReleaseDeletedNode(
            IAsyncNodeManager manager,
            NamespaceTable namespaces,
            PredefinedNodeDictionary dictionary,
            NodeState node)
        {
            string? uri = namespaces.GetString(node.NodeId.NamespaceIndex);
            if (uri is null)
            {
                return;
            }
            (string uri, NodeId) key = (uri, node.NodeId.WithNamespaceIndex(0));
            IAsyncNodeManager resource = NodeManagerGenerationRegistry.GetIdentity(manager);
            lock (m_lock)
            {
                if (dictionary.TryGetValue(node.NodeId, out NodeState? indexed) &&
                    ReferenceEquals(indexed, node))
                {
                    return;
                }
                if (m_claims.TryGetValue(key, out List<Claim>? owners))
                {
                    owners.RemoveAll(claim =>
                        ReferenceEquals(claim.Node, node) &&
                        ReferenceEquals(claim.Resource, resource) &&
                        claim.Generation.Gate.State == NodeManagerGenerationState.Live &&
                        ReferenceEquals(claim.Generation.Slot.Current, claim.Generation));
                    if (owners.Count == 0)
                    {
                        m_claims.Remove(key);
                    }
                }
            }
        }

        private void ReleaseReservation(
            NodeManagerGeneration generation,
            HashSet<(string NamespaceUri, NodeId Identifier)> keys)
        {
            lock (m_lock)
            {
                foreach ((string NamespaceUri, NodeId Identifier) key in keys)
                {
                    if (m_claims.TryGetValue(key, out List<Claim>? owners))
                    {
                        owners.RemoveAll(owner => ReferenceEquals(owner.Generation, generation));
                        if (owners.Count == 0)
                        {
                            m_claims.Remove(key);
                        }
                    }
                }
            }
        }

        private static (string NamespaceUri, NodeId Identifier) GetKey(NamespaceTable namespaces, NodeId nodeId)
        {
            string? uri = namespaces.GetString(nodeId.NamespaceIndex);
            if (nodeId.IsNull || string.IsNullOrEmpty(uri))
            {
                throw new ServiceResultException(StatusCodes.BadNodeIdInvalid);
            }
            return (uri, nodeId.WithNamespaceIndex(0));
        }

        /// <summary>
        /// Reason for rejecting a mutation that would invalidate a retained route.
        /// </summary>
        internal const string RetainedNodeMessage = "A dependent still retains the node.";

        private readonly NodeManagerRoutingTable? m_routes;

        private readonly Dictionary<NodeManagerGeneration, Dictionary<NodeId, int>> m_retained =
            new(RefEqualityComparer.Default);

        private readonly List<RouteProtection> m_pendingRoutes = [];
        private INodeManagerHandleLookup? m_handleLookup;
        private int m_leaseCount;
        private readonly Lock m_lock = new();

        private sealed class RouteProtection(NodeIdReservations table, NodeManagerRoutingTable.RoutingSnapshot snapshot)
            : IDisposable
        {
            public NodeManagerRoutingTable.RoutingSnapshot Snapshot { get; } = snapshot;

            public void Dispose()
            {
                lock (table.m_lock)
                {
                    table.m_pendingRoutes.Remove(this);
                }
            }
        }

        private sealed class RetainedNodeLease(NodeIdReservations table, NodeManagerGeneration generation, NodeId id)
            : IDisposable
        {
            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_released, 1) == 0)
                {
                    table.ReleaseRetainedNode(generation, id);
                }
            }

            private int m_released;
        }

        private sealed record Claim(NodeManagerGeneration Generation, IAsyncNodeManager Resource, NodeState? Node);

        private readonly Dictionary<(string NamespaceUri, NodeId Identifier), List<Claim>>
            m_claims = [];

        /// <summary>
        /// Identifies one reservation, so failed composition does not release a generation's other nodes.
        /// </summary>
        internal sealed class Reservation(
            NodeIdReservations table,
            NodeManagerGeneration generation,
            HashSet<(string NamespaceUri, NodeId Identifier)> keys)
        {
            /// <summary>
            /// Releases this set after rollback succeeds. Retained nodes keep their claims until cleanup.
            /// </summary>
            internal void ReleaseAfterRollback()
            {
                if (Interlocked.Exchange(ref m_released, 1) == 0)
                {
                    table.ReleaseReservation(generation, keys);
                }
            }

            private int m_released;
        }
    }
}
