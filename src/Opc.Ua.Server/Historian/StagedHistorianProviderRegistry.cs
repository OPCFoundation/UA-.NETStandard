// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server.Historian.InMemory;

namespace Opc.Ua.Server.Historian
{
    /// <summary>
    /// Stages candidate historian registrations and retains serving bindings during replacement readiness.
    /// </summary>
    internal sealed class StagedHistorianProviderRegistry :
        IHistorianProviderOwnershipRegistry, IHistorianNodeBindingRegistry, IHistorianNodeReplacementRegistry, IDisposable
    {
        /// <summary>
        /// Creates a candidate registry layered over the current serving registry.
        /// </summary>
        /// <param name="namespaceTable">The candidate namespace table.</param>
        /// <param name="servingRegistry">The canonical server registry.</param>
        /// <param name="owner">The candidate identity that owns the buffered registrations.</param>
        internal StagedHistorianProviderRegistry(
            NamespaceTable namespaceTable,
            IHistorianProviderRegistry servingRegistry,
            object owner)
        {
            m_namespaceTable = namespaceTable ?? throw new ArgumentNullException(nameof(namespaceTable));
            m_candidateRegistry = new HistorianProviderRegistry(
                m_namespaceTable);
            m_servingRegistry = servingRegistry ?? throw new ArgumentNullException(nameof(servingRegistry));
            m_owner = owner ?? throw new ArgumentNullException(nameof(owner));
        }

        /// <summary>
        /// Gets whether this candidate has any local registration.
        /// </summary>
        internal bool HasRegistrations => m_candidateRegistry.CaptureRegistrations().Length != 0;

        /// <summary>
        /// Gets whether preparation declared new bindings rather than retaining existing serving bindings.
        /// </summary>
        internal bool RequiresReadiness
        {
            get
            {
                lock (m_lock)
                {
                    foreach (HistorianProviderRegistration registration in m_candidateRegistry.CaptureRegistrations())
                    {
                        if (!IsRetainedRegistration(registration))
                        {
                            return true;
                        }
                    }
                    return false;
                }
            }
        }

        /// <summary>
        /// Gets whether the serving registry can atomically publish and remove candidate-owned bindings.
        /// </summary>
        internal bool SupportsOwnedRegistrations =>
            m_servingRegistry is IHistorianOwnedProviderRegistry;

        /// <inheritdoc/>
        public void RegisterForNode(NodeId nodeId, IHistorianProvider provider)
        {
            RegisterForNode(nodeId, provider, ownsProvider: true);
        }

        /// <inheritdoc/>
        public void RegisterForNode(NodeId nodeId, IHistorianProvider provider, bool ownsProvider)
        {
            lock (m_lock)
            {
                EnsureMutable();
                EnsureOwnerSupportForMutation();
                RemoveRetainedNodeBinding(nodeId);
                m_candidateRegistry.RegisterForNode(
                    nodeId, provider, ownsProvider && OwnsProviderForCandidate(provider), rejectDuplicate: !m_published);
                UpdateServingRegistrations();
            }
        }

        /// <inheritdoc/>
        public void RegisterForNamespace(string namespaceUri, IHistorianProvider provider)
        {
            lock (m_lock)
            {
                EnsureMutable();
                EnsureOwnerSupportForMutation();
                RemoveRetainedNamespaceBinding(namespaceUri);
                m_candidateRegistry.RegisterForNamespace(
                    namespaceUri, provider, OwnsProviderForCandidate(provider), rejectDuplicate: true);
                UpdateServingRegistrations();
            }
        }

        /// <inheritdoc/>
        public void RegisterDefault(IHistorianProvider provider)
        {
            lock (m_lock)
            {
                EnsureMutable();
                EnsureOwnerSupportForMutation();
                RemoveRetainedDefaultBinding();
                m_candidateRegistry.RegisterDefault(
                    provider, OwnsProviderForCandidate(provider), rejectDuplicate: true);
                UpdateServingRegistrations();
            }
        }

        /// <inheritdoc/>
        public bool TryRegisterForNode(NodeId nodeId, IHistorianProvider provider, out IDisposable? binding)
        {
            return TryRegisterForNode(nodeId, null, provider, out binding);
        }

        /// <inheritdoc/>
        public bool TryRegisterForNode(NodeState node, IHistorianProvider provider, out IDisposable? binding)
        {
            if (node == null)
            {
                throw new ArgumentNullException(nameof(node));
            }
            return TryRegisterForNode(node.NodeId, node, provider, out binding);
        }

        /// <inheritdoc/>
        IHistorianNodeReplacement IHistorianNodeReplacementRegistry.BeginNodeReplacement(
            BaseVariableState node,
            IHistorianProvider provider)
        {
            if (node == null)
            {
                throw new ArgumentNullException(nameof(node));
            }
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }
            lock (m_lock)
            {
                EnsureMutable();
                EnsureOwnerSupportForMutation();
                IHistorianNodeReplacement replacement =
                    m_candidateRegistry.BeginNodeReplacement(node, provider, OwnsProviderForCandidate(provider));
                return new StagedNodeReplacement(this, replacement);
            }
        }

        /// <inheritdoc/>
        public bool UnregisterForNode(NodeId nodeId)
        {
            lock (m_lock)
            {
                EnsureMutable(allowRetired: true);
                EnsureOwnerSupportForMutation();
                bool removed = m_candidateRegistry.UnregisterForNode(nodeId);
                m_retainedNodeIds.Remove(nodeId);
                RefreshServingRegistrations();
                return removed;
            }
        }

        /// <inheritdoc/>
        public bool UnregisterForNamespace(string namespaceUri)
        {
            lock (m_lock)
            {
                EnsureMutable(allowRetired: true);
                EnsureOwnerSupportForMutation();
                bool removed = m_candidateRegistry.UnregisterForNamespace(namespaceUri);
                m_retainedNamespaceUris.Remove(namespaceUri);
                RefreshServingRegistrations();
                return removed;
            }
        }

        /// <inheritdoc/>
        public void ClearDefault()
        {
            lock (m_lock)
            {
                EnsureMutable(allowRetired: true);
                EnsureOwnerSupportForMutation();
                m_candidateRegistry.ClearDefault();
                m_retainedDefault = false;
                RefreshServingRegistrations();
            }
        }

        /// <inheritdoc/>
        public IHistorianProvider? Resolve(NodeId nodeId)
        {
            lock (m_lock)
            {
                if (nodeId.IsNull)
                {
                    return null;
                }
                if (m_servingRegistry is not IHistorianOwnedProviderRegistry servingRegistry)
                {
                    return m_servingRegistry.Resolve(nodeId);
                }

                IHistorianProvider? provider = m_candidateRegistry.ResolveExactNode(nodeId) ??
                    servingRegistry.ResolveExactNode(nodeId);
                if (provider != null)
                {
                    return provider;
                }
                string? namespaceUri = m_namespaceTable.GetString(nodeId.NamespaceIndex);
                if (namespaceUri != null)
                {
                    provider = m_candidateRegistry.ResolveNamespace(namespaceUri) ??
                        servingRegistry.ResolveNamespace(namespaceUri);
                    if (provider != null)
                    {
                        return provider;
                    }
                }
                return m_candidateRegistry.ResolveDefault() ?? servingRegistry.ResolveDefault();
            }
        }

        /// <summary>
        /// Resolves a provider for fluent historization and retains serving bindings in this candidate.
        /// </summary>
        /// <param name="nodeId">The historized node identifier.</param>
        /// <returns>The provider selected by the candidate and serving scopes, if any.</returns>
        internal IHistorianProvider? ResolveForHistorization(NodeId nodeId)
        {
            lock (m_lock)
            {
                if (nodeId.IsNull)
                {
                    return null;
                }
                if (m_servingRegistry is not IHistorianOwnedProviderRegistry servingRegistry)
                {
                    return m_servingRegistry.Resolve(nodeId);
                }

                IHistorianProvider? provider = m_candidateRegistry.ResolveExactNode(nodeId);
                if (provider != null)
                {
                    return provider;
                }
                provider = servingRegistry.ResolveExactNode(nodeId);
                if (provider != null)
                {
                    RetainForCandidate(provider, nodeId, null);
                    return provider;
                }

                string? namespaceUri = m_namespaceTable.GetString(nodeId.NamespaceIndex);
                if (namespaceUri != null)
                {
                    provider = m_candidateRegistry.ResolveNamespace(namespaceUri);
                    if (provider != null)
                    {
                        return provider;
                    }
                    provider = servingRegistry.ResolveNamespace(namespaceUri);
                    if (provider != null)
                    {
                        RetainForCandidate(provider, NodeId.Null, namespaceUri);
                        return provider;
                    }
                }

                provider = m_candidateRegistry.ResolveDefault();
                if (provider != null)
                {
                    return provider;
                }
                provider = servingRegistry.ResolveDefault();
                if (provider != null)
                {
                    RetainForCandidate(provider, NodeId.Null, null);
                }
                return provider;
            }
        }

        /// <inheritdoc/>
        public ArrayOf<IHistorianProvider> Providers
        {
            get
            {
                lock (m_lock)
                {
                    ArrayOf<IHistorianProvider> serving = m_servingRegistry.Providers;
                    ArrayOf<IHistorianProvider> candidate = m_candidateRegistry.Providers;
                    var providers = new HashSet<IHistorianProvider>(RefEqualityComparer.Default);
                    for (int index = 0; index < serving.Count; index++)
                    {
                        providers.Add(serving[index]);
                    }
                    for (int index = 0; index < candidate.Count; index++)
                    {
                        providers.Add(candidate[index]);
                    }
                    return [.. providers];
                }
            }
        }

        /// <summary>
        /// Registers a node with an in-memory historian when the candidate becomes part of the address
        /// space. Another generation can use the historian until then, and keeps it unchanged if the
        /// activation of the candidate fails.
        /// </summary>
        /// <param name="provider">The historian, which can be the one that is serving.</param>
        /// <param name="nodeId">The node to register.</param>
        /// <param name="capabilities">The capabilities, or null for the default of the historian.</param>
        internal void RegisterWhenPublished(
            InMemoryHistorianProvider provider,
            NodeId nodeId,
            HistorianNodeCapabilities? capabilities)
        {
            lock (m_lock)
            {
                EnsureMutable();
                Func<HistorianNodeCapabilities> register = provider.PrepareRegistration(nodeId, capabilities);
                if (m_nodesPublished)
                {
                    _ = register();
                }
                else
                {
                    m_nodeRegistrations[(provider, nodeId)] = register;
                }
            }
        }

        /// <summary>
        /// Adjusts what the candidate derived from the capabilities it registers for a node. The
        /// serving application can set newer ones until the candidate is published, and those stay.
        /// </summary>
        /// <param name="provider">The historian the node is registered with.</param>
        /// <param name="nodeId">The registered node.</param>
        /// <param name="capabilities">The capabilities the candidate used.</param>
        /// <param name="adjust">
        /// Runs in <see cref="AdjustNodesAsync"/> when the node is published with other capabilities,
        /// which it gets together with the address space of the candidate.
        /// </param>
        internal void AdjustWhenPublished(
            InMemoryHistorianProvider provider,
            NodeId nodeId,
            HistorianNodeCapabilities capabilities,
            Func<HistorianNodeCapabilities, IAddressSpaceEditor?, ValueTask> adjust)
        {
            lock (m_lock)
            {
                EnsureMutable();
                if (!m_nodesPublished)
                {
                    m_nodeAdjustments.Add((provider, nodeId, capabilities, adjust));
                }
            }
        }

        /// <summary>
        /// Applies the capabilities a node is published with to the capture of its events, before the
        /// capture writes what it kept until the publication.
        /// </summary>
        /// <param name="provider">The historian the node is registered with.</param>
        /// <param name="nodeId">The registered node.</param>
        /// <param name="capabilities">The capabilities the capture uses.</param>
        /// <param name="apply">
        /// Runs in <see cref="PublishNodes"/> when the node is published with other capabilities. It may
        /// not wait for anything.
        /// </param>
        internal void ApplyWhenPublished(
            InMemoryHistorianProvider provider,
            NodeId nodeId,
            HistorianNodeCapabilities capabilities,
            Action<HistorianNodeCapabilities> apply)
        {
            lock (m_lock)
            {
                EnsureMutable();
                if (!m_nodesPublished)
                {
                    m_captureAdjustments.Add((provider, nodeId, capabilities, apply));
                }
            }
        }

        /// <summary>
        /// Completes when the candidate enters the address space, or with <c>false</c> when it is given
        /// up. What is captured for its nodes waits for it.
        /// </summary>
        internal Task<bool> Published => m_publication.Task;

        /// <summary>
        /// Registers the nodes with their historians when the candidate enters the address space, so
        /// its readiness callback finds them there.
        /// </summary>
        internal void PublishNodes()
        {
            lock (m_lock)
            {
                m_nodesPublished = true;
                var published = new Dictionary<(InMemoryHistorianProvider, NodeId), HistorianNodeCapabilities>();
                foreach (KeyValuePair<(InMemoryHistorianProvider, NodeId), Func<HistorianNodeCapabilities>> node in
                    m_nodeRegistrations)
                {
                    published[node.Key] = node.Value();
                }
                m_nodeRegistrations.Clear();
                foreach ((InMemoryHistorianProvider provider, NodeId nodeId, HistorianNodeCapabilities used,
                    Action<HistorianNodeCapabilities> apply) in m_captureAdjustments)
                {
                    if (!published.TryGetValue((provider, nodeId), out HistorianNodeCapabilities? current) ||
                        ReferenceEquals(current, used))
                    {
                        continue;
                    }
                    try
                    {
                        apply(current);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        // the publication does not fail; the node is reported with the others.
                        var failure = ExceptionDispatchInfo.Capture(exception);
                        m_publishedAdjustments.Enqueue((nodeId, _ =>
                        {
                            failure.Throw();
                            return default;
                        }));
                    }
                }
                m_captureAdjustments.Clear();
                foreach ((InMemoryHistorianProvider provider, NodeId nodeId, HistorianNodeCapabilities used,
                    Func<HistorianNodeCapabilities, IAddressSpaceEditor?, ValueTask> adjust) in m_nodeAdjustments)
                {
                    if (published.TryGetValue((provider, nodeId), out HistorianNodeCapabilities? current) &&
                        !ReferenceEquals(current, used))
                    {
                        m_publishedAdjustments.Enqueue((nodeId, addressSpace => adjust(current, addressSpace)));
                    }
                }
                m_nodeAdjustments.Clear();
                m_publication.TrySetResult(true);
            }
        }

        /// <summary>
        /// Adjusts the nodes that were published with other capabilities than the candidate used. It
        /// runs outside the publication, which other changes of the address space wait for.
        /// </summary>
        /// <param name="addressSpace">
        /// The address space of the candidate, or null when it holds no nodes in memory.
        /// </param>
        /// <param name="onFailure">
        /// Reports a node that does not show its capabilities. The candidate is published already, so
        /// this does not fail it.
        /// </param>
        internal async ValueTask AdjustNodesAsync(
            IAddressSpaceEditor? addressSpace,
            Action<NodeId, Exception> onFailure)
        {
            while (true)
            {
                (NodeId NodeId, Func<IAddressSpaceEditor?, ValueTask> Run) adjustment;
                lock (m_lock)
                {
                    if (m_publishedAdjustments.Count == 0)
                    {
                        return;
                    }
                    adjustment = m_publishedAdjustments.Dequeue();
                }
                try
                {
                    await adjustment.Run(addressSpace).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    onFailure(adjustment.NodeId, exception);
                }
            }
        }

        /// <summary>
        /// Publishes the complete candidate registration set after readiness succeeds.
        /// </summary>
        internal void Publish()
        {
            lock (m_lock)
            {
                EnsureMutable();
                HistorianProviderRegistration[] registrations =
                    m_candidateRegistry.CaptureRegistrations();
                if (registrations.Length != 0 || m_servingHasRegistrations)
                {
                    PublishOwnedRegistrations(registrations);
                }
                m_published = true;
            }
        }

        /// <summary>
        /// Withdraws this candidate's serving registrations when its generation leaves routing.
        /// </summary>
        internal bool Retire(List<Action>? rollbacks = null)
        {
            lock (m_lock)
            {
                if (m_retired)
                {
                    return false;
                }

                bool hadServingRegistrations = m_servingHasRegistrations;
                if (rollbacks is not null)
                {
                    bool published = m_published;
                    Action? restore = hadServingRegistrations
                        ? GetOwnedRegistry().CaptureOwnedRegistrationRollback(m_owner)
                        : null;
                    rollbacks.Add(() =>
                    {
                        lock (m_lock)
                        {
                            restore?.Invoke();
                            m_servingHasRegistrations = hadServingRegistrations;
                            m_published = published;
                            m_retired = false;
                        }
                    });
                }
                if (hadServingRegistrations)
                {
                    GetOwnedRegistry().RemoveOwnedRegistrations(m_owner);
                    m_servingHasRegistrations = false;
                }
                m_published = false;
                m_retired = true;
                return hadServingRegistrations;
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (m_lock)
            {
                if (m_disposed)
                {
                    return;
                }
                if (m_servingHasRegistrations)
                {
                    GetOwnedRegistry().RemoveOwnedRegistrations(m_owner);
                    m_servingHasRegistrations = false;
                }
                m_published = false;
                m_retired = true;
                m_nodeRegistrations.Clear();
                m_captureAdjustments.Clear();
                m_nodeAdjustments.Clear();
                m_publishedAdjustments.Clear();
                m_publication.TrySetResult(false);
                m_candidateRegistry.ExcludeSharedProviderOwnership(m_servingRegistry, m_owner);
                m_candidateRegistry.Dispose();
                m_disposed = true;
            }
        }

        /// <summary>
        /// Acquires a candidate-owned exact-node binding and updates any published candidate registration set.
        /// </summary>
        /// <param name="nodeId">The exact node to bind.</param>
        /// <param name="node">The node whose historian attributes belong to this binding, if available.</param>
        /// <param name="provider">The historian provider.</param>
        /// <param name="binding">The binding that owns the registration, or null if one already exists.</param>
        /// <returns>Whether a new binding was installed.</returns>
        private bool TryRegisterForNode(
            NodeId nodeId,
            NodeState? node,
            IHistorianProvider provider,
            out IDisposable? binding)
        {
            if (nodeId.IsNull)
            {
                throw new ArgumentException("NodeId must not be null.", nameof(nodeId));
            }
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }

            lock (m_lock)
            {
                EnsureMutable();
                EnsureOwnerSupportForMutation();
                RemoveRetainedNodeBinding(nodeId);
                bool registered = m_candidateRegistry.TryRegisterForNode(
                    nodeId, provider, node, OwnsProviderForCandidate(provider), out IDisposable? candidateBinding);
                if (!registered)
                {
                    binding = null;
                    UpdateServingRegistrations();
                    return false;
                }
                if (candidateBinding is not IHistorianNodeBinding scopedBinding)
                {
                    candidateBinding?.Dispose();
                    throw new InvalidOperationException(
                        "The historian registry returned a binding without scoped release support.");
                }

                try
                {
                    UpdateServingRegistrations();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    try
                    {
                        scopedBinding.Dispose();
                        UpdateServingRegistrations();
                    }
                    catch (Exception rollbackException) when (rollbackException is not OutOfMemoryException)
                    {
                        throw new AggregateException(
                            "Publishing and rolling back a staged historian binding both failed.",
                            exception,
                            rollbackException);
                    }
                    throw;
                }

                binding = new StagedNodeBinding(this, scopedBinding);
                return true;
            }
        }

        private void UpdateServingRegistrations()
        {
            if (m_published)
            {
                HistorianProviderRegistration[] registrations =
                    m_candidateRegistry.CaptureRegistrations();
                if (registrations.Length != 0 || m_servingHasRegistrations)
                {
                    PublishOwnedRegistrations(registrations);
                }
                return;
            }

            if (m_servingHasRegistrations ||
                m_retainedDefault ||
                m_retainedNodeIds.Count != 0 ||
                m_retainedNamespaceUris.Count != 0)
            {
                PublishOwnedRegistrations(CaptureRetainedRegistrations());
            }
        }

        /// <summary>
        /// Refreshes published registrations unless this candidate has already left routing.
        /// </summary>
        private void RefreshServingRegistrations()
        {
            lock (m_lock)
            {
                if (!m_disposed && !m_retired)
                {
                    UpdateServingRegistrations();
                }
            }
        }

        /// <summary>
        /// Commits a node replacement while the candidate is still mutable and republishes its registration set.
        /// </summary>
        /// <param name="replacement">The candidate replacement transaction.</param>
        private void CommitNodeReplacement(IHistorianNodeReplacement replacement)
        {
            lock (m_lock)
            {
                EnsureMutable();
                replacement.Commit();
                UpdateServingRegistrations();
            }
        }

        /// <summary>
        /// Combines a primary cleanup failure with a subsequent registration-refresh failure.
        /// </summary>
        /// <param name="failure">The first failure, if any.</param>
        /// <param name="additionalFailure">The additional failure.</param>
        /// <returns>The failure to report.</returns>
        private static Exception CombineFailure(Exception? failure, Exception additionalFailure)
        {
            return failure == null
                ? additionalFailure
                : new AggregateException(failure, additionalFailure);
        }

        private HistorianProviderRegistration[] CaptureRetainedRegistrations()
        {
            HistorianProviderRegistration[] registrations =
                m_candidateRegistry.CaptureRegistrations();
            var retained = new List<HistorianProviderRegistration>(registrations.Length);
            foreach (HistorianProviderRegistration registration in registrations)
            {
                if (IsRetainedRegistration(registration))
                {
                    retained.Add(registration);
                }
            }
            return [.. retained];
        }

        /// <summary>
        /// Determines whether a binding retains an existing serving registration.
        /// </summary>
        private bool IsRetainedRegistration(HistorianProviderRegistration registration)
        {
            return registration.Kind switch
            {
                HistorianProviderRegistrationKind.Node => m_retainedNodeIds.Contains(registration.NodeId),
                HistorianProviderRegistrationKind.Namespace =>
                    m_retainedNamespaceUris.Contains(registration.NamespaceUri!),
                HistorianProviderRegistrationKind.Default => m_retainedDefault,
                _ => false
            };
        }

        private void PublishOwnedRegistrations(HistorianProviderRegistration[] registrations)
        {
            IHistorianOwnedProviderRegistry servingRegistry = GetOwnedRegistry();
            servingRegistry.ReplaceOwnedRegistrations(m_owner, registrations);
            m_servingHasRegistrations = registrations.Length != 0;
            if (registrations.Length != 0)
            {
                m_candidateRegistry.TransferProviderOwnership(registrations);
                var transferredProviders = new HashSet<IHistorianProvider>(RefEqualityComparer.Default);
                foreach (HistorianProviderRegistration registration in registrations)
                {
                    if (registration.OwnsProvider && transferredProviders.Add(registration.Provider))
                    {
                        servingRegistry.ReleaseStagedProviderOwnership(m_owner, registration.Provider);
                    }
                }
            }
        }

        private void EnsureOwnerSupportForMutation()
        {
            if (m_servingRegistry is not IHistorianOwnedProviderRegistry)
            {
                throw new NotSupportedException(
                    "The serving historian registry does not support candidate-owned registrations.");
            }
        }

        private IHistorianOwnedProviderRegistry GetOwnedRegistry()
        {
            return m_servingRegistry as IHistorianOwnedProviderRegistry ??
                throw new NotSupportedException(
                    "The serving historian registry does not support candidate-owned registrations.");
        }

        private bool OwnsProviderForCandidate(IHistorianProvider provider)
        {
            if (((IHistorianOwnedProviderRegistry)m_candidateRegistry).OwnsProvider(provider))
            {
                return true;
            }
            if (m_servingRegistry is not IHistorianOwnedProviderRegistry servingOwner)
            {
                return false;
            }
            if (servingOwner.OwnsProvider(provider))
            {
                return false;
            }

            ArrayOf<IHistorianProvider> servingProviders = m_servingRegistry.Providers;
            for (int index = 0; index < servingProviders.Count; index++)
            {
                if (ReferenceEquals(servingProviders[index], provider))
                {
                    return false;
                }
            }
            servingOwner.RetainStagedProviderOwnership(m_owner, provider);
            return true;
        }

        private void RetainForCandidate(IHistorianProvider provider, NodeId nodeId, string? namespaceUri)
        {
            IHistorianOwnedProviderRegistry servingRegistry =
                (IHistorianOwnedProviderRegistry)m_servingRegistry;
            HistorianProviderRegistrationKind kind = !nodeId.IsNull
                ? HistorianProviderRegistrationKind.Node
                : namespaceUri is not null
                    ? HistorianProviderRegistrationKind.Namespace
                    : HistorianProviderRegistrationKind.Default;
            if (!servingRegistry.IsOwnedBinding(kind, nodeId, namespaceUri, provider))
            {
                return;
            }
            EnsureMutable();
            EnsureOwnerSupportForMutation();
            if (!nodeId.IsNull)
            {
                m_candidateRegistry.RegisterForNode(
                    nodeId, provider, ownsProvider: false, rejectDuplicate: true);
                m_retainedNodeIds.Add(nodeId);
            }
            else if (namespaceUri is not null)
            {
                m_candidateRegistry.RegisterForNamespace(
                    namespaceUri, provider, ownsProvider: false, rejectDuplicate: true);
                m_retainedNamespaceUris.Add(namespaceUri);
            }
            else
            {
                m_candidateRegistry.RegisterDefault(
                    provider, ownsProvider: false, rejectDuplicate: true);
                m_retainedDefault = true;
            }
            UpdateServingRegistrations();
        }

        private void RemoveRetainedNodeBinding(NodeId nodeId)
        {
            if (m_retainedNodeIds.Remove(nodeId))
            {
                m_candidateRegistry.UnregisterForNode(nodeId);
            }
        }

        private void RemoveRetainedNamespaceBinding(string namespaceUri)
        {
            if (m_retainedNamespaceUris.Remove(namespaceUri))
            {
                m_candidateRegistry.UnregisterForNamespace(namespaceUri);
            }
        }

        private void RemoveRetainedDefaultBinding()
        {
            if (m_retainedDefault)
            {
                m_candidateRegistry.ClearDefault();
                m_retainedDefault = false;
            }
        }

        /// <summary>
        /// Rejects new publication work after retirement while allowing private cleanup until disposal.
        /// </summary>
        /// <param name="allowRetired">Whether the operation only removes this candidate's private bindings.</param>
        private void EnsureMutable(bool allowRetired = false)
        {
            if (m_disposed || (m_retired && !allowRetired))
            {
                throw new ObjectDisposedException(nameof(StagedHistorianProviderRegistry));
            }
        }

        /// <summary>
        /// A staged binding that refreshes candidate publication after its one owned release.
        /// </summary>
        private sealed class StagedNodeBinding : IHistorianNodeBinding
        {
            /// <summary>
            /// Creates a binding wrapper.
            /// </summary>
            /// <param name="owner">The candidate registry.</param>
            /// <param name="binding">The candidate registry's scoped binding.</param>
            internal StagedNodeBinding(
                StagedHistorianProviderRegistry owner,
                IHistorianNodeBinding binding)
            {
                m_owner = owner;
                m_binding = binding;
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                lock (m_releaseLock)
                {
                    if (m_release != null)
                    {
                        return;
                    }

                    Exception? failure = null;
                    try
                    {
                        m_binding.Dispose();
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        failure = exception;
                    }
                    try
                    {
                        m_owner.RefreshServingRegistrations();
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        failure = StagedHistorianProviderRegistry.CombineFailure(failure, exception);
                    }
                    if (failure != null)
                    {
                        ExceptionDispatchInfo.Capture(failure).Throw();
                    }
                }
            }

            /// <inheritdoc/>
            public ValueTask ReleaseAsync(Func<ValueTask> cleanup)
            {
                if (cleanup == null)
                {
                    throw new ArgumentNullException(nameof(cleanup));
                }
                TaskCompletionSource<bool> completion;
                bool start;
                lock (m_releaseLock)
                {
                    start = m_release == null;
                    completion = m_release ??=
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                if (start)
                {
                    _ = CompleteReleaseAsync(cleanup, completion);
                }
                return new ValueTask(completion.Task);
            }

            /// <summary>
            /// Publishes the first release's outcome without running application cleanup during acquisition.
            /// </summary>
            /// <param name="cleanup">The metadata cleanup owned by this binding.</param>
            /// <param name="completion">The outcome shared by every release caller.</param>
            /// <returns>The completion of outcome publication.</returns>
            private async Task CompleteReleaseAsync(Func<ValueTask> cleanup, TaskCompletionSource<bool> completion)
            {
                try
                {
                    await ReleaseCoreAsync(cleanup).ConfigureAwait(false);
                    completion.TrySetResult(true);
                }
                catch (Exception failure)
                {
                    completion.TrySetException(failure);
                }
            }

            /// <summary>
            /// Releases the inner binding once and refreshes the published candidate registrations.
            /// </summary>
            /// <param name="cleanup">The metadata cleanup owned by this binding.</param>
            /// <returns>The completed release operation.</returns>
            private async Task ReleaseCoreAsync(Func<ValueTask> cleanup)
            {
                Exception? failure = null;
                try
                {
                    await m_binding.ReleaseAsync(cleanup).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    failure = exception;
                }
                try
                {
                    m_owner.RefreshServingRegistrations();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    failure = StagedHistorianProviderRegistry.CombineFailure(failure, exception);
                }
                if (failure != null)
                {
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }

            /// <summary>
            /// Serializes disposal and memoizes the first asynchronous release.
            /// </summary>
            private readonly Lock m_releaseLock = new();

            /// <summary>
            /// The staged registry that republishes this binding's registration changes.
            /// </summary>
            private readonly StagedHistorianProviderRegistry m_owner;

            /// <summary>
            /// The scoped registration owned by the candidate registry.
            /// </summary>
            private readonly IHistorianNodeBinding m_binding;

            /// <summary>
            /// The first asynchronous release operation, if started.
            /// </summary>
            private TaskCompletionSource<bool>? m_release;
        }

        /// <summary>
        /// A staged replacement that republishes after commit or rollback.
        /// </summary>
        private sealed class StagedNodeReplacement : IHistorianNodeReplacement
        {
            /// <summary>
            /// Creates a replacement wrapper.
            /// </summary>
            /// <param name="owner">The candidate registry.</param>
            /// <param name="replacement">The candidate registry's replacement transaction.</param>
            internal StagedNodeReplacement(
                StagedHistorianProviderRegistry owner,
                IHistorianNodeReplacement replacement)
            {
                m_owner = owner;
                m_replacement = replacement;
            }

            /// <inheritdoc/>
            public void Commit()
            {
                m_owner.CommitNodeReplacement(m_replacement);
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                Exception? failure = null;
                try
                {
                    m_replacement.Dispose();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    failure = exception;
                }
                try
                {
                    m_owner.RefreshServingRegistrations();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    failure = CombineFailure(failure, exception);
                }
                if (failure != null)
                {
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }

            /// <summary>
            /// The staged registry that republishes this replacement.
            /// </summary>
            private readonly StagedHistorianProviderRegistry m_owner;

            /// <summary>
            /// The replacement transaction owned by the candidate registry.
            /// </summary>
            private readonly IHistorianNodeReplacement m_replacement;
        }

        /// <summary>
        /// Serializes candidate changes and publication.
        /// </summary>
        private readonly Lock m_lock = new();

        /// <summary>
        /// Namespace table used to resolve candidate node namespaces.
        /// </summary>
        private readonly NamespaceTable m_namespaceTable;

        /// <summary>
        /// Registry containing this candidate's local bindings.
        /// </summary>
        private readonly HistorianProviderRegistry m_candidateRegistry;

        /// <summary>
        /// Server registry to which this candidate publishes.
        /// </summary>
        private readonly IHistorianProviderRegistry m_servingRegistry;

        /// <summary>
        /// Stable identity used to own this candidate's serving registrations.
        /// </summary>
        private readonly object m_owner;

        /// <summary>
        /// Node scopes retained from the serving registry during candidate configuration.
        /// </summary>
        private readonly HashSet<NodeId> m_retainedNodeIds = [];

        /// <summary>
        /// The nodes to register with their historian when the candidate enters the address space.
        /// </summary>
        private readonly Dictionary<
            (InMemoryHistorianProvider Provider, NodeId NodeId), Func<HistorianNodeCapabilities>> m_nodeRegistrations = [];

        /// <summary>
        /// The captures of the events of those nodes.
        /// </summary>
        private readonly List<(
            InMemoryHistorianProvider Provider,
            NodeId NodeId,
            HistorianNodeCapabilities Capabilities,
            Action<HistorianNodeCapabilities> Apply)> m_captureAdjustments = [];

        /// <summary>
        /// What the candidate derived from the capabilities of those nodes.
        /// </summary>
        private readonly List<(
            InMemoryHistorianProvider Provider,
            NodeId NodeId,
            HistorianNodeCapabilities Capabilities,
            Func<HistorianNodeCapabilities, IAddressSpaceEditor?, ValueTask> Adjust)> m_nodeAdjustments = [];

        /// <summary>
        /// The adjustments of the nodes that were published with other capabilities.
        /// </summary>
        private readonly Queue<(NodeId NodeId, Func<IAddressSpaceEditor?, ValueTask> Run)>
            m_publishedAdjustments = new();

        /// <summary>
        /// Completes when the candidate enters the address space or is given up. It completes under
        /// the lock, so what waits for it continues elsewhere.
        /// </summary>
        private readonly TaskCompletionSource<bool> m_publication =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Whether the candidate entered the address space, so its nodes are registered at once.
        /// </summary>
        private bool m_nodesPublished;

        /// <summary>
        /// Namespace scopes retained from the serving registry during candidate configuration.
        /// </summary>
        private readonly HashSet<string> m_retainedNamespaceUris = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether the candidate has published its registration set.
        /// </summary>
        private bool m_published;

        /// <summary>
        /// Whether this candidate currently contributes registrations to the serving registry.
        /// </summary>
        private bool m_servingHasRegistrations;

        /// <summary>
        /// Whether the serving default registration is retained by this candidate.
        /// </summary>
        private bool m_retainedDefault;

        /// <summary>
        /// Whether this candidate has left routing.
        /// </summary>
        private bool m_retired;

        /// <summary>
        /// Whether this candidate registry has been disposed.
        /// </summary>
        private bool m_disposed;
    }

    /// <summary>
    /// Log messages of <see cref="StagedHistorianProviderRegistry"/>.
    /// </summary>
    internal static partial class StagedHistorianProviderRegistryLog
    {
        /// <summary>
        /// Logs a node that shows other capabilities than its historian has.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.StagedHistorianProviderRegistry + 0,
            Level = LogLevel.Error,
            Message = "The history configuration of {NodeId} does not show the capabilities of its historian.")]
        public static partial void StagedHistorianNodeNotAdjusted(
            this ILogger logger,
            Exception exception,
            NodeId nodeId);
    }
}
