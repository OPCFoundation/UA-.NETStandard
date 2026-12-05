// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Removes the external references a destroyed node manager contributed to other node managers.
    /// </summary>
    /// <remarks>
    /// Cleanup is prepared against one serving image under a routing reservation, without invoking
    /// observers, and completed after the owner is withdrawn. A cleanup that could not complete is retained
    /// until its retired manager is reclaimed, so a retry replays exactly the same edits. The collaborator
    /// resolves handles through service dispatch and waits on the master's address-space mutation semaphore,
    /// but holds no other lifecycle state.
    /// </remarks>
    internal sealed class NodeManagerReferenceCleanup
    {
        /// <summary>
        /// Creates the cleanup collaborator.
        /// </summary>
        /// <param name="server">The hosting server.</param>
        /// <param name="nodeManagers">The routing table owned by the master.</param>
        /// <param name="serviceDispatch">The dispatcher that resolves node handles.</param>
        /// <param name="dynamicMutationSemaphore">The master's address-space mutation semaphore.</param>
        public NodeManagerReferenceCleanup(
            IServerInternal server,
            NodeManagerRoutingTable nodeManagers,
            NodeManagerServiceDispatcher serviceDispatch,
            SemaphoreSlim dynamicMutationSemaphore)
        {
            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_nodeManagers = nodeManagers ?? throw new ArgumentNullException(nameof(nodeManagers));
            m_serviceDispatch = serviceDispatch ?? throw new ArgumentNullException(nameof(serviceDispatch));
            m_dynamicMutationSemaphore = dynamicMutationSemaphore ??
                throw new ArgumentNullException(nameof(dynamicMutationSemaphore));
        }

        /// <summary>
        /// Removes the external references of a destroyed, detached node manager.
        /// </summary>
        /// <param name="nodeManager">The destroyed node manager.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="nodeManager"/> is <c>null</c>.</exception>
        public async ValueTask RemoveDestroyedExternalReferencesAsync(
            IAsyncNodeManager nodeManager,
            CancellationToken ct)
        {
            if (nodeManager is null)
            {
                throw new ArgumentNullException(nameof(nodeManager));
            }

            // Reclamation exclusively owns this detached manager's removed-reference list.
            // Reference callbacks may publish dependencies, so no publication semaphore may be held.
            IAsyncNodeManager resourceOwner = MasterNodeManager.GetReferenceOwnerIdentity(nodeManager);
            List<LocalReference> referencesToRemove = resourceOwner switch
            {
                AsyncCustomNodeManager asyncCustomNodeManager =>
                    asyncCustomNodeManager.GetRemovedExternalReferences(),
                _ => []
            };
            if (!m_destroyedReferenceCleanup.TryGetValue(nodeManager, out DestroyedReferenceCleanupPlan? cleanup))
            {
                if (m_inheritedReferenceCleanup.TryGetValue(
                    nodeManager, out Dictionary<(NodeId, NodeId, bool, NodeId), LocalReference>? inherited))
                {
                    foreach (LocalReference reference in referencesToRemove)
                    {
                        inherited[(reference.SourceId, reference.ReferenceTypeId,
                            reference.IsInverse, reference.TargetId)] = reference;
                    }
                    referencesToRemove = [.. inherited.Values];
                }
                // Publication already reconciled these exact contributions. Replaying their removal could erase a
                // replacement's same-identifier reference or invalidate an independent transaction's preparation.
                ChangePreparer.GetServer(nodeManager)?.ExcludePreparedReferences(referencesToRemove);
                if (referencesToRemove.Count > 0)
                {
                    cleanup = await PrepareDestroyedReferenceCleanupAsync(referencesToRemove, ct).ConfigureAwait(false);
                    m_destroyedReferenceCleanup.Add(nodeManager, cleanup);
                }
            }
            if (cleanup is not null)
            {
                await cleanup.CompleteAsync(ct).ConfigureAwait(false);
                m_destroyedReferenceCleanup.Remove(nodeManager);
                cleanup.Dispose();
            }
            m_inheritedReferenceCleanup.Remove(nodeManager);
            if (resourceOwner is AsyncCustomNodeManager asyncManagerToClear)
            {
                asyncManagerToClear.ClearRemovedExternalReferences();
            }
            ChangePreparer.GetServer(nodeManager)?.ReleaseCapturedReferences();
        }

        /// <summary>
        /// Prepares reciprocal destruction edits against one serving image without invoking observers.
        /// </summary>
        private async ValueTask<DestroyedReferenceCleanupPlan> PrepareDestroyedReferenceCleanupAsync(
            List<LocalReference> references,
            CancellationToken cancellationToken)
        {
            Task ready = Task.CompletedTask;
            while (true)
            {
                await ready.WaitAsync(cancellationToken).ConfigureAwait(false);
                await m_dynamicMutationSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                m_dynamicMutationSemaphore.Release();
                (DestroyedReferenceCleanupPlan? plan, ready) = await TryPrepareDestroyedReferenceCleanupAsync(
                    references, cancellationToken).ConfigureAwait(false);
                if (plan is not null)
                {
                    return plan;
                }
            }
        }

        /// <summary>
        /// Releases all pinned owners and prepared state before a contended cleanup waits or retries.
        /// </summary>
        private async ValueTask<(DestroyedReferenceCleanupPlan? Plan, Task Ready)>
            TryPrepareDestroyedReferenceCleanupAsync(
                List<LocalReference> references,
                CancellationToken cancellationToken)
        {
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.DeleteReferences, RequestLifetime.None);
            context.PinRouting(m_nodeManagers);
            NodeManagerRoutingTable.RoutingSnapshot view = context.RoutingSnapshot!;
            var targets = new Dictionary<NodeId, IAsyncNodeManager?>();
            var sources = new Dictionary<NodeId, (NodeHandle? Handle, IAsyncNodeManager? Owner)>();
            var removals = new Dictionary<NodeState, List<IReference>>(RefEqualityComparer.Default);
            var updates = new List<NodeState.ReferenceUpdate>();
            var owners = new HashSet<IAsyncNodeManager>(RefEqualityComparer.Default);
            var admissions = new List<(GenerationGate Gate, int Slot)>();
            var external = new List<(IAsyncNodeManager Owner, NodeHandle Handle, LocalReference Reference)>();
            var inherited = new List<(IAsyncNodeManager Owner, LocalReference Reference)>();
            bool transferred = false;
            bool mutationHeld = false;
            try
            {
                foreach (LocalReference reference in references)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!targets.TryGetValue(reference.TargetId, out IAsyncNodeManager? targetOwner))
                    {
                        (NodeHandle? target, targetOwner) = await m_serviceDispatch.GetManagerHandleAsync(
                            context, reference.TargetId, cancellationToken).ConfigureAwait(false);
                        bool serving = false;
                        if (target is not null && targetOwner is not null)
                        {
                            GenerationGate gate = view.GetGeneration(targetOwner).Gate;
                            if (!gate.TryEnter(out int slot))
                            {
                                return (null, m_nodeManagers.GetPublicationChange(view));
                            }
                            try
                            {
                                serving = await targetOwner.GetNodeMetadataAsync(
                                    context, target, BrowseResultMask.None, cancellationToken)
                                    .ConfigureAwait(false) is not null;
                            }
                            finally
                            {
                                gate.Exit(slot);
                            }
                        }
                        if (!serving)
                        {
                            targetOwner = null;
                        }
                        targets.Add(reference.TargetId, targetOwner);
                    }
                    if (!sources.TryGetValue(reference.SourceId, out var source))
                    {
                        (NodeHandle? candidateHandle, IAsyncNodeManager? candidateOwner) =
                            await m_serviceDispatch.GetManagerHandleAsync(
                                context, reference.SourceId, cancellationToken).ConfigureAwait(false);
                        if (candidateHandle is null || candidateOwner is null ||
                            ReferenceEquals(candidateOwner, targetOwner))
                        {
                            continue;
                        }
                        if (owners.Add(candidateOwner))
                        {
                            GenerationGate gate = view.GetGeneration(candidateOwner).Gate;
                            int slot = -1;
                            try
                            {
                                if (!gate.TryEnter(out slot))
                                {
                                    return (null, m_nodeManagers.GetPublicationChange(view));
                                }
                                admissions.Add((gate, slot));
                                slot = -1;
                            }
                            finally
                            {
                                if (slot >= 0)
                                {
                                    gate.Exit(slot);
                                }
                            }
                        }
                        source = await candidateOwner.GetNodeMetadataAsync(
                            context, candidateHandle, BrowseResultMask.None, cancellationToken)
                            .ConfigureAwait(false) is null
                            ? (null, null)
                            : (candidateHandle, candidateOwner);
                        sources.Add(reference.SourceId, source);
                    }
                    var (handle, owner) = source;
                    if (handle is null || owner is null || ReferenceEquals(owner, targetOwner))
                    {
                        continue;
                    }
                    if (targetOwner is not null)
                    {
                        inherited.Add((targetOwner, reference));
                        continue;
                    }
                    if (UsesDirectReferenceStorage(owner) &&
                        handle is { Validated: true, Node: { } node })
                    {
                        if (!removals.TryGetValue(node, out List<IReference>? pending))
                        {
                            removals.Add(node, pending = []);
                        }
                        pending.Add(new NodeStateReference(
                            reference.ReferenceTypeId, reference.IsInverse, reference.TargetId));
                    }
                    else
                    {
                        external.Add((owner, handle, reference));
                    }
                }
                if (removals.Count != 0 || external.Count != 0 || inherited.Count != 0)
                {
                    if (!await m_dynamicMutationSemaphore.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                    {
                        return (null, Task.CompletedTask);
                    }
                    mutationHeld = true;
                    using NodeManagerRoutingTable.PreparedRoutes reservation = m_nodeManagers.PrepareBatch(
                        [], [], static _ => [], m_server.TypeTree, view.Factory);
                    if (!reservation.TryReserve(out Task ready))
                    {
                        return (null, ready);
                    }
                    if (!ReferenceEquals(view, m_nodeManagers.Revision))
                    {
                        return (null, Task.CompletedTask);
                    }
                    foreach (KeyValuePair<NodeState, List<IReference>> removal in removals)
                    {
                        updates.Add(removal.Key.PrepareReferences([], [.. removal.Value]));
                    }
                    foreach (NodeState.ReferenceUpdate update in updates)
                    {
                        update.Reserve();
                    }
                    foreach (NodeState.ReferenceUpdate update in updates)
                    {
                        update.Remove();
                        update.Complete();
                    }
                    foreach (NodeState.ReferenceUpdate update in updates)
                    {
                        update.Dispose();
                    }
                    foreach ((IAsyncNodeManager owner, LocalReference reference) in inherited)
                    {
                        Dictionary<(NodeId, NodeId, bool, NodeId), LocalReference> pending =
                            m_inheritedReferenceCleanup.GetValue(owner, static _ => []);
                        pending[(reference.SourceId, reference.ReferenceTypeId,
                            reference.IsInverse, reference.TargetId)] = reference;
                    }
                }
                var plan = new DestroyedReferenceCleanupPlan(updates, admissions, external);
                transferred = true;
                return (plan, Task.CompletedTask);
            }
            finally
            {
                foreach (NodeState.ReferenceUpdate update in updates)
                {
                    update.Dispose();
                }
                if (mutationHeld)
                {
                    m_dynamicMutationSemaphore.Release();
                }
                if (!transferred)
                {
                    foreach ((GenerationGate gate, int slot) in admissions)
                    {
                        gate.Exit(slot);
                    }
                }
            }
        }

        /// <summary>
        /// Identifies built-in storage edits without bypassing a manager's deletion override.
        /// </summary>
        private static bool UsesDirectReferenceStorage(IAsyncNodeManager owner)
        {
            if (owner is AsyncCustomNodeManager asynchronous)
            {
                return UsesDirectReferenceStorage(asynchronous);
            }
            return false;
        }

        /// <summary>
        /// Uses direct edits only when the base implementation is not overridden.
        /// </summary>
        private static bool UsesDirectReferenceStorage(AsyncCustomNodeManager owner)
        {
            return owner.GetType() == typeof(AsyncCustomNodeManager);
        }

        /// <summary>
        /// Retains only unfinished callbacks and their exact owner admissions after reference storage changes.
        /// </summary>
        /// <param name="updates">The applied node-owned reference edits.</param>
        /// <param name="admissions">The owner admissions retained until callbacks finish.</param>
        /// <param name="external">The legacy external-owner removals.</param>
        private sealed class DestroyedReferenceCleanupPlan(
            List<NodeState.ReferenceUpdate> updates,
            List<(GenerationGate Gate, int Slot)> admissions,
            List<(IAsyncNodeManager Owner, NodeHandle Handle, LocalReference Reference)> external) : IDisposable
        {
            /// <summary>
            /// Notifies in-memory observers and completes legacy external-owner deletion outside publication.
            /// </summary>
            public async ValueTask CompleteAsync(CancellationToken cancellationToken)
            {
                var failures = new List<Exception>();
                foreach (NodeState.ReferenceUpdate update in updates)
                {
                    update.Notify(failures.Add);
                }
                if (failures.Count != 0)
                {
                    throw new AggregateException("Reciprocal reference observers remain pending.", failures);
                }
                while (m_nextExternal < external.Count)
                {
                    var (owner, handle, reference) = external[m_nextExternal];
                    ServiceResult result = await owner.DeleteReferenceAsync(
                        handle, reference.ReferenceTypeId, reference.IsInverse, reference.TargetId,
                        false, cancellationToken).ConfigureAwait(false);
                    if (ServiceResult.IsBad(result))
                    {
                        throw new ServiceResultException(result);
                    }
                    m_nextExternal++;
                }
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref m_disposed, 1) != 0)
                {
                    return;
                }
                foreach ((GenerationGate gate, int slot) in admissions)
                {
                    gate.Exit(slot);
                }
            }

            /// <summary>Records completed external callbacks so a later retry does not repeat them.</summary>
            private int m_nextExternal;

            /// <summary>Prevents an admission from being released more than once.</summary>
            private int m_disposed;
        }

        /// <summary>Retains failed destruction cleanup until its owning retired manager is reclaimed.</summary>
        private readonly ConditionalWeakTable<IAsyncNodeManager, DestroyedReferenceCleanupPlan>
            m_destroyedReferenceCleanup = new();

        /// <summary>
        /// Transfers deduplicated cleanup obligations under serving-image reservation, consumed after owner withdrawal.
        /// </summary>
        private readonly ConditionalWeakTable<
            IAsyncNodeManager,
            Dictionary<(NodeId, NodeId, bool, NodeId), LocalReference>> m_inheritedReferenceCleanup = new();

        private readonly IServerInternal m_server;
        private readonly NodeManagerRoutingTable m_nodeManagers;
        private readonly NodeManagerServiceDispatcher m_serviceDispatch;
        private readonly SemaphoreSlim m_dynamicMutationSemaphore;
    }
}
