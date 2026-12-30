// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The event-generation state that service dispatch needs: generation admissions for
    /// all-events and condition-refresh callbacks, the retired generations whose all-events
    /// bindings are still held, and the reconciler that changes those bindings.
    /// </summary>
    /// <remarks>
    /// This is the only lifecycle-owned state <see cref="NodeManagerServiceDispatcher"/> reaches.
    /// It exposes no lifecycle semaphore, no routing mutation and no host admission.
    /// </remarks>
    internal interface IEventGenerationSource
    {
        /// <summary>
        /// Gets the server-owned reconciler shared by lifecycle and request binding dispatch.
        /// </summary>
        GenerationReconciler GenerationReconciler { get; }

        /// <summary>
        /// Gets the retired generations whose all-events binding records have not been released yet.
        /// </summary>
        NodeManagerGeneration[] RetiringEventGenerations { get; }

        /// <summary>
        /// Signals the lifecycle drain observer that a retired generation may have released
        /// its last monitored item.
        /// </summary>
        void NotifyRetiredGenerationDrainObserver();

        /// <summary>
        /// Acquires generation admissions for all-events callbacks on currently serving managers only.
        /// </summary>
        /// <param name="activeNodeManagers">The managers captured by the operation's routing view.</param>
        /// <returns>The admitted dispatches; the caller disposes them.</returns>
        NodeManagerEventSources.NotificationDispatchLease[] GetAllEventNotificationDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers);

        /// <summary>
        /// Acquires generation admissions for condition refresh on the currently serving managers that
        /// report events to the items; each dispatch covers only the items of its manager.
        /// </summary>
        /// <param name="activeNodeManagers">The managers captured by the operation's routing view.</param>
        /// <param name="monitoredItems">The monitored items included in the operation.</param>
        /// <returns>The admitted dispatches; the caller disposes them.</returns>
        NodeManagerEventSources.NotificationDispatchLease[] GetConditionRefreshDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers,
            IList<IEventMonitoredItem> monitoredItems);

        /// <summary>
        /// Acquires generation admissions for all-events unsubscribe on currently serving managers.
        /// </summary>
        /// <returns>The admitted dispatches; the caller disposes them.</returns>
        NodeManagerEventSources.NotificationDispatchLease[] GetAllEventUnsubscribeDispatches();
    }

    /// <summary>
    /// Owns event-source emission for one <see cref="MasterNodeManager"/>: which generation a
    /// notification source belongs to, the striped gate admissions that keep it alive while a
    /// notification is delivered, the leases for all-events and condition-refresh callbacks,
    /// and the retired generations whose all-events bindings are still being released.
    /// </summary>
    /// <remarks>
    /// The collaborator reads the routing snapshot and the generation registry. It never
    /// acquires lifecycle semaphores or mutates routes; the master records retiring generations
    /// through <see cref="TrackRetiringEventGenerations"/> when a lifecycle change publishes.
    /// </remarks>
    internal sealed class NodeManagerEventSources : IEventGenerationSource
    {
        /// <summary>
        /// Creates the event-source collaborator over the master's routing table.
        /// </summary>
        /// <param name="nodeManagers">The routing table owned by the master.</param>
        /// <param name="generationReconciler">The server-owned generation reconciler.</param>
        public NodeManagerEventSources(
            NodeManagerRoutingTable nodeManagers,
            GenerationReconciler generationReconciler)
        {
            m_nodeManagers = nodeManagers ?? throw new ArgumentNullException(nameof(nodeManagers));
            GenerationReconciler = generationReconciler ??
                throw new ArgumentNullException(nameof(generationReconciler));
        }

        /// <inheritdoc/>
        public GenerationReconciler GenerationReconciler { get; }

        /// <summary>
        /// Gets the generation registry of this server, owned by its routing table.
        /// </summary>
        private NodeManagerGenerationRegistry Generations => m_nodeManagers.Generations;

        /// <summary>
        /// Gets the retired generations whose all-events binding records have not been released yet. Item deletion
        /// releases its binding on these generations so a deleted item is never retained by a retired manager.
        /// The array is empty unless a lifecycle change retired a generation.
        /// </summary>
        public NodeManagerGeneration[] RetiringEventGenerations => Volatile.Read(ref m_retiringEventGenerations);

        /// <summary>
        /// Records generations retired by a published lifecycle change.
        /// </summary>
        /// <param name="generations">The generations the change retired.</param>
        internal void TrackRetiringEventGenerations(List<NodeManagerGeneration> generations)
        {
            if (generations.Count == 0)
            {
                return;
            }
            lock (m_retiringEventGenerationsLock)
            {
                NodeManagerGeneration[] current = m_retiringEventGenerations;
                var next = new List<NodeManagerGeneration>(current);
                foreach (NodeManagerGeneration generation in generations)
                {
                    if (!next.Contains(generation))
                    {
                        next.Add(generation);
                    }
                }
                Volatile.Write(ref m_retiringEventGenerations, [.. next]);
            }
        }

        /// <summary>
        /// Forgets a retired generation once its all-events binding records were released.
        /// </summary>
        /// <param name="generation">The released generation.</param>
        /// <exception cref="ArgumentNullException"><paramref name="generation"/> is <c>null</c>.</exception>
        internal void ReleaseRetiringEventGeneration(NodeManagerGeneration generation)
        {
            if (generation is null)
            {
                throw new ArgumentNullException(nameof(generation));
            }

            lock (m_retiringEventGenerationsLock)
            {
                NodeManagerGeneration[] current = m_retiringEventGenerations;
                int index = Array.IndexOf(current, generation);
                if (index < 0)
                {
                    return;
                }
                var next = new NodeManagerGeneration[current.Length - 1];
                Array.Copy(current, 0, next, 0, index);
                Array.Copy(current, index + 1, next, index, next.Length - index);
                Volatile.Write(ref m_retiringEventGenerations, next);
            }
        }

        /// <summary>
        /// Installs the lifecycle drain observer.
        /// </summary>
        /// <param name="observer">The observer, or <c>null</c> to remove it.</param>
        internal void SetRetiredGenerationDrainObserver(Action? observer)
        {
            m_retiredGenerationDrainObserver = observer;
        }

        /// <inheritdoc/>
        public void NotifyRetiredGenerationDrainObserver()
        {
            m_retiredGenerationDrainObserver?.Invoke();
        }

        /// <summary>
        /// Acquires generation admissions for session callbacks on currently serving managers only.
        /// </summary>
        /// <param name="activeNodeManagers">The managers captured by the operation's routing view.</param>
        internal NotificationDispatchLease[] GetSessionNotificationDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers)
        {
            return GetActiveNotificationDispatches(activeNodeManagers, []);
        }

        /// <inheritdoc/>
        public NotificationDispatchLease[] GetAllEventNotificationDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers)
        {
            return GetActiveNotificationDispatches(activeNodeManagers, []);
        }

        /// <inheritdoc/>
        public NotificationDispatchLease[] GetConditionRefreshDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers,
            IList<IEventMonitoredItem> monitoredItems)
        {
            var dispatches = new List<NotificationDispatchLease>(activeNodeManagers.Count);
            NodeManagerRoutingTable.RoutingSnapshot revision = m_nodeManagers.Revision;
            var items = new List<IEventMonitoredItem>();
            var itemSources = new List<EventItemSource>();
            // captured once, so that one node manager at most gets an item of a single notifier.
            var sources = new EventItemSource[monitoredItems.Count];
            for (int ii = 0; ii < sources.Length; ii++)
            {
                if (monitoredItems[ii] is { MonitoringAllEvents: false } item)
                {
                    sources[ii] = EventItemSource.Capture(item);
                }
            }
            try
            {
                foreach (IAsyncNodeManager nodeManager in activeNodeManagers)
                {
                    if (!revision.TryGetGeneration(nodeManager, out NodeManagerGeneration? generation))
                    {
                        continue;
                    }
                    items.Clear();
                    itemSources.Clear();
                    for (int ii = 0; ii < sources.Length; ii++)
                    {
                        IEventMonitoredItem item = monitoredItems[ii];
                        if (item != null && ReportsEventsTo(nodeManager, generation!, item, sources[ii]))
                        {
                            items.Add(item);
                            itemSources.Add(sources[ii]);
                        }
                    }
                    if (items.Count > 0 && generation!.Gate.TryEnter(out int slot))
                    {
                        dispatches.Add(new NotificationDispatchLease(
                            this, nodeManager, generation, [.. items], slot, [.. itemSources]));
                    }
                }
                return [.. dispatches];
            }
            catch
            {
                DisposeNotificationDispatches(dispatches);
                throw;
            }
        }

        /// <summary>
        /// Whether a node manager reports events to an item: the owner of the monitored notifier, or
        /// for an item on the Server object every node manager that has event sources bound to it.
        /// </summary>
        private static bool ReportsEventsTo(
            IAsyncNodeManager nodeManager,
            NodeManagerGeneration generation,
            IEventMonitoredItem item,
            EventItemSource source)
        {
            return item.MonitoringAllEvents
                ? generation.EventBindings.TryGetValue(item, out GenerationEventBindingRecord? record) &&
                    record.HasSources
                : ReferenceEquals(source.Owner, nodeManager);
        }

        /// <inheritdoc/>
        public NotificationDispatchLease[] GetAllEventUnsubscribeDispatches()
        {
            return GetActiveNotificationDispatches([.. m_nodeManagers], []);
        }

        private NotificationDispatchLease[] GetActiveNotificationDispatches(
            IReadOnlyList<IAsyncNodeManager> activeNodeManagers,
            IEventMonitoredItem[] monitoredItems)
        {
            var dispatches = new List<NotificationDispatchLease>(activeNodeManagers.Count);
            NodeManagerRoutingTable.RoutingSnapshot revision = m_nodeManagers.Revision;
            try
            {
                foreach (IAsyncNodeManager nodeManager in activeNodeManagers)
                {
                    if (revision.TryGetGeneration(nodeManager, out NodeManagerGeneration? generation) &&
                        generation!.Gate.TryEnter(out int slot))
                    {
                        var dispatch = new NotificationDispatchLease(
                            this, nodeManager, generation, monitoredItems, slot);
                        try
                        {
                            dispatches.Add(dispatch);
                        }
                        catch
                        {
                            dispatch.Dispose();
                            throw;
                        }
                    }
                }
                return [.. dispatches];
            }
            catch
            {
                DisposeNotificationDispatches(dispatches);
                throw;
            }
        }

        /// <summary>
        /// Releases all notification dispatch leases in the supplied collection.
        /// </summary>
        /// <param name="dispatches">The notification dispatch leases associated with the operation.</param>
        internal static void DisposeNotificationDispatches(
            IReadOnlyList<NotificationDispatchLease> dispatches)
        {
            foreach (NotificationDispatchLease dispatch in dispatches)
            {
                dispatch.Dispose();
            }
        }

        /// <summary>
        /// Retains an admitted node-manager generation while a control-plane callback is dispatched.
        /// </summary>
        internal sealed class NotificationDispatchLease : IDisposable
        {
            /// <summary>
            /// Captures one generation admission and the monitored items covered by the dispatch.
            /// </summary>
            /// <param name="owner">The master node manager responsible for releasing this dispatch lease.</param>
            /// <param name="nodeManager">The exact routed manager receiving the callback.</param>
            /// <param name="generation">The generation admitted by the lease.</param>
            /// <param name="monitoredItems">The monitored items included in the operation.</param>
            /// <param name="slot">The striped generation gate slot released by this lease.</param>
            /// <param name="sources">The sources the items of a condition refresh were routed by.</param>
            public NotificationDispatchLease(
                NodeManagerEventSources owner,
                IAsyncNodeManager nodeManager,
                NodeManagerGeneration generation,
                IEventMonitoredItem[] monitoredItems,
                int slot,
                EventItemSource[]? sources = null)
            {
                m_nodeManager = nodeManager;
                m_sources = sources ?? [];
                Generation = generation;
                MonitoredItems = monitoredItems;
                var emission = new SourceEmissionAdmission(owner, generation, slot);
                m_origin = emission.TransferToOrigin();
            }

            /// <summary>
            /// Gets the node manager receiving the notification dispatch.
            /// </summary>
            /// <exception cref="ObjectDisposedException">The notification dispatch lease has been released.</exception>
            public IAsyncNodeManager NodeManager => Volatile.Read(ref m_nodeManager) ??
                throw new ObjectDisposedException(nameof(NotificationDispatchLease));

            /// <summary>
            /// Gets the exact generation protected by this lease.
            /// </summary>
            public NodeManagerGeneration Generation { get; }

            /// <summary>
            /// Gets the monitored items included in this dispatch.
            /// </summary>
            public IEventMonitoredItem[] MonitoredItems { get; }

            /// <summary>
            /// Gets whether the lease still retains its dispatch owner.
            /// </summary>
            public bool IsActive => m_origin.IsActive;

            /// <summary>
            /// Creates the operations of a refresh callback. Their monitored items are invocation-scoped
            /// targets that carry this dispatch's exact source admission. Items that moved to another
            /// source since they were routed are left out.
            /// </summary>
            /// <param name="context">The request identity that authorized the refresh.</param>
            /// <returns>The operations for this callback.</returns>
            internal ConditionRefreshOperation[] CreateRefreshOperations(OperationContext context)
            {
                var operations = new List<ConditionRefreshOperation>(MonitoredItems.Length);
                for (int ii = 0; ii < MonitoredItems.Length; ii++)
                {
                    if (HasRoutedSource(ii))
                    {
                        var target = new ConditionRefreshTarget(
                            MonitoredItems[ii], m_origin, context.Session, context.NotificationAuthorization);
                        operations.Add(new ConditionRefreshOperation(target, m_sources[ii].Handle));
                    }
                }
                return [.. operations];
            }

            /// <summary>
            /// Whether an item of a condition refresh still has the source it was routed by. An
            /// all-events item has no single source.
            /// </summary>
            /// <param name="index">The index of the item in <see cref="MonitoredItems"/>.</param>
            internal bool HasRoutedSource(int index)
            {
                IEventMonitoredItem item = MonitoredItems[index];
                return item.MonitoringAllEvents || m_sources[index].IsCurrent(item);
            }

            /// <summary>
            /// Gets the source an item of a condition refresh was routed by.
            /// </summary>
            /// <param name="index">The index of the item in <see cref="MonitoredItems"/>.</param>
            internal EventItemSource GetRoutedSource(int index)
            {
                return m_sources[index];
            }

            /// <inheritdoc />
            public void Dispose()
            {
                try
                {
                    m_origin.Dispose();
                }
                finally
                {
                    Interlocked.Exchange(ref m_nodeManager, null);
                }
            }

            /// <summary>
            /// The routed callback owner, released when the dispatch ends.
            /// </summary>
            private IAsyncNodeManager? m_nodeManager;

            /// <summary>
            /// The sources the items of a condition refresh were routed by, in the order of the items.
            /// </summary>
            private readonly EventItemSource[] m_sources;

            /// <summary>
            /// Owns the dispatch admission and revokes any escaped refresh targets.
            /// </summary>
            private readonly SourceEmissionOrigin m_origin;
        }


        /// <summary>
        /// Determines whether a source generation may currently emit notifications.
        /// </summary>
        /// <param name="nodeManager">The source node manager.</param>
        /// <returns><c>true</c> when the source generation is live.</returns>
        internal bool IsSourceEmissionAllowed(IAsyncNodeManager? nodeManager)
        {
            return nodeManager is not null &&
                m_nodeManagers.Revision.TryGetSourceGeneration(
                    nodeManager,
                    out NodeManagerGeneration? generation) &&
                generation!.Gate.State == NodeManagerGenerationState.Live;
        }

        /// <summary>
        /// Resolves a source against the current published routing image.
        /// </summary>
        /// <param name="nodeManager">The source node manager.</param>
        /// <param name="generation">The published generation, when unambiguous.</param>
        /// <returns>Whether the routing image identifies the source.</returns>
        internal bool TryGetSourceGeneration(
            IAsyncNodeManager nodeManager,
            out NodeManagerGeneration? generation)
        {
            return m_nodeManagers.Revision.TryGetSourceGeneration(nodeManager, out generation);
        }

        /// <summary>
        /// Finds an exact legacy owner already bound outside every managed route.
        /// </summary>
        internal bool TryGetLegacySourceGeneration(
            IAsyncNodeManager nodeManager,
            out NodeManagerGeneration? generation)
        {
            if (!m_nodeManagers.Revision.ContainsSourceResource(nodeManager) &&
                Generations.TryGet(nodeManager, out generation) &&
                generation is not null &&
                ReferenceEquals(generation.NodeManager, nodeManager) &&
                ReferenceEquals(generation.Slot.Current, generation))
            {
                return true;
            }
            generation = null;
            return false;
        }

        /// <summary>
        /// Uses the published source generation when available and preserves standalone manager bindings.
        /// </summary>
        /// <param name="server">The server owning the source.</param>
        /// <param name="nodeManager">The source node manager.</param>
        /// <param name="operationContext">The request whose routing image owns the binding, when available.</param>
        /// <returns>The generation associated with the source.</returns>
        /// <exception cref="InvalidOperationException">The source has no unique registered owner.</exception>
        internal static NodeManagerGeneration GetSourceGeneration(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            OperationContext? operationContext = null)
        {
            if (server.TryGetSourceGenerationRouting() is { EventSources: { } eventSources })
            {
                NodeManagerRoutingTable.RoutingSnapshot routing =
                    operationContext?.Execution.RoutingSnapshot ?? eventSources.m_nodeManagers.Revision;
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
                return eventSources.m_nodeManagers.ResolveUnregisteredSource(
                    nodeManager, operationContext?.Execution.RoutingSnapshot);
            }
            return NodeManagerGenerationRegistry.Of(server).GetOrCreate(nodeManager);
        }

        /// <summary>
        /// Uses the item's bound or last released generation when retrying native source cleanup.
        /// </summary>
        internal static NodeManagerGeneration GetItemSourceGeneration(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            IMonitoredItemGenerationBinding binding)
        {
            MonitoredItemSourceSnapshot source = binding.CaptureSource();
            NodeManagerGenerationReference? reference = source.Generation ?? source.ReleasedGeneration;
            if (reference?.TryGetGeneration(out NodeManagerGeneration? generation) == true &&
                generation is not null &&
                IsBoundSource(generation, nodeManager))
            {
                return generation;
            }
            return GetSourceGeneration(server, nodeManager);
        }

        /// <summary>
        /// Matches the generation owner.
        /// </summary>
        /// <param name="generation">The already bound generation.</param>
        /// <param name="nodeManager">The manager emitting through that generation.</param>
        /// <returns>Whether the manager is authorized by the bound identity.</returns>
        private static bool IsBoundSource(NodeManagerGeneration generation, IAsyncNodeManager nodeManager)
        {
            return generation.Represents(nodeManager) ||
                ReferenceEquals(generation.NodeManager, nodeManager);
        }

        /// <summary>
        /// Accepts the published binding or an exact legacy owner outside all managed routes.
        /// </summary>
        private bool IsCurrentOrLegacyBoundSource(
            NodeManagerGeneration generation,
            IAsyncNodeManager nodeManager)
        {
            if (!IsBoundSource(generation, nodeManager))
            {
                return false;
            }
            NodeManagerRoutingTable.RoutingSnapshot routing = m_nodeManagers.Revision;
            if (routing.TryGetSourceGeneration(nodeManager, out NodeManagerGeneration? current) &&
                ReferenceEquals(generation, current))
            {
                return true;
            }
            if (routing.ContainsVisibleGenerationOwner(generation))
            {
                return true;
            }
            return ReferenceEquals(generation.NodeManager, nodeManager) &&
                ReferenceEquals(generation.Slot.Current, generation) &&
                !routing.ContainsSourceResource(nodeManager);
        }

        /// <summary>
        /// Admits an item source through its exact generation without consulting execution-context state.
        /// </summary>
        /// <param name="server">The server owning the generation.</param>
        /// <param name="nodeManager">The source node manager.</param>
        /// <param name="generationReference">The non-owning source generation identity, when known.</param>
        /// <param name="emission">The admission owned by the caller until delivery completes.</param>
        /// <returns>Whether the source accepted the operation.</returns>
        internal static bool TryCaptureItemEmission(
            IServerInternal server,
            IAsyncNodeManager? nodeManager,
            NodeManagerGenerationReference? generationReference,
            out SourceEmissionAdmission? emission)
        {
            emission = null;
            if (nodeManager is null)
            {
                return false;
            }
            if (IsUnboundStagingSource(server, nodeManager, generationReference))
            {
                return false;
            }
            if (server.TryGetSourceGenerationRouting() is not { EventSources: { } eventSources })
            {
                return true;
            }

            return eventSources.TryEnterSourceEmission(nodeManager, generationReference, false, out emission);
        }

        /// <summary>
        /// Enters the source generation gate for one notification emission.
        /// </summary>
        /// <param name="server">The server internal.</param>
        /// <param name="nodeManager">The source node manager.</param>
        /// <param name="emission">The generation gate admission, when admitted.</param>
        /// <param name="generationReference">The exact bound generation for an item emission, if known.</param>
        /// <param name="isGlobalServerEventSink">
        /// Whether this is the Server object's event callback, which receives events from every node manager.
        /// </param>
        /// <param name="context">The explicit event propagation context, when present.</param>
        /// <returns><c>true</c> when the generation accepted the emission.</returns>
        internal static bool TryCaptureSourceEmission(
            IServerInternal server,
            IAsyncNodeManager? nodeManager,
            out SourceEmissionAdmission? emission,
            NodeManagerGenerationReference? generationReference = null,
            bool isGlobalServerEventSink = false,
            ISystemContext? context = null)
        {
            emission = null;
            if (nodeManager is null)
            {
                return false;
            }
            if (IsUnboundStagingSource(server, nodeManager, generationReference))
            {
                return false;
            }
            if (server.TryGetSourceGenerationRouting() is not { EventSources: { } eventSources })
            {
                return true;
            }

            SourceEmissionOrigin? origin = context switch
            {
                ServerSystemContext serverContext => serverContext.SourceEmissionOrigin,
                SourceEmissionContext sourceContext => sourceContext.Origin,
                _ => null
            };
            if (origin is not null)
            {
                return origin.TryCapture(
                    eventSources, nodeManager, generationReference, isGlobalServerEventSink, out emission);
            }

            return eventSources.TryEnterSourceEmission(nodeManager, generationReference, true, out emission);
        }

        private static bool IsUnboundStagingSource(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeManagerGenerationReference? reference)
        {
            return reference is null &&
                nodeManager is AsyncCustomNodeManager raw && ReferenceEquals(raw.Server, server) &&
                server is ChangePreparer.StagingServer staging &&
                (staging.IsStaging || staging.IsDetached);
        }

        /// <summary>
        /// Checks that a forwarded source still belongs to the exact visible facade.
        /// </summary>
        internal bool TryGetVisibleForwardingFacade(
            NodeManagerGeneration source,
            out NodeManagerGeneration? facade)
        {
            facade = null;
            return source.ForwardingFacade is { } reference &&
                reference.TryGetGeneration(out facade) &&
                facade is not null &&
                m_nodeManagers.Revision.ContainsVisibleGenerationOwner(facade);
        }

        /// <summary>
        /// Admits creation of a custom source while its generation remains live.
        /// </summary>
        /// <param name="server">The server internal.</param>
        /// <param name="nodeManager">The source node manager.</param>
        /// <param name="admission">The generation lease, or null when no master gate applies.</param>
        /// <returns><c>true</c> when creation was admitted.</returns>
        internal static bool TryBeginCustomSourceCreation(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            out SourceEmissionAdmission? admission)
        {
            admission = null;
            if (server.TryGetSourceGenerationRouting() is not { EventSources: { } eventSources })
            {
                return true;
            }

            return eventSources.TryEnterSourceEmission(nodeManager, null, false, out admission);
        }

        /// <summary>
        /// Selects and admits one exact source generation for items, events and custom source creation.
        /// Bound sources retain their identity; only unbound sources resolve through the current routing image.
        /// </summary>
        private bool TryEnterSourceEmission(
            IAsyncNodeManager nodeManager,
            NodeManagerGenerationReference? reference,
            bool trackReadinessEvents,
            out SourceEmissionAdmission? emission)
        {
            emission = null;
            NodeManagerGeneration? generation;
            if (reference is not null)
            {
                if (!reference.TryGetGeneration(out generation) || generation is null)
                {
                    return false;
                }
                if (generation.ForwardingFacade is not null)
                {
                    if (!ReferenceEquals(generation.NodeManager, nodeManager) ||
                        !TryGetVisibleForwardingFacade(generation, out generation))
                    {
                        return false;
                    }
                }
                else if (!IsCurrentOrLegacyBoundSource(generation, nodeManager))
                {
                    return false;
                }
            }
            else if (!m_nodeManagers.Revision.TryGetSourceGeneration(nodeManager, out generation))
            {
                return false;
            }
            if (!generation!.Gate.TryEnter(out int slot))
            {
                return false;
            }
            emission = new SourceEmissionAdmission(this, generation, slot, trackReadinessEvents);
            return true;
        }

        /// <summary>
        /// Owns one source-emission generation gate admission without allocating a dispatch lease.
        /// This value has single-owner semantics and must be disposed exactly once.
        /// </summary>
        internal readonly struct SourceEmissionAdmission : IDisposable
        {
            /// <summary>
            /// Initializes an admitted source emission.
            /// </summary>
            internal SourceEmissionAdmission(
                NodeManagerEventSources owner,
                NodeManagerGeneration generation,
                int slot,
                bool trackReadinessEvents = true)
            {
                m_owner = owner;
                Generation = generation;
                m_slot = slot;
                if (trackReadinessEvents)
                {
                    ReadinessEventId = generation.IsDeferringEvents ? NextReadinessEventId() : 0;
                    m_tracksReadiness = generation.CaptureSourceEmission(
                        ReadinessEventId, out bool readinessPending);
                    ReadinessPending = readinessPending;
                }
                else
                {
                    ReadinessEventId = 0;
                    m_tracksReadiness = false;
                    ReadinessPending = generation.ReadinessPending;
                }
            }

            /// <summary>
            /// Initializes a child admission propagated from an existing source event.
            /// </summary>
            internal SourceEmissionAdmission(
                NodeManagerEventSources owner,
                NodeManagerGeneration generation,
                int slot,
                long readinessEventId,
                bool readinessPending,
                bool tracksReadiness)
            {
                m_owner = owner;
                Generation = generation;
                m_slot = slot;
                ReadinessEventId = readinessEventId == 0 &&
                    (tracksReadiness || generation.IsDeferringEvents)
                        ? NextReadinessEventId()
                        : readinessEventId;
                bool tracksGeneration = generation.CaptureSourceEmission(
                    ReadinessEventId, out bool generationReadinessPending);
                if (tracksReadiness && !tracksGeneration)
                {
                    generation.TrackSourceEmission(ReadinessEventId);
                }
                ReadinessPending = readinessPending || generationReadinessPending;
                m_tracksReadiness = tracksReadiness || tracksGeneration;
            }

            /// <summary>
            /// Gets the exact generation admitted by the source emission.
            /// </summary>
            internal NodeManagerGeneration Generation { get; }

            /// <summary>
            /// Gets whether the generation was still initializing when the emission was admitted.
            /// Delivery happens later, so the state is captured here and not re-read.
            /// </summary>
            internal bool ReadinessPending { get; }

            /// <summary>
            /// Gets the identity shared by every delivery propagated from this event.
            /// </summary>
            internal long ReadinessEventId { get; }

            /// <summary>
            /// Creates an identity used only while a generation retains readiness-time events.
            /// </summary>
            /// <returns>A unique source-event identity.</returns>
            internal static long NextReadinessEventId()
            {
                return Interlocked.Increment(ref s_nextReadinessEventId);
            }

            /// <summary>
            /// Transfers this single-owned admission to an explicitly propagated event origin.
            /// </summary>
            /// <returns>The new owner; the original admission must not be disposed afterward.</returns>
            internal SourceEmissionOrigin TransferToOrigin()
            {
                return new SourceEmissionOrigin(
                    m_owner, Generation, m_slot, ReadinessEventId, ReadinessPending, m_tracksReadiness);
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                if (m_tracksReadiness)
                {
                    Generation.ReleaseSourceEmission(ReadinessEventId);
                }
                Generation.Gate.Exit(m_slot);
            }

            /// <summary>The process-wide event identity sequence.</summary>
            private static long s_nextReadinessEventId;

            private readonly NodeManagerEventSources m_owner;
            private readonly int m_slot;
            private readonly bool m_tracksReadiness;
        }

        /// <summary>
        /// Owns a source callback's admission and revokes new fan-out when that callback finishes.
        /// </summary>
        internal sealed class SourceEmissionOrigin : IDisposable
        {
            /// <summary>
            /// Takes ownership of one already admitted striped gate slot.
            /// </summary>
            /// <param name="owner">The routing owner that admitted the source.</param>
            /// <param name="generation">The exact source generation.</param>
            /// <param name="slot">The admitted counter slot transferred by the caller.</param>
            /// <param name="readinessEventId">The source event identity.</param>
            /// <param name="readinessPending">Whether readiness was pending at source admission.</param>
            /// <param name="tracksReadiness">Whether this origin owns a readiness-drain admission.</param>
            internal SourceEmissionOrigin(
                NodeManagerEventSources owner,
                NodeManagerGeneration generation,
                int slot,
                long readinessEventId,
                bool readinessPending,
                bool tracksReadiness)
            {
                m_owner = owner;
                m_generation = generation;
                m_lease = new GenerationGate.Lease(generation.Gate, slot);
                m_readinessEventId = readinessEventId;
                m_readinessPending = readinessPending;
                m_tracksReadiness = tracksReadiness;
            }

            /// <summary>
            /// Gets whether the originating callback still accepts child emissions.
            /// </summary>
            internal bool IsActive => (Volatile.Read(ref m_captureState) & ClosedMask) == 0;

            /// <summary>
            /// Admits one refresh target without retaining a request context or an ambient source.
            /// </summary>
            /// <param name="item">The original target item.</param>
            /// <param name="emission">The child admission owned by the queue call.</param>
            /// <returns>Whether this source still admits the target.</returns>
            internal bool TryCaptureForItem(IEventMonitoredItem item, out SourceEmissionAdmission? emission)
            {
                emission = null;
                if (!TryEnterCapture())
                {
                    return false;
                }
                try
                {
                    NodeManagerEventSources? owner = Volatile.Read(ref m_owner);
                    IAsyncNodeManager? nodeManager = item.NodeManager;
                    return owner is not null &&
                        nodeManager is not null &&
                        TryCaptureCore(
                            owner, nodeManager, MonitoredItemBinding.Find(item)?.Generation,
                            item.MonitoringAllEvents, out emission);
                }
                finally
                {
                    ExitCapture();
                }
            }

            /// <summary>
            /// Copies event provenance without mutating the producer's shared context.
            /// </summary>
            /// <param name="context">The original event context.</param>
            /// <returns>A context carrying this revocable origin.</returns>
            internal ISystemContext CreateContext(ISystemContext context)
            {
                if (context is ServerSystemContext serverContext)
                {
                    ServerSystemContext copy = serverContext.Copy();
                    copy.SourceEmissionOrigin = this;
                    return copy;
                }
                return new SourceEmissionContext(context, this);
            }

            /// <summary>
            /// Gives a fan-out consumer its own gate slot only while this origin is active.
            /// </summary>
            /// <param name="owner">The receiving server's routing owner.</param>
            /// <param name="nodeManager">The receiving notifier's manager.</param>
            /// <param name="reference">The notifier's exact generation, when bound.</param>
            /// <param name="globalSink">Whether this notifier receives all server events.</param>
            /// <param name="emission">The child admission owned by the consumer.</param>
            /// <returns>Whether this origin admitted the consumer.</returns>
            internal bool TryCapture(
                NodeManagerEventSources owner,
                IAsyncNodeManager nodeManager,
                NodeManagerGenerationReference? reference,
                bool globalSink,
                out SourceEmissionAdmission? emission)
            {
                emission = null;
                if (!TryEnterCapture())
                {
                    return false;
                }
                try
                {
                    return TryCaptureCore(owner, nodeManager, reference, globalSink, out emission);
                }
                finally
                {
                    ExitCapture();
                }
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                while (true)
                {
                    int state = Volatile.Read(ref m_captureState);
                    if ((state & ClosedMask) != 0)
                    {
                        return;
                    }
                    if (Interlocked.CompareExchange(ref m_captureState, state | ClosedMask, state) == state)
                    {
                        ExitCapture();
                        return;
                    }
                }
            }

            /// <summary>
            /// Validates and registers a child while the caller owns a capture claim.
            /// </summary>
            private bool TryCaptureCore(
                NodeManagerEventSources owner,
                IAsyncNodeManager nodeManager,
                NodeManagerGenerationReference? reference,
                bool globalSink,
                out SourceEmissionAdmission? emission)
            {
                emission = null;
                NodeManagerGeneration? generation = Volatile.Read(ref m_generation);
                if (generation is null ||
                    !ReferenceEquals(Volatile.Read(ref m_owner), owner) ||
                    (!globalSink &&
                        (!IsBoundSource(generation, nodeManager) ||
                            (reference is not null &&
                                (!reference.TryGetGeneration(out NodeManagerGeneration? bound) ||
                                    bound is null ||
                                    !MatchesBoundGeneration(bound, generation, nodeManager))))) ||
                    !m_lease.TryFork(out int slot))
                {
                    return false;
                }
                try
                {
                    emission = new SourceEmissionAdmission(
                        owner, generation, slot, m_readinessEventId, m_readinessPending, m_tracksReadiness);
                    return true;
                }
                catch
                {
                    generation.Gate.Exit(slot);
                    throw;
                }
            }

            private static bool MatchesBoundGeneration(
                NodeManagerGeneration bound,
                NodeManagerGeneration origin,
                IAsyncNodeManager source)
            {
                return ReferenceEquals(bound, origin) ||
                    (ReferenceEquals(bound.NodeManager, source) &&
                        ReferenceEquals(bound.ForwardingFacade, origin.Reference));
            }

            /// <summary>
            /// Retains the parent admission while a child is validated and registered.
            /// </summary>
            /// <exception cref="InvalidOperationException">
            /// The number of simultaneous source-emission capture claims has reached <see cref="int.MaxValue"/>.
            /// </exception>
            private bool TryEnterCapture()
            {
                while (true)
                {
                    int state = Volatile.Read(ref m_captureState);
                    if ((state & ClosedMask) != 0)
                    {
                        return false;
                    }
                    if (state == int.MaxValue)
                    {
                        throw new InvalidOperationException("Too many concurrent source emission captures.");
                    }
                    if (Interlocked.CompareExchange(ref m_captureState, state + 1, state) == state)
                    {
                        return true;
                    }
                }
            }

            /// <summary>
            /// Releases one capture or the origin's own claim after admission has closed.
            /// </summary>
            private void ExitCapture()
            {
                if (Interlocked.Decrement(ref m_captureState) != ClosedMask)
                {
                    return;
                }
                NodeManagerGeneration? generation = Interlocked.Exchange(ref m_generation, null);
                try
                {
                    if (m_tracksReadiness && generation is not null)
                    {
                        generation.ReleaseSourceEmission(m_readinessEventId);
                    }
                }
                finally
                {
                    m_lease.Dispose();
                    Volatile.Write(ref m_owner, null);
                }
            }

            /// <summary>The high bit closes capture admission; the remaining bits count active owners.</summary>
            private const int ClosedMask = int.MinValue;

            /// <summary>The routing owner, released when the source callback finishes.</summary>
            private NodeManagerEventSources? m_owner;

            /// <summary>The exact source, released when the source callback finishes.</summary>
            private NodeManagerGeneration? m_generation;

            /// <summary>The existing generation gate admission, not a separate retention counter.</summary>
            private readonly GenerationGate.Lease m_lease;

            /// <summary>The unique source-event identity inherited by child emissions.</summary>
            private readonly long m_readinessEventId;

            /// <summary>Whether the source event was admitted while readiness was pending.</summary>
            private readonly bool m_readinessPending;

            /// <summary>Whether this origin owns one readiness-drain admission.</summary>
            private readonly bool m_tracksReadiness;

            /// <summary>The origin's own admission and any in-progress capture transitions.</summary>
            private int m_captureState = 1;
        }

        /// <summary>
        /// Carries explicit provenance for event producers supplying a non-server system context.
        /// </summary>
        /// <param name="context">The original context whose values remain authoritative.</param>
        /// <param name="origin">The revocable source admission.</param>
        private sealed class SourceEmissionContext(ISystemContext context, SourceEmissionOrigin origin) : ISystemContext
        {
            /// <summary>
            /// Gets the explicit event origin.
            /// </summary>
            internal SourceEmissionOrigin Origin { get; } = origin;

            /// <inheritdoc/>
            public object? SystemHandle => context.SystemHandle;

            /// <inheritdoc/>
            public string? UserId => context.UserId;

            /// <inheritdoc/>
            public ArrayOf<string> PreferredLocales => context.PreferredLocales;

            /// <inheritdoc/>
            public string? AuditEntryId => context.AuditEntryId;

            /// <inheritdoc/>
            public NamespaceTable NamespaceUris => context.NamespaceUris;

            /// <inheritdoc/>
            public StringTable ServerUris => context.ServerUris;

            /// <inheritdoc/>
            public ITypeTable TypeTable => context.TypeTable;

            /// <inheritdoc/>
            public IEncodeableFactory EncodeableFactory => context.EncodeableFactory;

            /// <inheritdoc/>
            public INodeIdFactory? NodeIdFactory => context.NodeIdFactory;

            /// <inheritdoc/>
            public NodeStateFactory NodeStateFactory => context.NodeStateFactory;

            /// <inheritdoc/>
            public ITelemetryContext Telemetry => context.Telemetry;
        }

        private readonly NodeManagerRoutingTable m_nodeManagers;
        private readonly Lock m_retiringEventGenerationsLock = new();
        private NodeManagerGeneration[] m_retiringEventGenerations = [];
        private volatile Action? m_retiredGenerationDrainObserver;
    }
}
