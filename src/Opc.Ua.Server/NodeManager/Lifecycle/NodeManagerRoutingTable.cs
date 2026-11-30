// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Opc.Ua.Server.NodeManagerGenerationRegistry;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Routes Nodes to the NodeManagers that own them and lets NodeManagers be added, replaced,
    /// and removed while the server is running.
    /// <para>
    /// Routing reads do not take the writer lock. Every mutation builds a complete new
    /// <c>RoutingSnapshot</c> under the lock and publishes it with a single volatile write, so a
    /// service call in flight observes either the state before or the state after a lifecycle operation.
    /// Resolving an unregistered source takes the writer lock to coordinate its legacy generation with publication.
    /// </para>
    /// <para>
    /// A NodeManager can be registered but hidden. Hidden NodeManagers are resolvable by the
    /// lifecycle operation that is preparing them, yet excluded from enumeration and from the
    /// namespace routes Clients see, which is how a NodeManager is staged before it is committed.
    /// </para>
    /// <para>
    /// Every routed owner is a <see cref="RoutingOwner"/>: the manager object a caller registered and the
    /// <see cref="NodeManagerGeneration"/> resolved for it once, when it entered the routing image. The
    /// dispatch order, the namespace routes and the hidden set are compared by generation only. A manager
    /// supplied by a caller is resolved to its routed owner once, at the start of each mutation.
    /// </para>
    /// </summary>
    internal sealed class NodeManagerRoutingTable : IReadOnlyList<IAsyncNodeManager>
    {
        /// <summary>
        /// Gets the number of visible NodeManagers.
        /// </summary>
        public int Count => ReadSnapshot.VisibleNodeManagers.Length;

        /// <summary>
        /// Gets the visible NodeManager at the given position.
        /// </summary>
        /// <param name="index">The position of the NodeManager.</param>
        public IAsyncNodeManager this[int index]
            => ReadSnapshot.VisibleNodeManagers[index];

        /// <summary>
        /// Gets the NodeManagers that serve each namespace index, excluding hidden ones.
        /// </summary>
        public IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>> NamespaceManagers
            => ReadSnapshot.VisibleNamespaceManagers;

        /// <summary>
        /// Resolves a manager to the generation carried by the current routing view.
        /// </summary>
        /// <param name="nodeManager">The manager present in the current view.</param>
        /// <returns>The exact generation identity.</returns>
        internal NodeManagerGeneration GetGeneration(IAsyncNodeManager nodeManager)
            => ReadSnapshot.GetGeneration(nodeManager);

        /// <summary>
        /// Resolves an unregistered source against publication before creating its legacy generation.
        /// </summary>
        /// <exception cref="InvalidOperationException">The source has no unique registered owner.</exception>
        internal NodeManagerGeneration ResolveUnregisteredSource(
            IAsyncNodeManager nodeManager,
            RoutingSnapshot? requestSnapshot)
        {
            lock (m_lock)
            {
                RoutingSnapshot routing = requestSnapshot ?? m_snapshot;
                if (routing.TryGetSourceGeneration(nodeManager, out NodeManagerGeneration? generation) ||
                    routing.TryGetSourceGeneration(nodeManager, out generation, includeHidden: true))
                {
                    return generation!;
                }
                if (routing.ContainsSourceResource(nodeManager))
                {
                    throw new InvalidOperationException(
                        "The monitored source does not have a unique registered owner.");
                }
                return GetOrCreateSource(nodeManager);
            }
        }

        /// <summary>
        /// Gets the visible NodeManagers in dispatch order and the namespace routes from one
        /// snapshot, so a service call cannot see the routes of one lifecycle generation and
        /// the dispatch order of another.
        /// </summary>
        /// <param name="snapshot">An explicit operation view, or null for live routes.</param>
        public (IAsyncNodeManager[] NodeManagers,
            IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>> NamespaceManagers) GetDispatchView(
                RoutingSnapshot? snapshot = null)
        {
            snapshot ??= ReadSnapshot;
            return (snapshot.VisibleNodeManagers, snapshot.VisibleNamespaceManagers);
        }

        /// <summary>
        /// Closes the prior view, transitions its removed generations, and publishes the next immutable view.
        /// </summary>
        /// <param name="next">The view to publish.</param>
        private bool PublishSnapshot(RoutingSnapshot next)
        {
            RoutingSnapshot previous = m_snapshot;
            bool historianRegistrationsRetired = RetireHistorianRegistrations(previous, next);
            foreach (NodeManagerGeneration generation in previous.Generations)
            {
                if (!next.ContainsGeneration(generation))
                {
                    generation.Gate.Retire();
                    generation.Slot.Unpublish(generation);
                }
            }
            foreach (NodeManagerGeneration generation in next.Generations)
            {
                generation.MarkRouted();
                if (generation.Gate.State == NodeManagerGenerationState.Prepared &&
                    !next.IsHidden(generation) &&
                    (!previous.ContainsGeneration(generation) || previous.IsHidden(generation)))
                {
                    generation.Gate.Activate();
                }
                if (generation.Gate.State == NodeManagerGenerationState.Live)
                {
                    generation.Slot.Publish(generation);
                }
            }
            next.SetRevision(Interlocked.Increment(ref m_revision));
            Volatile.Write(ref m_snapshot, next);
            previous.Epoch.Close();
            return historianRegistrationsRetired;
        }

        /// <summary>
        /// Withdraws historian registrations before making any irreversible routing transitions.
        /// </summary>
        private static bool RetireHistorianRegistrations(RoutingSnapshot previous, RoutingSnapshot next)
        {
            List<Action>? rollbacks = null;
            bool changed = false;
            try
            {
                foreach (NodeManagerGeneration generation in previous.Generations)
                {
                    if (!next.ContainsGeneration(generation))
                    {
                        changed |= ChangePreparer.RetireHistorianRegistrations(
                            generation.NodeManager, rollbacks ??= []);
                    }
                }
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                List<Exception>? failures = null;
                if (rollbacks is not null)
                {
                    for (int i = rollbacks.Count - 1; i >= 0; i--)
                    {
                        try
                        {
                            rollbacks[i]();
                        }
                        catch (Exception rollbackFailure) when (rollbackFailure is not OutOfMemoryException)
                        {
                            (failures ??= [failure]).Add(rollbackFailure);
                        }
                    }
                }
                if (failures is not null)
                {
                    throw new AggregateException("Historian withdrawal and rollback both failed.", failures);
                }
                throw;
            }
            return changed;
        }

        /// <summary>
        /// Validates generation transitions while the routing image is still private.
        /// </summary>
        /// <param name="previous">The serving image.</param>
        /// <param name="next">The prepared image.</param>
        private static void ValidatePublicationTransitions(
            RoutingSnapshot previous,
            RoutingSnapshot next)
        {
            foreach (NodeManagerGeneration generation in previous.Generations)
            {
                if (!next.ContainsGeneration(generation) &&
                    generation.Gate.State == NodeManagerGenerationState.Preparing)
                {
                    throw new InvalidOperationException(
                        "A generation in the serving image cannot still be preparing.");
                }
            }

            foreach (NodeManagerGeneration generation in next.Generations)
            {
                NodeManagerGenerationState state = generation.Gate.State;
                bool isHidden = next.IsHidden(generation);
                bool willActivate = state == NodeManagerGenerationState.Prepared &&
                    !isHidden &&
                    (!previous.ContainsGeneration(generation) || previous.IsHidden(generation));
                if (state != NodeManagerGenerationState.Live &&
                    !(state == NodeManagerGenerationState.Prepared && (willActivate || isHidden)))
                {
                    throw new InvalidOperationException(
                        "The prepared routing image contains a generation that cannot be published.");
                }
            }
        }

        /// <summary>
        /// Adds a NodeManager during server startup, before the namespace routes are built.
        /// </summary>
        /// <param name="nodeManager">The NodeManager to add.</param>
        /// <exception cref="ArgumentNullException"><paramref name="nodeManager"/> is <c>null</c>.</exception>
        public void AddInitial(IAsyncNodeManager nodeManager)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot snapshot = m_snapshot;
                var owner = new RoutingOwner(nodeManager, GetOrCreate(nodeManager));
                PublishSnapshot(snapshot.With(owners: [.. snapshot.Owners, owner]));
            }
        }

        /// <summary>
        /// Publishes the namespace routes that were built during server startup.
        /// </summary>
        /// <param name="namespaceManagers">The NodeManagers that serve each namespace index.</param>
        /// <param name="typeTree">The initial type image owned by the routing snapshot.</param>
        /// <param name="factory">The initial factory image owned by the routing snapshot.</param>
        /// <exception cref="ArgumentNullException"><paramref name="namespaceManagers"/> is <c>null</c>.</exception>
        public void Initialize(
            IReadOnlyDictionary<int, List<IAsyncNodeManager>> namespaceManagers,
            TypeTable? typeTree = null,
            EncodeableFactory? factory = null)
        {
            if (namespaceManagers is null)
            {
                throw new ArgumentNullException(nameof(namespaceManagers));
            }

            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot snapshot = m_snapshot;
                var routes = new Dictionary<int, RoutingOwner[]>();
                foreach (KeyValuePair<int, List<IAsyncNodeManager>> entry in namespaceManagers)
                {
                    routes[entry.Key] = [.. entry.Value.Select(snapshot.ResolveRouteOwner)];
                }
                PublishSnapshot(new RoutingSnapshot(
                    snapshot.Owners,
                    routes,
                    snapshot.HiddenOwners,
                    typeTree ?? snapshot.TypeTree,
                    factory ?? snapshot.Factory,
                    snapshot.ReadImages));
            }
        }

        /// <summary>
        /// Registers a NodeManager at runtime and routes the given namespace indexes to it.
        /// </summary>
        /// <param name="nodeManager">The NodeManager to register.</param>
        /// <param name="namespaceIndexes">The namespace indexes the NodeManager serves.</param>
        /// <param name="visible">
        /// <c>false</c> to keep the NodeManager hidden from Clients until it is committed.
        /// </param>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The NodeManager is already registered.</exception>
        public void Add(
            IAsyncNodeManager nodeManager,
            IEnumerable<int> namespaceIndexes,
            bool visible = true)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }
            if (namespaceIndexes is null)
            {
                throw new ArgumentNullException(nameof(namespaceIndexes));
            }

            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot snapshot = m_snapshot;
                if (snapshot.TryResolveOwner(nodeManager, out _))
                {
                    throw new InvalidOperationException("The NodeManager is already registered.");
                }
                var owner = new RoutingOwner(nodeManager, CreateAddition(nodeManager));

                Dictionary<int, RoutingOwner[]> routes = CopyRoutes(snapshot.Routes);
                foreach (int namespaceIndex in namespaceIndexes.Distinct())
                {
                    routes.TryGetValue(namespaceIndex, out RoutingOwner[]? existing);
                    if (existing is null)
                    {
                        routes[namespaceIndex] = [owner];
                    }
                    else if (IndexOf(existing, owner.Generation) < 0)
                    {
                        routes[namespaceIndex] = [.. Without(existing, owner), owner];
                    }
                }

                RoutingOwner[] hiddenOwners = Without(snapshot.HiddenOwners, owner);
                if (!visible)
                {
                    hiddenOwners = [.. hiddenOwners, owner];
                }

                PublishSnapshot(snapshot.With(
                    owners: [.. snapshot.Owners, owner],
                    routes: routes,
                    hiddenOwners: hiddenOwners));
            }
        }

        /// <summary>
        /// Swaps a registered NodeManager for its replacement in place, so the replacement keeps
        /// the routing position, and therefore the dispatch order, of the NodeManager it replaces.
        /// </summary>
        /// <param name="current">The NodeManager to replace.</param>
        /// <param name="replacement">The replacement NodeManager.</param>
        /// <param name="replacementNamespaceIndexes">
        /// The namespace indexes the replacement serves.
        /// </param>
        /// <param name="replacementVisible">
        /// <c>false</c> to keep the replacement hidden from Clients until it is committed.
        /// </param>
        /// <returns>The routing position occupied by the current NodeManager.</returns>
        /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="current"/> is not registered.
        /// </exception>
        public NodeManagerRoutingPosition Replace(
            IAsyncNodeManager current,
            IAsyncNodeManager replacement,
            IEnumerable<int> replacementNamespaceIndexes,
            bool replacementVisible = true)
        {
            if (current is null)
            {
                throw new ArgumentNullException(nameof(current));
            }
            if (replacement is null)
            {
                throw new ArgumentNullException(nameof(replacement));
            }
            if (replacementNamespaceIndexes is null)
            {
                throw new ArgumentNullException(nameof(replacementNamespaceIndexes));
            }

            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot snapshot = m_snapshot;
                if (!snapshot.TryResolveOwner(current, out RoutingOwner? currentOwner))
                {
                    throw new InvalidOperationException(
                        "The NodeManager being replaced is not registered.");
                }
                if (snapshot.TryResolveOwner(replacement, out _))
                {
                    throw new InvalidOperationException(
                        "The replacement NodeManager is already registered.");
                }
                NodeManagerGeneration retiring = currentOwner!.Generation;
                var replacementOwner = new RoutingOwner(
                    replacement,
                    CreateReplacement(retiring, replacement));
                NodeManagerGeneration replacing = replacementOwner.Generation;

                int managerIndex = IndexOf(snapshot.Owners, retiring);
                NodeManagerRoutingPosition currentPosition = CreatePosition(snapshot, managerIndex, retiring);
                int[] replacementNamespaces = [.. replacementNamespaceIndexes.Distinct()];
                var replacementNamespaceSet = new HashSet<int>(replacementNamespaces);
                RoutingOwner[] owners = [.. snapshot.Owners];
                owners[managerIndex] = replacementOwner;

                Dictionary<int, RoutingOwner[]> routes = CopyRoutes(snapshot.Routes);
                foreach (KeyValuePair<int, RoutingOwner[]> route in routes)
                {
                    if (Array.Exists(route.Value, entry => Matches(entry, replacementOwner)))
                    {
                        replacementNamespaceSet.Add(route.Key);
                    }
                }
                foreach (int namespaceIndex in routes.Keys.ToArray())
                {
                    RoutingOwner[] existing = routes[namespaceIndex];
                    List<RoutingOwner> updated = [.. Without(existing, replacementOwner)];
                    int routeIndex = IndexOf(updated, retiring);
                    if (routeIndex < 0)
                    {
                        if (updated.Count == 0)
                        {
                            routes.Remove(namespaceIndex);
                        }
                        else if (updated.Count != existing.Length)
                        {
                            routes[namespaceIndex] = [.. updated];
                        }
                        continue;
                    }

                    if (replacementNamespaceSet.Remove(namespaceIndex))
                    {
                        updated[routeIndex] = replacementOwner;
                    }
                    else
                    {
                        updated.RemoveAt(routeIndex);
                    }

                    if (updated.Count == 0)
                    {
                        routes.Remove(namespaceIndex);
                    }
                    else
                    {
                        routes[namespaceIndex] = [.. updated];
                    }
                }

                foreach (int namespaceIndex in replacementNamespaceSet)
                {
                    routes.TryGetValue(namespaceIndex, out RoutingOwner[]? existing);
                    routes[namespaceIndex] = existing is null
                        ? [replacementOwner]
                        : [.. existing, replacementOwner];
                }

                RoutingOwner[] hiddenOwners = Without(Without(snapshot.HiddenOwners, retiring), replacementOwner);
                if (!replacementVisible)
                {
                    hiddenOwners = [.. hiddenOwners, replacementOwner];
                }

                PublishSnapshot(snapshot.With(owners: owners, routes: routes, hiddenOwners: hiddenOwners));
                return currentPosition;
            }
        }

        /// <summary>
        /// Atomically removes a replacement and restores the previous NodeManager
        /// to its captured global and namespace-route positions.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The replacement is absent, the previous manager is already registered,
        /// or the exact retiring predecessor is unavailable, has not drained or can no longer be restored.
        /// </exception>
        public void RestoreReplacement(
            IAsyncNodeManager replacement,
            IAsyncNodeManager previous,
            NodeManagerRoutingPosition previousPosition,
            bool visible)
        {
            if (replacement is null)
            {
                throw new ArgumentNullException(nameof(replacement));
            }
            if (previous is null)
            {
                throw new ArgumentNullException(nameof(previous));
            }
            if (previousPosition is null)
            {
                throw new ArgumentNullException(nameof(previousPosition));
            }

            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot snapshot = m_snapshot;
                if (!snapshot.TryResolveOwner(replacement, out RoutingOwner? replacementOwner))
                {
                    throw new InvalidOperationException(
                        "The NodeManager being restored is not registered.");
                }
                if (snapshot.TryResolveOwner(previous, out _))
                {
                    throw new InvalidOperationException(
                        "The previous NodeManager is already registered.");
                }
                NodeManagerGeneration replacing = replacementOwner!.Generation;
                if (!TryGet(previous, out NodeManagerGeneration? restoring) ||
                    !ReferenceEquals(restoring!.Slot, replacing.Slot) ||
                    restoring.Number + 1 != replacing.Number ||
                    restoring.Gate.State != NodeManagerGenerationState.Retiring ||
                    !restoring.TryRestoreBeforeShutdown())
                {
                    throw new InvalidOperationException(
                        "The exact previous generation cannot be restored after cleanup or before its work drains.");
                }
                var previousOwner = new RoutingOwner(previous, restoring);

                List<RoutingOwner> owners = [.. Without(snapshot.Owners, replacing)];
                owners.Insert(ResolveInsertionIndex(owners, previousPosition.ManagerPosition), previousOwner);

                Dictionary<int, RoutingOwner[]> routes = CopyRoutes(snapshot.Routes);
                foreach (int namespaceIndex in routes.Keys.ToArray())
                {
                    RoutingOwner[] updated = Without(routes[namespaceIndex], replacing);
                    if (updated.Length == 0)
                    {
                        routes.Remove(namespaceIndex);
                    }
                    else
                    {
                        routes[namespaceIndex] = updated;
                    }
                }
                InsertRoutes(routes, previousOwner, previousPosition);

                RoutingOwner[] hiddenOwners = Without(snapshot.HiddenOwners, replacing, restoring);
                if (!visible)
                {
                    hiddenOwners = [.. hiddenOwners, previousOwner];
                }

                PublishSnapshot(snapshot.With(owners: [.. owners], routes: routes, hiddenOwners: hiddenOwners));
            }
        }

        /// <summary>
        /// Removes a NodeManager and every namespace route that points at it.
        /// </summary>
        /// <param name="nodeManager">The NodeManager to remove.</param>
        public void Remove(IAsyncNodeManager nodeManager)
        {
            _ = RemoveAndCapturePosition(nodeManager);
        }

        /// <summary>
        /// Atomically captures and removes a lifecycle-managed NodeManager.
        /// </summary>
        public NodeManagerRoutingPosition RemoveAndCapturePosition(
            IAsyncNodeManager nodeManager)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot snapshot = m_snapshot;
                if (!snapshot.TryResolveOwner(nodeManager, out RoutingOwner? owner))
                {
                    throw new InvalidOperationException(
                        "The NodeManager being removed is not registered.");
                }
                NodeManagerGeneration removed = owner!.Generation;
                NodeManagerRoutingPosition position = CreatePosition(
                    snapshot, IndexOf(snapshot.Owners, removed), removed);

                PublishSnapshot(snapshot.With(
                    owners: Without(snapshot.Owners, removed),
                    routes: RemoveRoutes(snapshot.Routes, removed),
                    hiddenOwners: Without(snapshot.HiddenOwners, removed)));
                return position;
            }
        }

        /// <summary>
        /// Captures the manager's position in the global list and every namespace route.
        /// </summary>
        public NodeManagerRoutingPosition CapturePosition(
            IAsyncNodeManager nodeManager)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            RoutingSnapshot snapshot = Volatile.Read(ref m_snapshot);
            if (!snapshot.TryResolveOwner(nodeManager, out RoutingOwner? owner))
            {
                throw new InvalidOperationException(
                    "The NodeManager whose position was requested is not registered.");
            }

            return CreatePosition(snapshot, IndexOf(snapshot.Owners, owner!.Generation), owner.Generation);
        }

        /// <summary>
        /// Restores a previously removed NodeManager to its captured routing positions.
        /// The exact generation must have drained, its slot must be unused, and physical cleanup must not have started.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The manager is already registered, or its exact retiring generation cannot be restored
        /// into an unused slot after draining and before physical cleanup.
        /// </exception>
        public void Restore(
            IAsyncNodeManager nodeManager,
            NodeManagerRoutingPosition position,
            bool? visible = null)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }
            if (position is null)
            {
                throw new ArgumentNullException(nameof(position));
            }

            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot snapshot = m_snapshot;
                if (snapshot.TryResolveOwner(nodeManager, out _))
                {
                    throw new InvalidOperationException(
                        "The NodeManager is already registered.");
                }
                if (!TryGet(nodeManager, out NodeManagerGeneration? restoring) ||
                    restoring!.Gate.State != NodeManagerGenerationState.Retiring ||
                    restoring.Slot.Current is not null ||
                    !restoring.TryRestoreBeforeShutdown())
                {
                    throw new InvalidOperationException(
                        "The exact removed generation cannot be restored after cleanup or before its work drains.");
                }
                var owner = new RoutingOwner(nodeManager, restoring);

                List<RoutingOwner> owners = [.. snapshot.Owners];
                owners.Insert(ResolveInsertionIndex(owners, position.ManagerPosition), owner);

                Dictionary<int, RoutingOwner[]> routes = CopyRoutes(snapshot.Routes);
                InsertRoutes(routes, owner, position);

                RoutingOwner[] hiddenOwners = Without(snapshot.HiddenOwners, restoring);
                if (!(visible ?? position.WasVisible))
                {
                    hiddenOwners = [.. hiddenOwners, owner];
                }

                PublishSnapshot(snapshot.With(owners: [.. owners], routes: routes, hiddenOwners: hiddenOwners));
            }
        }

        /// <summary>
        /// Routes an additional namespace index to an already registered NodeManager.
        /// </summary>
        /// <param name="namespaceIndex">The namespace index to route.</param>
        /// <param name="nodeManager">The NodeManager that serves the namespace.</param>
        /// <param name="visible">
        /// <c>false</c> to keep the NodeManager hidden from Clients until it is committed.
        /// </param>
        public void RegisterNamespace(
            int namespaceIndex,
            IAsyncNodeManager nodeManager,
            bool visible = true)
        {
            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot? next = PrepareNamespaceRegistration(m_snapshot, namespaceIndex, nodeManager, visible);
                if (next is not null)
                {
                    PublishSnapshot(next);
                }
            }
        }

        /// <summary>
        /// Stops routing a namespace index to a NodeManager. The NodeManager may be identified by
        /// its async form or by the synchronous NodeManager an adapter wraps.
        /// </summary>
        /// <param name="namespaceIndex">The namespace index to stop routing.</param>
        /// <param name="asyncNodeManager">The async NodeManager, if known.</param>
        /// <param name="nodeManager">The synchronous NodeManager, if known.</param>
        /// <returns><c>true</c> if a route was removed.</returns>
        public bool UnregisterNamespace(
            int namespaceIndex,
            IAsyncNodeManager? asyncNodeManager,
#pragma warning disable CS0618, UA0031 // Unregistration still accepts the legacy node manager identity.
            INodeManager? nodeManager)
#pragma warning restore CS0618, UA0031
        {
            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot? next = PrepareNamespaceUnregistration(
                    m_snapshot, namespaceIndex, asyncNodeManager, nodeManager);
                if (next is null)
                {
                    return false;
                }
                PublishSnapshot(next);
                return true;
            }
        }

        /// <summary>
        /// Prepares an alias addition without modifying its source routing image.
        /// </summary>
        private static RoutingSnapshot? PrepareNamespaceRegistration(
            RoutingSnapshot snapshot,
            int namespaceIndex,
            IAsyncNodeManager nodeManager,
            bool visible)
        {
            RoutingOwner owner = snapshot.TryResolveOwner(nodeManager, out RoutingOwner? registered)
                ? registered!
                : snapshot.ResolveRouteOwner(nodeManager);
            snapshot.Routes.TryGetValue(namespaceIndex, out RoutingOwner[]? existing);
            if (existing is not null && IndexOf(existing, owner.Generation) >= 0)
            {
                return null;
            }
            Dictionary<int, RoutingOwner[]> routes = CopyRoutes(snapshot.Routes);
            routes[namespaceIndex] = existing is null ? [owner] : [.. existing, owner];
            RoutingOwner[] hiddenOwners = Without(snapshot.HiddenOwners, owner.Generation);
            if (!visible)
            {
                hiddenOwners = [.. hiddenOwners, owner];
            }
            return snapshot.With(routes: routes, hiddenOwners: hiddenOwners);
        }

        /// <summary>
        /// Prepares an alias removal without modifying its source routing image.
        /// </summary>
#pragma warning disable CS0618, UA0031 // Preserve identity-based unregistration for legacy synchronous callers.
        // TODO: Remove the synchronous identity parameter when that overload is removed.
        private static RoutingSnapshot? PrepareNamespaceUnregistration(
            RoutingSnapshot snapshot,
            int namespaceIndex,
            IAsyncNodeManager? asyncNodeManager,
            INodeManager? nodeManager)
#pragma warning restore CS0618, UA0031
        {
            if (!snapshot.Routes.TryGetValue(namespaceIndex, out RoutingOwner[]? existing))
            {
                return null;
            }
            RoutingOwner[] updated;
            if (asyncNodeManager is not null)
            {
                if (!RoutingSnapshot.TryResolve(existing, asyncNodeManager, out RoutingOwner? owner))
                {
                    return null;
                }
                updated = Without(existing, owner!.Generation);
            }
            else
            {
                updated = [.. existing.Where(owner =>
                    owner.Manager.SyncNodeManager is not { } syncNodeManager ||
                    !ReferenceEquals(syncNodeManager, nodeManager))];
            }
            if (updated.Length == existing.Length)
            {
                return null;
            }
            Dictionary<int, RoutingOwner[]> routes = CopyRoutes(snapshot.Routes);
            if (updated.Length == 0)
            {
                routes.Remove(namespaceIndex);
            }
            else
            {
                routes[namespaceIndex] = updated;
            }
            return snapshot.With(routes: routes);
        }

        /// <summary>
        /// Removes every namespace route that points at a NodeManager, while keeping the
        /// NodeManager itself registered.
        /// </summary>
        /// <param name="nodeManager">The NodeManager to unroute.</param>
        public void RemoveNamespaceManager(IAsyncNodeManager nodeManager)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot snapshot = m_snapshot;
                if (!snapshot.TryResolveOwner(nodeManager, out RoutingOwner? owner) &&
                    !snapshot.TryResolveRouteOnlyOwner(nodeManager, out owner))
                {
                    PublishSnapshot(snapshot.With());
                    return;
                }
                NodeManagerGeneration generation = owner!.Generation;
                PublishSnapshot(snapshot.With(
                    routes: RemoveRoutes(snapshot.Routes, generation),
                    hiddenOwners: Without(snapshot.HiddenOwners, generation)));
            }
        }

        /// <summary>
        /// Gets whether a NodeManager is registered and reachable by Clients.
        /// </summary>
        /// <param name="nodeManager">The NodeManager to test.</param>
        /// <returns><c>true</c> if the NodeManager is registered and not hidden.</returns>
        public bool IsVisible(IAsyncNodeManager nodeManager)
        {
            RoutingSnapshot snapshot = Volatile.Read(ref m_snapshot);
            return snapshot.TryResolveOwner(nodeManager, out RoutingOwner? owner) &&
                !snapshot.IsHidden(owner!.Generation);
        }

        /// <summary>
        /// Returns whether the given NodeManager is still registered (visible or hidden).
        /// A shadow-retired generation removed from the routing table returns <c>false</c>,
        /// which callers use to detect that a monitored item is owned by a retired
        /// generation rather than a live routing-table manager.
        /// </summary>
        public bool Contains(IAsyncNodeManager nodeManager)
        {
            if (nodeManager is null)
            {
                return false;
            }

            return Volatile.Read(ref m_snapshot).TryResolveOwner(nodeManager, out _);
        }

        /// <summary>
        /// Shows or hides a registered NodeManager. Committing a lifecycle operation shows the
        /// NodeManager, and starting to remove one hides it without unregistering it.
        /// </summary>
        /// <param name="nodeManager">The NodeManager to show or hide.</param>
        /// <param name="visible"><c>true</c> to make the NodeManager reachable by Clients.</param>
        /// <exception cref="ArgumentNullException"><paramref name="nodeManager"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">The NodeManager is not registered.</exception>
        public void SetVisible(
            IAsyncNodeManager nodeManager,
            bool visible)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            lock (m_lock)
            {
                EnsureMutable();
                RoutingSnapshot snapshot = m_snapshot;
                if (!snapshot.TryResolveOwner(nodeManager, out RoutingOwner? owner))
                {
                    throw new InvalidOperationException(
                        "The NodeManager is not registered.");
                }

                RoutingOwner[] hiddenOwners = Without(snapshot.HiddenOwners, owner!.Generation);
                if (!visible)
                {
                    hiddenOwners = [.. hiddenOwners, owner];
                }

                PublishSnapshot(snapshot.With(hiddenOwners: hiddenOwners));
            }
        }

        /// <summary>
        /// Removes every NodeManager and route, which happens when the server shuts down.
        /// </summary>
        public void Clear()
        {
            lock (m_lock)
            {
                EnsureMutable();
                PublishSnapshot(RoutingSnapshot.Empty);
            }
        }

        /// <summary>
        /// Returns an enumerator over the NodeManagers that are reachable by Clients. The
        /// enumerator walks a snapshot, so it is unaffected by concurrent lifecycle operations.
        /// </summary>
        public IEnumerator<IAsyncNodeManager> GetEnumerator()
        {
            IAsyncNodeManager[] nodeManagers =
                ReadSnapshot.VisibleNodeManagers;
            return ((IEnumerable<IAsyncNodeManager>)nodeManagers).GetEnumerator();
        }

        /// <inheritdoc/>
        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        /// <summary>
        /// Returns the position of the owner carrying a generation, or -1 when it is absent.
        /// </summary>
        private static int IndexOf(IReadOnlyList<RoutingOwner> owners, NodeManagerGeneration generation)
        {
            for (int ii = 0; ii < owners.Count; ii++)
            {
                if (ReferenceEquals(owners[ii].Generation, generation))
                {
                    return ii;
                }
            }
            return -1;
        }

        /// <summary>
        /// Returns the owners without the given generation, or the same array when it is absent.
        /// </summary>
        private static RoutingOwner[] Without(RoutingOwner[] owners, NodeManagerGeneration generation)
        {
            return IndexOf(owners, generation) < 0
                ? owners
                : [.. owners.Where(owner => !ReferenceEquals(owner.Generation, generation))];
        }

        /// <summary>
        /// Gets whether a route entry stands for the owner: the same generation, or a route-only placeholder
        /// that the owner's registration replaces.
        /// </summary>
        private static bool Matches(RoutingOwner entry, RoutingOwner owner)
        {
            return ReferenceEquals(entry.Generation, owner.Generation) ||
                (entry.IsRouteOnly && ReferenceEquals(entry.LookupKey, owner.LookupKey));
        }

        /// <summary>
        /// Returns the entries without those that stand for the owner.
        /// </summary>
        private static RoutingOwner[] Without(RoutingOwner[] owners, RoutingOwner owner)
        {
            return Array.Exists(owners, entry => Matches(entry, owner))
                ? [.. owners.Where(entry => !Matches(entry, owner))]
                : owners;
        }

        /// <summary>
        /// Returns the owners without either generation.
        /// </summary>
        private static RoutingOwner[] Without(
            RoutingOwner[] owners,
            NodeManagerGeneration first,
            NodeManagerGeneration second)
        {
            return Without(Without(owners, first), second);
        }

        /// <summary>
        /// Copies the namespace routes so a mutation can be applied without touching the snapshot
        /// that readers are currently using.
        /// </summary>
        private static Dictionary<int, RoutingOwner[]> CopyRoutes(
            IReadOnlyDictionary<int, RoutingOwner[]> routes)
        {
            return routes.ToDictionary(entry => entry.Key, entry => entry.Value);
        }

        /// <summary>
        /// Copies the namespace routes without any route to the given generation.
        /// </summary>
        private static Dictionary<int, RoutingOwner[]> RemoveRoutes(
            IReadOnlyDictionary<int, RoutingOwner[]> routes,
            NodeManagerGeneration generation)
        {
            var updated = new Dictionary<int, RoutingOwner[]>(routes.Count);
            foreach (KeyValuePair<int, RoutingOwner[]> route in routes)
            {
                RoutingOwner[] retained = Without(route.Value, generation);
                if (retained.Length != 0)
                {
                    updated.Add(route.Key, retained);
                }
            }
            return updated;
        }

        /// <summary>
        /// Inserts an owner at its captured namespace-route positions.
        /// </summary>
        private static void InsertRoutes(
            Dictionary<int, RoutingOwner[]> routes,
            RoutingOwner owner,
            NodeManagerRoutingPosition position)
        {
            foreach (KeyValuePair<int, NodeManagerInsertionPoint> routePosition in position.NamespaceRoutePositions)
            {
                routes.TryGetValue(routePosition.Key, out RoutingOwner[]? existing);
                List<RoutingOwner> updated = existing is null ? [] : [.. Without(existing, owner.Generation)];
                updated.Insert(ResolveInsertionIndex(updated, routePosition.Value), owner);
                routes[routePosition.Key] = [.. updated];
            }
        }

        private static NodeManagerRoutingPosition CreatePosition(
            RoutingSnapshot snapshot,
            int managerIndex,
            NodeManagerGeneration generation)
        {
            var routePositions =
                new Dictionary<int, NodeManagerInsertionPoint>();
            foreach (KeyValuePair<int, RoutingOwner[]> route in snapshot.Routes)
            {
                int routeIndex = IndexOf(route.Value, generation);
                if (routeIndex >= 0)
                {
                    routePositions.Add(
                        route.Key,
                        CreateInsertionPoint(route.Value, routeIndex));
                }
            }

            return new NodeManagerRoutingPosition(
                CreateInsertionPoint(snapshot.Owners, managerIndex),
                routePositions,
                !snapshot.IsHidden(generation));
        }

        private static NodeManagerInsertionPoint CreateInsertionPoint(
            RoutingOwner[] owners,
            int index)
        {
            return new NodeManagerInsertionPoint(
                index,
                index > 0 ? owners[index - 1].Generation : null,
                index + 1 < owners.Length ? owners[index + 1].Generation : null);
        }

        private static int ResolveInsertionIndex(
            List<RoutingOwner> owners,
            NodeManagerInsertionPoint position)
        {
            if (position.Next is not null)
            {
                int nextIndex = IndexOf(owners, position.Next);
                if (nextIndex >= 0)
                {
                    return nextIndex;
                }
            }
            if (position.Previous is not null)
            {
                int previousIndex = IndexOf(owners, position.Previous);
                if (previousIndex >= 0)
                {
                    return previousIndex + 1;
                }
            }
            return Math.Min(position.Index, owners.Count);
        }

        private readonly Lock m_lock = new();
        private RoutingSnapshot m_snapshot = RoutingSnapshot.Empty;
        private long m_revision;

        /// <summary>
        /// A routed manager and the generation resolved for it when it entered the routing image.
        /// </summary>
        /// <remarks>
        /// The lookup keys are computed once, so resolving a caller-supplied manager never consults the
        /// generation registry and routing never compares two routed managers.
        /// </remarks>
        internal sealed class RoutingOwner
        {
            /// <summary>
            /// Pairs a routed manager with its generation.
            /// </summary>
            /// <param name="manager">The manager object the routes dispatch to.</param>
            /// <param name="generation">The generation resolved for that manager.</param>
            /// <param name="routeOnly">
            /// Whether the generation is a placeholder for a manager that appears only in namespace routes.
            /// </param>
            internal RoutingOwner(IAsyncNodeManager manager, NodeManagerGeneration generation, bool routeOnly = false)
            {
                Manager = manager ?? throw new ArgumentNullException(nameof(manager));
                Generation = generation ?? throw new ArgumentNullException(nameof(generation));
                IsRouteOnly = routeOnly;
                LookupKey = GetGenerationIdentity(manager);
                ResourceKey = GetIdentity(manager);
            }

            /// <summary>
            /// Gets whether the generation is a private placeholder for an unregistered, route-only manager.
            /// A registered owner with the same lookup key replaces it in every route.
            /// </summary>
            internal bool IsRouteOnly { get; }

            /// <summary>
            /// Gets the manager object the routes dispatch to.
            /// </summary>
            internal IAsyncNodeManager Manager { get; }

            /// <summary>
            /// Gets the generation that identifies this owner in routing.
            /// </summary>
            internal NodeManagerGeneration Generation { get; }

            /// <summary>
            /// Gets the normalized key that resolves transparent stack adapters to this owner.
            /// </summary>
            internal IAsyncNodeManager LookupKey { get; }

            /// <summary>
            /// Gets the physical resource key used to resolve unbound event sources.
            /// </summary>
            internal IAsyncNodeManager ResourceKey { get; }
        }

        /// <summary>
        /// An immutable view of the routing table. Every mutation publishes a new instance, which
        /// is what allows readers to work without locking.
        /// </summary>
        internal sealed class RoutingSnapshot
        {
            /// <summary>
            /// Initializes a view from routed managers, resolving each one's generation through the registry.
            /// </summary>
            /// <remarks>
            /// Only isolated tests build views from bare managers. The routing table passes resolved owners.
            /// </remarks>
            /// <param name="nodeManagers">All registered NodeManagers, in dispatch order.</param>
            /// <param name="namespaceManagers">The NodeManagers serving each namespace index.</param>
            /// <param name="hiddenNodeManagers">The NodeManagers not yet reachable by Clients.</param>
            /// <param name="typeTree">The type image published with these routes, if supplied.</param>
            /// <param name="factory">The factory image published with these routes, if supplied.</param>
            /// <param name="readImages">Immutable application state belonging to the registered owners.</param>
            public RoutingSnapshot(
                IAsyncNodeManager[] nodeManagers,
                IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>> namespaceManagers,
                IAsyncNodeManager[] hiddenNodeManagers,
                TypeTable? typeTree = null,
                EncodeableFactory? factory = null,
                IReadOnlyDictionary<IAsyncNodeManager, INodeManagerReadImage>? readImages = null)
                : this(
                    ResolveOwners(nodeManagers, namespaceManagers, hiddenNodeManagers,
                        out Dictionary<int, RoutingOwner[]> routes, out RoutingOwner[] hidden),
                    routes,
                    hidden,
                    typeTree,
                    factory,
                    readImages)
            {
            }

            /// <summary>
            /// Initializes a new instance of the <see cref="RoutingSnapshot"/> class and
            /// precomputes the views that exclude hidden NodeManagers.
            /// </summary>
            /// <param name="owners">All registered owners, in dispatch order.</param>
            /// <param name="routes">The owners serving each namespace index.</param>
            /// <param name="hiddenOwners">The owners not yet reachable by Clients.</param>
            /// <param name="typeTree">The type image published with these routes, if supplied.</param>
            /// <param name="factory">The factory image published with these routes, if supplied.</param>
            /// <param name="readImages">Immutable application state belonging to the registered owners.</param>
            internal RoutingSnapshot(
                RoutingOwner[] owners,
                IReadOnlyDictionary<int, RoutingOwner[]> routes,
                RoutingOwner[] hiddenOwners,
                TypeTable? typeTree,
                EncodeableFactory? factory,
                IReadOnlyDictionary<IAsyncNodeManager, INodeManagerReadImage>? readImages)
                : this(owners, routes, hiddenOwners, readImages)
            {
                TypeTree = typeTree?.CaptureImmutableSnapshot();
                Factory = factory?.CaptureSnapshot(out _, out _);
            }

            /// <summary>
            /// Builds every derived view from resolved owners and keeps the given captured images.
            /// </summary>
            private RoutingSnapshot(
                RoutingOwner[] owners,
                IReadOnlyDictionary<int, RoutingOwner[]> routes,
                RoutingOwner[] hiddenOwners,
                IReadOnlyDictionary<IAsyncNodeManager, INodeManagerReadImage>? readImages)
            {
                Owners = owners;
                (Routes, HiddenOwners) = Canonicalize(owners, routes, hiddenOwners);
                routes = Routes;
                hiddenOwners = HiddenOwners;
                m_hidden = new HashSet<NodeManagerGeneration>(
                    hiddenOwners.Select(static owner => owner.Generation),
                    RefEqualityComparer.Default);
                Generations = [.. owners.Select(static owner => owner.Generation)];
                m_generations = new HashSet<NodeManagerGeneration>(
                    Generations, RefEqualityComparer.Default);
                NodeManagers = [.. owners.Select(static owner => owner.Manager)];
                HiddenNodeManagers = [.. hiddenOwners.Select(static owner => owner.Manager)];
                NamespaceManagers = routes.ToDictionary(
                    static entry => entry.Key,
                    static entry => (IReadOnlyList<IAsyncNodeManager>)[.. entry.Value.Select(static owner => owner.Manager)]);
                IEqualityComparer<IAsyncNodeManager> ownerComparer = RefEqualityComparer.Default;
                ReadImages = readImages is null
                    ? new Dictionary<IAsyncNodeManager, INodeManagerReadImage>(ownerComparer)
                    : readImages.Where(entry => Array.Exists(owners, owner => ReferenceEquals(owner.Manager, entry.Key)))
                        .ToDictionary(entry => entry.Key, entry => entry.Value, ownerComparer);
                m_visibleResources = MapSourceResources(owners, m_hidden, includeHidden: false);
                m_resources = hiddenOwners.Length == 0
                    ? m_visibleResources
                    : MapSourceResources(owners, m_hidden, includeHidden: true);
                m_pendingReadiness = [.. Generations.Where(generation => generation.ReadinessPending)];
                VisibleNodeManagers =
                [
                    .. owners.Where(owner => !m_hidden.Contains(owner.Generation)).Select(static owner => owner.Manager)
                ];
                var overrides = new Dictionary<NodeId, IAsyncNodeManager>();
                foreach (RoutingOwner owner in owners)
                {
                    if (m_hidden.Contains(owner.Generation) ||
                        owner.ResourceKey is not INodeManagerNodeOverrides overriding)
                    {
                        continue;
                    }
                    foreach (NodeId nodeId in overriding.OverriddenNodeIds)
                    {
                        if (nodeId.IsNull || !overrides.TryAdd(nodeId, owner.Manager))
                        {
                            throw new InvalidOperationException(
                                "Node overrides must have non-null, unique identifiers in a routing view.");
                        }
                    }
                }
                NodeOverrides = overrides;
                VisibleNamespaceManagers = CreateVisibleNamespaceManagers(routes, m_hidden);
                Epoch = new AddressSpaceEpoch();
                bool registered = false;
                try
                {
                    Epoch.Attach(this);
                    foreach (NodeManagerGeneration generation in Generations)
                    {
                        generation.RegisterViewEpoch(Epoch);
                    }
                    registered = true;
                }
                finally
                {
                    if (!registered)
                    {
                        Epoch.Close();
                    }
                }
            }

            /// <summary>
            /// Gets the snapshot of a routing table without any NodeManager.
            /// </summary>
            public static RoutingSnapshot Empty
                => new([], new Dictionary<int, RoutingOwner[]>(), [], null);

            /// <summary>
            /// Creates the next view with the supplied parts replaced and the captured images kept.
            /// </summary>
            internal RoutingSnapshot With(
                RoutingOwner[]? owners = null,
                IReadOnlyDictionary<int, RoutingOwner[]>? routes = null,
                RoutingOwner[]? hiddenOwners = null)
            {
                return new RoutingSnapshot(
                    owners ?? Owners,
                    routes ?? Routes,
                    hiddenOwners ?? HiddenOwners,
                    ReadImages)
                {
                    TypeTree = TypeTree,
                    Factory = Factory
                };
            }

            /// <summary>
            /// Gets the routed owners in dispatch order, including hidden ones.
            /// </summary>
            internal RoutingOwner[] Owners { get; }

            /// <summary>
            /// Gets the owners serving each namespace index, including hidden ones.
            /// </summary>
            internal IReadOnlyDictionary<int, RoutingOwner[]> Routes { get; }

            /// <summary>
            /// Gets the owners that are not reachable by Clients.
            /// </summary>
            internal RoutingOwner[] HiddenOwners { get; }

            /// <summary>
            /// Gets the generations routed by this immutable view in dispatch order.
            /// </summary>
            public NodeManagerGeneration[] Generations { get; }

            /// <summary>
            /// Gets the monotonic revision assigned when this view is published.
            /// </summary>
            public long Revision { get; private set; }

            /// <summary>
            /// Assigns the revision before this view becomes visible to readers.
            /// </summary>
            /// <param name="revision">The next routing revision.</param>
            internal void SetRevision(long revision)
            {
                Revision = revision;
            }

            /// <summary>
            /// Gets the striped request epoch owned by this immutable view.
            /// </summary>
            public AddressSpaceEpoch Epoch { get; }

            /// <summary>
            /// Gets whether this view routes the exact generation, visible or hidden.
            /// </summary>
            internal bool ContainsGeneration(NodeManagerGeneration generation)
            {
                return m_generations.Contains(generation);
            }

            /// <summary>
            /// Gets whether the generation is hidden from Clients in this view.
            /// </summary>
            internal bool IsHidden(NodeManagerGeneration generation)
            {
                return m_hidden.Contains(generation);
            }

            /// <summary>
            /// Finds the exact selected generation that still requires readiness admission.
            /// </summary>
            /// <param name="nodeManager">The owner selected by these namespace routes.</param>
            /// <returns>The pending generation, or null when no readiness check is needed.</returns>
            internal NodeManagerGeneration? FindPendingReadiness(IAsyncNodeManager nodeManager)
            {
                foreach (NodeManagerGeneration generation in m_pendingReadiness)
                {
                    if (ReferenceEquals(generation.NodeManager, nodeManager) && generation.ReadinessPending)
                    {
                        return generation;
                    }
                }
                return null;
            }

            /// <summary>
            /// Resolves a manager to the exact generation carried by this view.
            /// </summary>
            /// <param name="nodeManager">The manager in this view.</param>
            /// <returns>The generation identity.</returns>
            internal NodeManagerGeneration GetGeneration(IAsyncNodeManager nodeManager)
            {
                if (TryGetGeneration(nodeManager, out NodeManagerGeneration? generation))
                {
                    return generation!;
                }
                throw new InvalidOperationException("The manager is not present in this routing view.");
            }

            /// <summary>
            /// Resolves a caller-supplied manager to its routed owner: the exact registered object first,
            /// then the owner whose transparent stack adapter normalizes to the same key.
            /// </summary>
            /// <param name="nodeManager">The manager or standard adapter to resolve.</param>
            /// <param name="owner">The routed owner, when present.</param>
            /// <returns><c>true</c> when the manager is registered in this view.</returns>
            internal bool TryResolveOwner(IAsyncNodeManager nodeManager, out RoutingOwner? owner)
            {
                return TryResolve(Owners, nodeManager, out owner);
            }

            /// <summary>
            /// Resolves a manager against a list of owners by exact object, then by normalized key.
            /// </summary>
            internal static bool TryResolve(
                IReadOnlyList<RoutingOwner> owners,
                IAsyncNodeManager nodeManager,
                out RoutingOwner? owner)
            {
                for (int ii = 0; ii < owners.Count; ii++)
                {
                    if (ReferenceEquals(owners[ii].Manager, nodeManager))
                    {
                        owner = owners[ii];
                        return true;
                    }
                }
                IAsyncNodeManager key = GetGenerationIdentity(nodeManager);
                for (int ii = 0; ii < owners.Count; ii++)
                {
                    if (ReferenceEquals(owners[ii].LookupKey, key))
                    {
                        owner = owners[ii];
                        return true;
                    }
                }
                owner = null;
                return false;
            }

            /// <summary>
            /// Resolves a manager that only appears in namespace routes.
            /// </summary>
            internal bool TryResolveRouteOnlyOwner(IAsyncNodeManager nodeManager, out RoutingOwner? owner)
            {
                foreach (RoutingOwner[] route in Routes.Values)
                {
                    if (TryResolve(route, nodeManager, out owner))
                    {
                        return true;
                    }
                }
                owner = null;
                return false;
            }

            /// <summary>
            /// Resolves the owner a namespace route should hold for a manager: the registered owner when
            /// the manager is that exact object, an alias of the registered generation for a transparent
            /// adapter, or a route-only owner with the manager's legacy generation.
            /// </summary>
            internal RoutingOwner ResolveRouteOwner(IAsyncNodeManager nodeManager)
            {
                if (TryResolveOwner(nodeManager, out RoutingOwner? owner))
                {
                    return ReferenceEquals(owner!.Manager, nodeManager)
                        ? owner
                        : new RoutingOwner(nodeManager, owner.Generation);
                }
                if (TryResolveRouteOnlyOwner(nodeManager, out owner) && ReferenceEquals(owner!.Manager, nodeManager))
                {
                    return owner;
                }
                // TODO: Route-only managers are a legacy registration path; require registration instead.
                // An unregistered manager gets a private placeholder generation, never a registry generation,
                // and the owner that registers it later replaces the placeholder in every route.
                return TryGet(nodeManager, out NodeManagerGeneration? generation)
                    ? new RoutingOwner(nodeManager, generation!)
                    : new RoutingOwner(nodeManager, new NodeManagerGeneration(
                        new NodeManagerSlot(), 0, nodeManager, NodeManagerGenerationState.Prepared), routeOnly: true);
            }

            /// <summary>
            /// Finds the registered owner for an exact manager or a transparent stack adapter.
            /// </summary>
            /// <param name="nodeManager">The manager or standard adapter to resolve.</param>
            /// <returns>The exact registered owner, or null when it is absent.</returns>
            /// <exception cref="InvalidOperationException">
            /// A standard adapter matches more than one registered owner by generation identity.
            /// </exception>
            internal IAsyncNodeManager? FindRegisteredOwner(IAsyncNodeManager nodeManager)
            {
                foreach (RoutingOwner owner in Owners)
                {
                    if (ReferenceEquals(owner.Manager, nodeManager))
                    {
                        return owner.Manager;
                    }
                }

                IAsyncNodeManager key = GetGenerationIdentity(nodeManager);
                bool adapter = IsStandardAdapter(nodeManager);
                RoutingOwner? match = null;
                foreach (RoutingOwner owner in Owners)
                {
                    if ((!adapter && !IsStandardAdapter(owner.Manager)) || !ReferenceEquals(owner.LookupKey, key))
                    {
                        continue;
                    }
                    if (match is not null)
                    {
                        throw new InvalidOperationException(
                            "A standard adapter matches more than one registered NodeManager.");
                    }
                    match = owner;
                }
                return match?.Manager;
            }

            /// <summary>
            /// Attempts to resolve a manager to its exact generation in this view.
            /// </summary>
            /// <param name="nodeManager">The manager in the view.</param>
            /// <param name="generation">The matching generation, when present.</param>
            /// <returns><c>true</c> when the manager is present in the view.</returns>
            internal bool TryGetGeneration(
                IAsyncNodeManager nodeManager,
                out NodeManagerGeneration? generation)
            {
                if (TryResolveOwner(nodeManager, out RoutingOwner? owner))
                {
                    generation = owner!.Generation;
                    return true;
                }
                generation = null;
                return false;
            }

            /// <summary>
            /// Resolves an unbound event source through a visible facade over the same resource.
            /// </summary>
            /// <param name="nodeManager">The event source.</param>
            /// <param name="generation">The exact published generation, when present.</param>
            /// <param name="includeHidden">Whether a staged owner may be resolved for binding.</param>
            /// <returns><c>true</c> if the source has an unambiguous owner in this view.</returns>
            internal bool TryGetSourceGeneration(
                IAsyncNodeManager nodeManager,
                out NodeManagerGeneration? generation,
                bool includeHidden = false)
            {
                generation = null;
                Dictionary<IAsyncNodeManager, NodeManagerGeneration?> resources =
                    includeHidden ? m_resources : m_visibleResources;
                if (resources.TryGetValue(nodeManager, out NodeManagerGeneration? exact) && exact is null)
                {
                    return false;
                }
                // The exact registered object is unambiguous even when its resource has other owners.
                foreach (RoutingOwner owner in Owners)
                {
                    if (ReferenceEquals(owner.Manager, nodeManager))
                    {
                        if (includeHidden || !IsHidden(owner.Generation))
                        {
                            generation = owner.Generation;
                            return true;
                        }
                        return false;
                    }
                }
                bool adapter = IsStandardAdapter(nodeManager);
                IAsyncNodeManager key = GetGenerationIdentity(nodeManager);
                IAsyncNodeManager sourceResource = GetIdentity(nodeManager);
                if (adapter &&
                    ReferenceEquals(key, GetGenerationIdentity(sourceResource)) &&
                    resources.TryGetValue(sourceResource, out NodeManagerGeneration? shared) &&
                    shared is null)
                {
                    return false;
                }
                if (adapter)
                {
                    foreach (RoutingOwner owner in Owners)
                    {
                        if ((includeHidden || !IsHidden(owner.Generation)) &&
                            ReferenceEquals(owner.LookupKey, key))
                        {
                            if (generation is not null && !ReferenceEquals(generation, owner.Generation))
                            {
                                generation = null;
                                return false;
                            }
                            generation = owner.Generation;
                        }
                    }
                    if (generation is not null)
                    {
                        return true;
                    }
                }
                if (!ReferenceEquals(key, GetGenerationIdentity(sourceResource)))
                {
                    return false;
                }
                return resources.TryGetValue(sourceResource, out generation) && generation is not null;
            }

            /// <summary>
            /// Checks whether the exact generation remains visible in this view.
            /// </summary>
            /// <param name="generation">The generation already bound to the operation.</param>
            /// <returns>Whether a visible owner carries that exact generation.</returns>
            internal bool ContainsVisibleGenerationOwner(NodeManagerGeneration generation)
            {
                return ContainsGeneration(generation) && !IsHidden(generation);
            }

            /// <summary>
            /// Checks whether any visible or hidden owner uses the specified physical resource.
            /// </summary>
            internal bool ContainsSourceResource(IAsyncNodeManager nodeManager)
            {
                return m_resources.ContainsKey(GetIdentity(nodeManager));
            }

            /// <summary>
            /// Attempts to acquire a request pin while this view remains published.
            /// </summary>
            /// <param name="slot">The epoch counter slot on success.</param>
            /// <returns><c>true</c> if this view admitted the request.</returns>
            internal bool TryPin(out int slot)
            {
                return Epoch.TryPin(out slot);
            }

            /// <summary>
            /// Gets the type image owned by this routing generation.
            /// </summary>
            public TypeTable? TypeTree { get; private init; }

            /// <summary>
            /// Gets the factory image owned by this routing generation.
            /// </summary>
            public EncodeableFactory? Factory { get; private init; }

            /// <summary>
            /// Gets the immutable application state owned by this routing generation.
            /// </summary>
            public IReadOnlyDictionary<IAsyncNodeManager, INodeManagerReadImage> ReadImages { get; }

            /// <summary>
            /// Gets all registered NodeManagers, in dispatch order, including hidden ones.
            /// </summary>
            public IAsyncNodeManager[] NodeManagers { get; }

            /// <summary>
            /// Gets the NodeManagers serving each namespace index, including hidden ones.
            /// </summary>
            public IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>> NamespaceManagers { get; }

            /// <summary>
            /// Gets the registered NodeManagers that are not reachable by Clients.
            /// </summary>
            public IAsyncNodeManager[] HiddenNodeManagers { get; }

            /// <summary>
            /// Gets the NodeManagers that are reachable by Clients, in dispatch order.
            /// </summary>
            public IAsyncNodeManager[] VisibleNodeManagers { get; }

            /// <summary>
            /// Gets the exact override owners captured by this routing view.
            /// </summary>
            internal IReadOnlyDictionary<NodeId, IAsyncNodeManager> NodeOverrides { get; }

            /// <summary>
            /// Gets the references frozen for a previously published routing view.
            /// </summary>
            internal bool TryGetReferences(NodeState node, out ArrayOf<IReference> references)
            {
                return Volatile.Read(ref m_referenceImages).TryGetValue(node, out references);
            }

            /// <summary>
            /// Captures the reference images currently installed on this view.
            /// </summary>
            internal Dictionary<NodeState, ArrayOf<IReference>> CopyReferenceImages()
            {
                return new Dictionary<NodeState, ArrayOf<IReference>>(
                    Volatile.Read(ref m_referenceImages), RefEqualityComparer.Default);
            }

            /// <summary>
            /// Installs prepared reference images before the routing view is replaced.
            /// </summary>
            internal void InstallReferenceImages(Dictionary<NodeState, ArrayOf<IReference>> images)
            {
                Volatile.Write(ref m_referenceImages, images);
            }

            /// <summary>
            /// Gets the NodeManagers serving each namespace index, excluding hidden ones.
            /// </summary>
            public IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>>
                VisibleNamespaceManagers
            { get; }

            /// <summary>
            /// Resolves bare managers to owners for the test-only constructor.
            /// </summary>
            private static RoutingOwner[] ResolveOwners(
                IAsyncNodeManager[] nodeManagers,
                IReadOnlyDictionary<int, IReadOnlyList<IAsyncNodeManager>> namespaceManagers,
                IAsyncNodeManager[] hiddenNodeManagers,
                out Dictionary<int, RoutingOwner[]> routes,
                out RoutingOwner[] hidden)
            {
                RoutingOwner[] owners =
                    [.. nodeManagers.Select(manager => new RoutingOwner(manager, GetOrCreate(manager)))];
                RoutingOwner Resolve(IAsyncNodeManager manager)
                {
                    foreach (RoutingOwner owner in owners)
                    {
                        if (ReferenceEquals(owner.Manager, manager))
                        {
                            return owner;
                        }
                    }
                    return new RoutingOwner(manager, GetOrCreate(manager));
                }
                routes = namespaceManagers.ToDictionary(
                    entry => entry.Key,
                    entry => (RoutingOwner[])[.. entry.Value.Select(Resolve)]);
                hidden = [.. hiddenNodeManagers.Select(Resolve)];
                return owners;
            }

            /// <summary>
            /// Replaces every route and hidden entry of a registered generation with its registered owner, so
            /// the dispatch order and the namespace routes of one view hold the same manager objects and
            /// request dispatch can match them by reference.
            /// </summary>
            private static (IReadOnlyDictionary<int, RoutingOwner[]> Routes, RoutingOwner[] Hidden) Canonicalize(
                RoutingOwner[] owners,
                IReadOnlyDictionary<int, RoutingOwner[]> routes,
                RoutingOwner[] hiddenOwners)
            {
                if (owners.Length == 0)
                {
                    return (routes, hiddenOwners);
                }
                var registered = new Dictionary<NodeManagerGeneration, RoutingOwner>(
                    owners.Length, RefEqualityComparer.Default);
                var registeredKeys = new Dictionary<IAsyncNodeManager, RoutingOwner>(
                    owners.Length, RefEqualityComparer.Default);
                foreach (RoutingOwner owner in owners)
                {
                    registered.TryAdd(owner.Generation, owner);
                    registeredKeys.TryAdd(owner.LookupKey, owner);
                }
                RoutingOwner[] Normalize(RoutingOwner[] entries)
                {
                    RoutingOwner[]? normalized = null;
                    for (int ii = 0; ii < entries.Length; ii++)
                    {
                        RoutingOwner entry = entries[ii];
                        if ((registered.TryGetValue(entry.Generation, out RoutingOwner? owner) ||
                                (entry.IsRouteOnly && registeredKeys.TryGetValue(entry.LookupKey, out owner))) &&
                            !ReferenceEquals(owner, entry))
                        {
                            normalized ??= (RoutingOwner[])entries.Clone();
                            normalized[ii] = owner!;
                        }
                    }
                    // A placeholder and its registered owner can meet in one route: keep the first entry.
                    return normalized is null
                        ? entries
                        : [.. normalized.Distinct<RoutingOwner>(RefEqualityComparer.Default)];
                }
                Dictionary<int, RoutingOwner[]>? canonicalRoutes = null;
                foreach (KeyValuePair<int, RoutingOwner[]> route in routes)
                {
                    RoutingOwner[] normalized = Normalize(route.Value);
                    if (!ReferenceEquals(normalized, route.Value))
                    {
                        canonicalRoutes ??= routes.ToDictionary(static entry => entry.Key, static entry => entry.Value);
                        canonicalRoutes[route.Key] = normalized;
                    }
                }
                return (canonicalRoutes ?? routes, Normalize(hiddenOwners));
            }

            /// <summary>
            /// Builds the namespace routes that exclude hidden NodeManagers, dropping namespaces
            /// left without any visible NodeManager.
            /// </summary>
            private static Dictionary<int, IReadOnlyList<IAsyncNodeManager>>
                CreateVisibleNamespaceManagers(
                    IReadOnlyDictionary<int, RoutingOwner[]> routes,
                    HashSet<NodeManagerGeneration> hidden)
            {
                var visibleRoutes =
                    new Dictionary<int, IReadOnlyList<IAsyncNodeManager>>();
                foreach (KeyValuePair<int, RoutingOwner[]> route in routes)
                {
                    IAsyncNodeManager[] visibleManagers =
                    [
                        .. route.Value.Where(owner => !hidden.Contains(owner.Generation))
                            .Select(static owner => owner.Manager)
                    ];
                    if (visibleManagers.Length > 0)
                    {
                        visibleRoutes[route.Key] = visibleManagers;
                    }
                }
                return visibleRoutes;
            }

            /// <summary>
            /// Maps each physical resource to the single generation that represents it, or to null when
            /// distinct logical owners or generations share it.
            /// </summary>
            private static Dictionary<IAsyncNodeManager, NodeManagerGeneration?> MapSourceResources(
                RoutingOwner[] owners,
                HashSet<NodeManagerGeneration> hidden,
                bool includeHidden)
            {
                var firstOwners = new Dictionary<IAsyncNodeManager, RoutingOwner>(RefEqualityComparer.Default);
                var resources = new Dictionary<IAsyncNodeManager, NodeManagerGeneration?>(RefEqualityComparer.Default);
                foreach (RoutingOwner owner in owners)
                {
                    if (!includeHidden && hidden.Contains(owner.Generation))
                    {
                        continue;
                    }
                    if (!firstOwners.TryGetValue(owner.ResourceKey, out RoutingOwner? first))
                    {
                        firstOwners.Add(owner.ResourceKey, owner);
                        resources.Add(owner.ResourceKey, owner.Generation);
                    }
                    else if (!ReferenceEquals(first.Generation, owner.Generation) ||
                        !ReferenceEquals(first.LookupKey, owner.LookupKey))
                    {
                        resources[owner.ResourceKey] = null;
                    }
                }
                return resources;
            }

            /// <summary>The generations routed by this view, for membership checks.</summary>
            private readonly HashSet<NodeManagerGeneration> m_generations;

            /// <summary>The generations hidden from Clients in this view.</summary>
            private readonly HashSet<NodeManagerGeneration> m_hidden;

            /// <summary>The visible resources and their unique generation, or null when ambiguous.</summary>
            private readonly Dictionary<IAsyncNodeManager, NodeManagerGeneration?> m_visibleResources;

            /// <summary>The resources and their unique generation including hidden owners, or null when ambiguous.</summary>
            private readonly Dictionary<IAsyncNodeManager, NodeManagerGeneration?> m_resources;

            /// <summary>The generations whose readiness was pending when this view was built.</summary>
            private readonly NodeManagerGeneration[] m_pendingReadiness;

            /// <summary>The frozen reference images for this routing view.</summary>
            private Dictionary<NodeState, ArrayOf<IReference>> m_referenceImages =
                new(RefEqualityComparer.Default);
        }

        /// <summary>
        /// Captures a lifecycle-managed NodeManager's ordering in the routing table.
        /// </summary>
        internal sealed class NodeManagerRoutingPosition
        {
            /// <summary>
            /// Initializes a captured routing position.
            /// </summary>
            /// <param name="managerPosition">The position in the global manager list.</param>
            /// <param name="namespaceRoutePositions">The position in each namespace route.</param>
            /// <param name="wasVisible">Whether the manager was visible to clients.</param>
            public NodeManagerRoutingPosition(
                NodeManagerInsertionPoint managerPosition,
                IReadOnlyDictionary<int, NodeManagerInsertionPoint> namespaceRoutePositions,
                bool wasVisible)
            {
                ManagerPosition = managerPosition;
                NamespaceRoutePositions = namespaceRoutePositions;
                WasVisible = wasVisible;
            }

            /// <summary>
            /// Gets the position in the global manager list.
            /// </summary>
            public NodeManagerInsertionPoint ManagerPosition { get; }

            /// <summary>
            /// Gets the position in each namespace route.
            /// </summary>
            public IReadOnlyDictionary<int, NodeManagerInsertionPoint>
                NamespaceRoutePositions
            { get; }

            /// <summary>
            /// Gets whether the manager was visible to clients.
            /// </summary>
            public bool WasVisible { get; }
        }

        /// <summary>
        /// Identifies an insertion point by its former index and neighboring generations.
        /// </summary>
        internal sealed class NodeManagerInsertionPoint
        {
            /// <summary>
            /// Initializes an insertion point.
            /// </summary>
            /// <param name="index">The former absolute index.</param>
            /// <param name="previous">The former predecessor, if any.</param>
            /// <param name="next">The former successor, if any.</param>
            public NodeManagerInsertionPoint(
                int index,
                NodeManagerGeneration? previous,
                NodeManagerGeneration? next)
            {
                Index = index;
                Previous = previous;
                Next = next;
            }

            /// <summary>
            /// Gets the former absolute index.
            /// </summary>
            public int Index { get; }

            /// <summary>
            /// Gets the generation that formerly preceded the removed manager.
            /// </summary>
            public NodeManagerGeneration? Previous { get; }

            /// <summary>
            /// Gets the generation that formerly followed the removed manager.
            /// </summary>
            public NodeManagerGeneration? Next { get; }
        }

        /// <summary>
        /// Gets the current published routing revision.
        /// </summary>
        internal RoutingSnapshot Revision => Volatile.Read(ref m_snapshot);

        /// <summary>
        /// Pins the current routing revision, retrying when publication closes the view concurrently.
        /// </summary>
        /// <returns>The immutable view, epoch, and matching counter slot.</returns>
        internal (RoutingSnapshot Snapshot, AddressSpaceEpoch Epoch, int Slot) PinCurrent()
        {
            var spinWait = new SpinWait();
            while (true)
            {
                RoutingSnapshot snapshot = Revision;
                if (!snapshot.TryPin(out int slot))
                {
                    spinWait.SpinOnce();
                    continue;
                }
                if (ReferenceEquals(snapshot, Revision))
                {
                    return (snapshot, snapshot.Epoch, slot);
                }
                snapshot.Epoch.Exit(slot);
                spinWait.SpinOnce();
            }
        }

        /// <summary>
        /// Gets the type registration image captured by this routing revision.
        /// </summary>
        internal TypeTable? TypeTree => Revision.TypeTree;

        /// <summary>
        /// Gets the encodeable registration image captured by this routing revision.
        /// </summary>
        internal EncodeableFactory? Factory => Revision.Factory;

        /// <summary>
        /// Gets live routes. Metadata image scopes never select dispatch routes.
        /// </summary>
        private RoutingSnapshot ReadSnapshot => Volatile.Read(ref m_snapshot);

        /// <summary>
        /// Gets the live published application state for a node manager.
        /// </summary>
        /// <param name="owner">The node manager that owns the image.</param>
        /// <returns>The read image, or null if the owner has none.</returns>
        internal INodeManagerReadImage? GetReadImage(IAsyncNodeManager owner)
        {
            return Revision.ReadImages.TryGetValue(owner, out INodeManagerReadImage? image) ? image : null;
        }

        /// <summary>
        /// Builds the routing image that results from adding, replacing and removing node managers.
        /// </summary>
        /// <param name="candidates">The prepared node managers to add or replace.</param>
        /// <param name="removed">The node managers to retire.</param>
        /// <param name="resolveNamespaces">Resolves the namespace indexes served by a node manager.</param>
        /// <param name="typeTree">The type tree to publish.</param>
        /// <param name="factory">The encodeable factory to publish.</param>
        /// <param name="readImages">The read images to publish.</param>
        /// <returns>The prepared routes that can be reserved and published.</returns>
        /// <exception cref="InvalidOperationException">
        /// A candidate has been consumed, has lost its identity or is already registered;
        /// a candidate or predecessor is repeated; a retirement is not registered; or a read image
        /// has no unique owner in the next view.
        /// </exception>
        internal PreparedRoutes PrepareBatch(
            ArrayOf<PreparedNodeManager> candidates,
            ArrayOf<IAsyncNodeManager> removed,
            Func<IAsyncNodeManager, IEnumerable<int>> resolveNamespaces,
            TypeTable typeTree,
            EncodeableFactory? factory,
            ArrayOf<INodeManagerReadImage> readImages = default)
        {
            lock (m_lock)
            {
                RoutingSnapshot current = m_snapshot;
                var removals = new HashSet<NodeManagerGeneration>(RefEqualityComparer.Default);
                for (int index = 0; index < removed.Count; index++)
                {
                    removals.Add(ResolveRetirement(current, removed[index]));
                }
                var publishing = new HashSet<NodeManagerGeneration>(RefEqualityComparer.Default);
                var replacements = new Dictionary<NodeManagerGeneration, RoutingOwner>(
                    RefEqualityComparer.Default);
                var additions = new List<RoutingOwner>();
                var candidateOwners = new List<RoutingOwner>(candidates.Count);
                foreach (PreparedNodeManager candidate in candidates)
                {
                    candidate.ValidateForPublication();
                    if (!TryGetCandidateIdentity(candidate))
                    {
                        throw new InvalidOperationException("A candidate no longer owns its assigned generation.");
                    }
                    var owner = new RoutingOwner(candidate.NodeManager, candidate.Generation);
                    if (!publishing.Add(owner.Generation))
                    {
                        throw new InvalidOperationException("A batch candidate was supplied more than once.");
                    }
                    candidateOwners.Add(owner);
                    if (candidate.ReplacedNodeManager is { } replaced)
                    {
                        NodeManagerGeneration predecessor = ResolveRetirement(current, replaced);
                        removals.Add(predecessor);
                        if (!replacements.TryAdd(predecessor, owner))
                        {
                            throw new InvalidOperationException("A batch predecessor was supplied more than once.");
                        }
                    }
                    else
                    {
                        additions.Add(owner);
                    }
                    if (current.FindRegisteredOwner(candidate.NodeManager) is not null)
                    {
                        throw new InvalidOperationException("A batch candidate is already registered.");
                    }
                }

                var owners = new List<RoutingOwner>();
                foreach (RoutingOwner owner in current.Owners)
                {
                    if (replacements.TryGetValue(owner.Generation, out RoutingOwner? replacement))
                    {
                        owners.Add(replacement);
                    }
                    else if (!removals.Contains(owner.Generation))
                    {
                        owners.Add(owner);
                    }
                }
                owners.AddRange(additions);

                var routes = new Dictionary<int, RoutingOwner[]>();
                var namespaceChanges = new HashSet<int>();
                foreach (KeyValuePair<int, RoutingOwner[]> route in current.Routes)
                {
                    RoutingOwner[] retained = [.. route.Value.Where(owner => !removals.Contains(owner.Generation))];
                    if (retained.Length != 0)
                    {
                        routes.Add(route.Key, retained);
                    }
                    if (retained.Length != route.Value.Length)
                    {
                        namespaceChanges.Add(route.Key);
                    }
                }
                foreach (RoutingOwner candidate in candidateOwners)
                {
                    foreach (int index in resolveNamespaces(candidate.Manager).Distinct())
                    {
                        namespaceChanges.Add(index);
                        routes.TryGetValue(index, out RoutingOwner[]? existing);
                        routes[index] = existing is null
                            ? [candidate]
                            : [.. Without(existing, candidate), candidate];
                    }
                }
                // Unrelated alias order must not become an artificial publication conflict.
                foreach (int index in namespaceChanges)
                {
                    if (routes.TryGetValue(index, out RoutingOwner[]? changed))
                    {
                        routes[index] = [.. changed.OrderBy(owner => IndexOf(owners, owner.Generation))];
                    }
                }
                IEqualityComparer<IAsyncNodeManager> ownerComparer = RefEqualityComparer.Default;
                Dictionary<IAsyncNodeManager, INodeManagerReadImage> images =
                    current.ReadImages.ToDictionary(
                        entry => entry.Key, entry => entry.Value, ownerComparer);
                var imageOwners = new HashSet<IAsyncNodeManager>(RefEqualityComparer.Default);
                foreach (INodeManagerReadImage image in readImages)
                {
                    if (image?.Owner is not { } owner || !owners.Any(entry => ReferenceEquals(entry.Manager, owner)))
                    {
                        throw new InvalidOperationException("A read image has no owner in the prepared routing image.");
                    }
                    if (!imageOwners.Add(owner))
                    {
                        throw new InvalidOperationException("A publication contains more than one image for an owner.");
                    }
                    images[owner] = image;
                }
                var next = new RoutingSnapshot(
                    [.. owners],
                    routes,
                    [
                        .. current.HiddenOwners.Where(owner =>
                            !removals.Contains(owner.Generation) &&
                            !candidateOwners.Exists(candidate => Matches(owner, candidate)))
                    ],
                    typeTree,
                    factory,
                    images);
                return new PreparedRoutes(this, current, next);

                bool TryGetCandidateIdentity(PreparedNodeManager candidate)
                {
                    return TryGet(
                        candidate.NodeManager, out NodeManagerGeneration? identity) &&
                        ReferenceEquals(identity, candidate.Generation) &&
                        (candidate.ReplacedNodeManager is not { } predecessor ||
                            ReferenceEquals(current.GetGeneration(predecessor).Slot, candidate.Generation.Slot));
                }
            }
        }

        /// <summary>
        /// Resolves a manager that a batch retires to its registered generation.
        /// </summary>
        /// <exception cref="InvalidOperationException">The manager is not registered.</exception>
        private static NodeManagerGeneration ResolveRetirement(RoutingSnapshot current, IAsyncNodeManager manager)
        {
            IAsyncNodeManager owner = current.FindRegisteredOwner(manager) ??
                throw new InvalidOperationException("A batch retirement is not registered.");
            return current.GetGeneration(owner);
        }

        /// <summary>
        /// Explains a failed admission by a real publication or a changed routing image, never a busy retry.
        /// </summary>
        internal Task GetPublicationChange(RoutingSnapshot previous)
        {
            lock (m_lock)
            {
                if (m_reservedRoutes is { } pending)
                {
                    return pending.WhenReleased;
                }
                if (!ReferenceEquals(m_snapshot, previous))
                {
                    return Task.CompletedTask;
                }
                throw new InvalidOperationException("An unchanged serving routing image cannot admit its owner.");
            }
        }

        /// <summary>
        /// Throws if the routing image is reserved by a pending publication.
        /// </summary>
        private void EnsureMutable()
        {
            if (m_reservedRoutes is not null)
            {
                throw new InvalidOperationException(
                    "The routing image belongs to a pending publication and cannot be changed.");
            }
        }

        private PreparedRoutes? m_reservedRoutes;

        /// <summary>
        /// Routing image prepared for a batch that can be reserved and then published.
        /// </summary>
        internal sealed class PreparedRoutes : IDisposable
        {
            /// <summary>
            /// Gets the routing view prepared for publication.
            /// </summary>
            internal RoutingSnapshot Next => m_next;

            /// <summary>
            /// Creates prepared routes.
            /// </summary>
            /// <param name="owner">The routing table.</param>
            /// <param name="previous">The snapshot the routes were prepared from.</param>
            /// <param name="next">The snapshot to publish.</param>
            internal PreparedRoutes(
                NodeManagerRoutingTable owner,
                RoutingSnapshot previous,
                RoutingSnapshot next)
            {
                m_owner = owner;
                m_previous = previous;
                m_next = next;
                m_reservedNamespaces =
                [
                    .. previous.Routes.Keys.Concat(next.Routes.Keys)
                        .Where(index =>
                            !previous.Routes.TryGetValue(index, out RoutingOwner[]? before) ||
                            !next.Routes.TryGetValue(index, out RoutingOwner[]? after) ||
                            !before.Select(static entry => entry.Generation).SequenceEqual(
                                after.Select(static entry => entry.Generation),
                                RefEqualityComparer.Default))
                ];
                m_changingGenerations = new HashSet<NodeManagerGeneration>(
                    previous.Generations.Concat(next.Generations).Where(generation =>
                        !previous.ContainsGeneration(generation) ||
                        !next.ContainsGeneration(generation) ||
                        previous.IsHidden(generation) != next.IsHidden(generation)),
                    RefEqualityComparer.Default);
            }

            /// <summary>
            /// Gets completion of publication bookkeeping or abandonment.
            /// </summary>
            internal Task WhenReleased
            {
                get
                {
                    lock (m_owner.m_lock)
                    {
                        return m_disposed
                            ? Task.CompletedTask
                            : (m_released ??= new TaskCompletionSource<bool>(
                                TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                    }
                }
            }

            /// <summary>
            /// Reserves this routing transaction, permitting only explicit unrelated namespace reconciliation.
            /// </summary>
            public void Reserve()
            {
                lock (m_owner.m_lock)
                {
                    if (m_disposed || m_published || ReferenceEquals(m_owner.m_reservedRoutes, this))
                    {
                        throw new InvalidOperationException("The routing publication is no longer preparable.");
                    }
                    if (!ReferenceEquals(m_owner.m_snapshot, m_previous))
                    {
                        throw new InvalidOperationException("Routing changed during batch preparation.");
                    }
                    m_owner.EnsureMutable();
                    ValidatePublicationTransitions(m_previous, m_next);
                    m_owner.m_reservedRoutes = this;
                }
            }

            /// <summary>
            /// Checks whether an alias mutation touches a namespace or owner changed by this exact publication.
            /// </summary>
            internal bool ConflictsWithNamespace(int namespaceIndex, IAsyncNodeManager nodeManager)
            {
                lock (m_owner.m_lock)
                {
                    ValidateNamespaceMutation();
                    return m_reservedNamespaces.Contains(namespaceIndex) ||
                        IsChanging(m_previous, nodeManager) ||
                        IsChanging(m_next, nodeManager);
                }
            }

            /// <summary>
            /// Resolves a manager in one image and checks whether this publication changes its generation.
            /// </summary>
            private bool IsChanging(RoutingSnapshot image, IAsyncNodeManager nodeManager)
            {
                return image.TryResolveOwner(nodeManager, out RoutingOwner? owner) &&
                    m_changingGenerations.Contains(owner!.Generation);
            }

            /// <summary>
            /// Mirrors an allowed alias mutation into the serving image and this reserved successor only.
            /// </summary>
            /// <exception cref="InvalidOperationException">
            /// The reservation is no longer current, the namespace or manager conflicts with it,
            /// or the reserved successor routes are inconsistent.
            /// </exception>
            internal bool ChangeNamespace(
                int namespaceIndex,
                IAsyncNodeManager nodeManager,
                bool register,
                bool visible)
            {
                lock (m_owner.m_lock)
                {
                    if (ConflictsWithNamespace(namespaceIndex, nodeManager))
                    {
                        throw new InvalidOperationException("The namespace mutation conflicts with this publication.");
                    }
                    RoutingSnapshot? serving = register
                        ? PrepareNamespaceRegistration(m_previous, namespaceIndex, nodeManager, visible)
                        : PrepareNamespaceUnregistration(m_previous, namespaceIndex, nodeManager, null);
                    if (serving is null)
                    {
                        return false;
                    }
                    RoutingSnapshot successor;
                    try
                    {
                        successor = (register
                            ? PrepareNamespaceRegistration(m_next, namespaceIndex, nodeManager, visible)
                            : PrepareNamespaceUnregistration(m_next, namespaceIndex, nodeManager, null)) ??
                            throw new InvalidOperationException("The reserved namespace routes are inconsistent.");
                    }
                    catch
                    {
                        serving.Epoch.Close();
                        throw;
                    }
                    try
                    {
                        ValidatePublicationTransitions(m_previous, serving);
                        ValidatePublicationTransitions(m_previous, successor);
                    }
                    catch
                    {
                        serving.Epoch.Close();
                        successor.Epoch.Close();
                        throw;
                    }
                    RoutingSnapshot replaced = m_next;
                    m_owner.PublishSnapshot(serving);
                    m_previous = serving;
                    m_next = successor;
                    replaced.Epoch.Close();
                    return true;
                }
            }

            /// <summary>
            /// Attempts reservation without treating a competing publication or stale image as cleanup failure.
            /// </summary>
            internal bool TryReserve(out Task ready)
            {
                lock (m_owner.m_lock)
                {
                    if (m_disposed || m_published || ReferenceEquals(m_owner.m_reservedRoutes, this))
                    {
                        throw new InvalidOperationException("The routing publication is no longer preparable.");
                    }
                    if (m_owner.m_reservedRoutes is { } pending)
                    {
                        ready = pending.WhenReleased;
                        return false;
                    }
                    ready = Task.CompletedTask;
                    if (!ReferenceEquals(m_owner.m_snapshot, m_previous))
                    {
                        return false;
                    }
                    ValidatePublicationTransitions(m_previous, m_next);
                    m_owner.m_reservedRoutes = this;
                    return true;
                }
            }

            /// <summary>
            /// Publishes the prepared snapshot. Repeated calls have no effect.
            /// </summary>
            public bool Publish()
            {
                lock (m_owner.m_lock)
                {
                    if (m_published)
                    {
                        return m_historianRegistrationsChanged;
                    }
                    if (m_disposed || !ReferenceEquals(m_owner.m_reservedRoutes, this))
                    {
                        throw new InvalidOperationException("The routing publication has not been reserved.");
                    }
                    m_historianRegistrationsChanged = m_owner.PublishSnapshot(m_next);
                    m_published = true;
                    return m_historianRegistrationsChanged;
                }
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                TaskCompletionSource<bool>? released = null;
                try
                {
                    lock (m_owner.m_lock)
                    {
                        if (m_disposed)
                        {
                            return;
                        }
                        try
                        {
                            if (!m_published)
                            {
                                m_next.Epoch.Close();
                            }
                        }
                        finally
                        {
                            if (ReferenceEquals(m_owner.m_reservedRoutes, this))
                            {
                                m_owner.m_reservedRoutes = null;
                            }
                            m_disposed = true;
                            released = m_released;
                        }
                    }
                }
                finally
                {
                    released?.TrySetResult(true);
                }
            }

            /// <summary>
            /// Prevents alias reconciliation from accepting stale work or another publication's reservation.
            /// </summary>
            /// <exception cref="InvalidOperationException">
            /// This publication is disposed, already published, not the current reservation,
            /// or based on a stale routing snapshot.
            /// </exception>
            private void ValidateNamespaceMutation()
            {
                if (m_disposed ||
                    m_published ||
                    !ReferenceEquals(m_owner.m_reservedRoutes, this) ||
                    !ReferenceEquals(m_owner.m_snapshot, m_previous))
                {
                    throw new InvalidOperationException("The routing publication has not been reserved.");
                }
            }

            private readonly NodeManagerRoutingTable m_owner;

            /// <summary>The serving image, advanced only by permitted mutations under this exact reservation.</summary>
            private RoutingSnapshot m_previous;

            /// <summary>
            /// The preallocated successor containing the batch and every completed permitted alias mutation.
            /// </summary>
            private RoutingSnapshot m_next;

            /// <summary>
            /// Namespace routes changed by the prepared transaction, never by permitted alias mutations.
            /// </summary>
            private readonly HashSet<int> m_reservedNamespaces;

            /// <summary>Generations whose lifetime or visibility changes in the prepared transaction.</summary>
            private readonly HashSet<NodeManagerGeneration> m_changingGenerations;
            private bool m_published;
            private bool m_disposed;
            private bool m_historianRegistrationsChanged;

            /// <summary>Signals completion only when another cleanup actually encounters this reservation.</summary>
            private TaskCompletionSource<bool>? m_released;
        }
    }
}
