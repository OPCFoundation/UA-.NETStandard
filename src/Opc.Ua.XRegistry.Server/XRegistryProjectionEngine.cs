// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Projects immutable xRegistry snapshots into a stable browseable group/resource tree.
    /// </summary>
    public sealed partial class XRegistryProjectionEngine : IDisposable
    {
        /// <summary>
        /// Initializes a new projection engine.
        /// </summary>
        public XRegistryProjectionEngine(
            XRegistryProjectionContext context,
            IXRegistryProjectionStrategy strategy,
            string registryNodeIdPath)
        {
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            m_strategy = strategy ?? throw new ArgumentNullException(nameof(strategy));
            m_registryNodeIdPath = string.IsNullOrEmpty(registryNodeIdPath)
                ? throw new ArgumentException("The registry NodeId path is required.", nameof(registryNodeIdPath))
                : registryNodeIdPath;
            m_eventOptions = context.EventOptions;
            m_versionedStrategy = strategy as IXRegistryVersionedProjectionStrategy;
            m_contextualDelete = strategy as IXRegistryProjectionContextualDelete;
            m_generationProvider = strategy as IXRegistryProjectionGenerationProvider;
            if (m_eventOptions?.EventsEnabled == true)
            {
                _ = m_generationProvider ??
                    throw new ArgumentException(
                        "A generation-bound projection provider is required when xRegistry events " +
                        "are enabled.",
                        nameof(strategy));
            }
        }

        /// <summary>
        /// Binds the engine to the registry object and performs the first reconciliation.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public async ValueTask AttachAsync(BaseObjectState registryNode, CancellationToken ct)
        {
            m_registryNode = registryNode ?? throw new ArgumentNullException(nameof(registryNode));
            registryNode.EventNotifier = EventNotifiers.SubscribeToEvents;
            if (m_eventOptions?.EventsEnabled == true)
            {
                m_eventEmitter = new XRegistryEventEmitter(
                    m_context.SystemContext,
                    m_eventOptions.EventSourceUrl);
                if (registryNode is RegistryState eventRegistry)
                {
                    eventRegistry.AddEventSourceUrl(m_context.SystemContext);
                    SetValue(eventRegistry.EventSourceUrl, m_eventOptions.EventSourceUrl);
                }
            }
            WireMethod(registryNode, BrowseNames.CreateGroup, OnCreateGroupAsync);
            WireMethod(registryNode, BrowseNames.GetOrCreateGroup, OnGetOrCreateGroupAsync);
            if (registryNode is RegistryState registryTyped)
            {
                registryTyped.AddLabels(m_context.SystemContext);
                WireLabelsContainer(
                    registryTyped.Labels,
                    OnAddRegistryLabelAsync,
                    OnRemoveRegistryLabelAsync);
                LinkMethodArguments(registryTyped.Labels, m_context.SystemContext);
            }
            await ReconcileAsync(ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Finds a projected resource node by xid.
        /// </summary>
        public NodeState EventSourceFor(string? xid)
        {
            if (!string.IsNullOrEmpty(xid) &&
                m_resourcesByXid.TryGetValue(xid!, out ResourceState? node))
            {
                return node;
            }
            return m_registryNode!;
        }

        /// <summary>
        /// Reconciles the browseable tree with <see cref="IXRegistryProjectionStrategy.Current"/>.
        /// </summary>
        public ValueTask ReconcileAsync(CancellationToken ct)
        {
            return ReconcileCoreAsync(
                suppliedGeneration: null,
                previousEventSnapshot: null,
                useSuppliedTransition: false,
                emitEvents: true,
                ct);
        }

        /// <summary>
        /// Reconciles the browseable tree to the latest snapshot without
        /// advancing or diffing event state. Supplied immutable transitions
        /// are the sole authority for event ordering. The published registry epoch
        /// identifies the last successfully reconciled projection.
        /// </summary>
        /// <param name="ct">Cancels reconciliation.</param>
        public ValueTask ReconcileProjectionAsync(CancellationToken ct)
        {
            if (m_context.ProjectionDispatcher is { } dispatch)
            {
                if (m_registryNode is null)
                {
                    return default;
                }
                ct.ThrowIfCancellationRequested();
                XRegistryProjectionGeneration generation = CaptureProjectionGeneration();
                return dispatch(token => ReconcileCoreAsync(
                    generation,
                    previousEventSnapshot: null,
                    useSuppliedTransition: false,
                    emitEvents: false,
                    token), ct);
            }
            return ReconcileCurrentProjectionAsync(ct);
        }

        /// <summary>
        /// Reconciles one supplied immutable generation and, when events are enabled,
        /// diffs it against the supplied previous event snapshot.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public ValueTask ReconcileAsync(
            XRegistryProjectionGeneration generation,
            XRegistryProjectionEventSnapshot? previousEventSnapshot,
            CancellationToken ct)
        {
            return ReconcileCoreAsync(
                generation ?? throw new ArgumentNullException(nameof(generation)),
                previousEventSnapshot,
                useSuppliedTransition: true,
                emitEvents: true,
                ct);
        }

        /// <summary>
        /// Discards a closing Session's projected file handles and logical Resource pins without committing writes.
        /// </summary>
        /// <param name="sessionId">The Session that is closing.</param>
        /// <param name="ct">Cancels waiting to capture the cleanup scope.</param>
        /// <exception cref="ArgumentException">The SessionId is null.</exception>
        /// <exception cref="ServiceResultException">
        /// A file provider does not implement <see cref="IXRegistryProjectedResourceSessionDiscard"/>.
        /// Supported providers are still cleaned up before BadNotSupported is reported.
        /// </exception>
        public async ValueTask DiscardSessionAsync(NodeId sessionId, CancellationToken ct = default)
        {
            if (sessionId.IsNull)
            {
                throw new ArgumentException("A SessionId is required.", nameof(sessionId));
            }
            var files = new HashSet<IXRegistryProjectedResourceSessionDiscard>();
            var nodes = new HashSet<ResourceState>();
            var logicals = new List<LogicalResourceEntry>();
            var reservations = new List<XRegistryResourceFileReservation>();
            bool unsupported = false;
            await m_gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                foreach (KeyValuePair<XRegistryResourceFileReservation, NodeId> reservation in m_resourceReservations)
                {
                    if (reservation.Value == sessionId)
                    {
                        reservations.Add(reservation.Key);
                    }
                }
                foreach (ResourceEntry prepared in m_preparedVersions.Values)
                {
                    CaptureFile(prepared);
                }
                foreach (GroupEntry group in m_groups.Values)
                {
                    foreach (ResourceEntry resource in group.Resources.Values)
                    {
                        CaptureFile(resource);
                    }
                    foreach (LogicalResourceEntry logical in group.LogicalResources.Values)
                    {
                        logicals.Add(logical);
                        foreach (ResourceEntry version in logical.Versions.Values)
                        {
                            CaptureFile(version);
                        }
                        lock (m_fileHandlesGate)
                        {
                            foreach (KeyValuePair<uint, PinnedFileHandle> pinned in logical.PinnedHandles)
                            {
                                if (pinned.Value.SessionId != sessionId ||
                                    !((ICollection<KeyValuePair<uint, PinnedFileHandle>>)logical.PinnedHandles)
                                        .Remove(pinned))
                                {
                                    continue;
                                }
                                nodes.Add(pinned.Value.VersionNode);
                                if (pinned.Value.Forwarder is IXRegistryProjectedResourceSessionDiscard file)
                                {
                                    files.Add(file);
                                }
                                else
                                {
                                    unsupported = true;
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                m_gate.Release();
            }

            foreach (XRegistryResourceFileReservation reservation in reservations)
            {
                reservation.InvalidateSession();
            }
            foreach (IXRegistryProjectedResourceSessionDiscard file in files)
            {
                await file.DiscardSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            foreach (ResourceState node in nodes)
            {
                await node.ClearChangeMasksAsync(
                    m_context.SystemContext,
                    includeChildren: true,
                    cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);
            }
            foreach (LogicalResourceEntry logical in logicals)
            {
                string? selected = logical.LogicalNode.VersionId?.Value;
                if (selected is not null && logical.Versions.TryGetValue(selected, out ResourceEntry? version))
                {
                    MirrorFileTypeProperties(logical.LogicalNode, version.Node);
                }
                await logical.LogicalNode.ClearChangeMasksAsync(
                    m_context.SystemContext,
                    includeChildren: true,
                    cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);
            }
            if (unsupported)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported,
                    "A projected file provider does not support Session discard.");
            }

            void CaptureFile(ResourceEntry resource)
            {
                nodes.Add(resource.Node);
                if (resource.File is IXRegistryProjectedResourceSessionDiscard file)
                {
                    files.Add(file);
                }
                else if (resource.File is not null)
                {
                    unsupported = true;
                }
            }
        }

        private XRegistryProjectionGeneration CaptureProjectionGeneration()
        {
            return m_generationProvider is null
                ? new XRegistryProjectionGeneration(m_strategy.Current, null)
                : m_generationProvider.CaptureProjectionGeneration();
        }

        private ValueTask ReconcileCurrentProjectionAsync(CancellationToken ct)
        {
            return ReconcileCoreAsync(
                suppliedGeneration: null,
                previousEventSnapshot: null,
                useSuppliedTransition: false,
                emitEvents: false,
                ct);
        }

        private async ValueTask ReconcileCoreAsync(
            XRegistryProjectionGeneration? suppliedGeneration,
            XRegistryProjectionEventSnapshot? previousEventSnapshot,
            bool useSuppliedTransition,
            bool emitEvents,
            CancellationToken ct)
        {
            if (m_registryNode is null)
            {
                return;
            }
            await m_gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                XRegistryProjectionGeneration generation = suppliedGeneration ?? CaptureProjectionGeneration();
                IXRegistryProjectionSnapshot snapshot = generation.Projection;
                XRegistryProjectionEventSnapshot? eventSnapshot = generation.Events;
                if (emitEvents &&
                    m_eventOptions?.EventsEnabled == true &&
                    eventSnapshot is null)
                {
                    throw new InvalidOperationException(
                        "The captured projection generation did not include event metadata.");
                }
                long? projectionSequence = eventSnapshot?.Epoch;
                bool applyProjection = projectionSequence is null ||
                    projectionSequence.Value >= m_latestProjectionSequence;
                if (applyProjection)
                {
                    if (m_registryNode is RegistryState registryTyped &&
                        registryTyped.Labels is not null)
                    {
                        await SyncLabelPropertiesAsync(
                            registryTyped.Labels,
                            m_registryNodeIdPath,
                            snapshot.Labels,
                            ct).ConfigureAwait(false);
                    }

                    var seenGroups = new HashSet<string>(StringComparer.Ordinal);
                    foreach (IXRegistryProjectionGroup group in snapshot.Groups)
                    {
                        seenGroups.Add(group.GroupId);
                        if (!m_groups.TryGetValue(group.GroupId, out GroupEntry? entry))
                        {
                            entry = await CreateGroupNodeAsync(group, ct).ConfigureAwait(false);
                            m_groups[group.GroupId] = entry;
                        }
                        else
                        {
                            ApplyGroupProperties(entry.Node, group);
                            m_strategy.ConfigureGroupNode(entry.Node, group);
                            if (entry.Node.Labels is not null)
                            {
                                await SyncLabelPropertiesAsync(
                                    entry.Node.Labels,
                                    GroupNodeIdPath(group.GroupId),
                                    group.Labels,
                                    ct).ConfigureAwait(false);
                            }
                        }

                        await ReconcileResourcesAsync(entry, group, eventSnapshot, ct)
                            .ConfigureAwait(false);

                        // Resource subtrees are cleared by ReconcileResourcesAsync. Clearing the
                        // whole group here would walk every projected Resource again on each
                        // reconcile, which makes bulk loads quadratic in the registry size.
                        await ClearChangeMasksExceptAsync(
                            entry.Node,
                            static child => child is ResourceState).ConfigureAwait(false);
                    }

                    foreach (string groupId in m_groups.Keys
                        .Where(id => !seenGroups.Contains(id))
                        .ToList())
                    {
                        await RemoveGroupNodeAsync(groupId, ct).ConfigureAwait(false);
                    }
                    if (projectionSequence is not null)
                    {
                        m_latestProjectionSequence = projectionSequence.Value;
                        if (m_registryNode is RegistryState registryWithEpoch && eventSnapshot is not null)
                        {
                            SetValue(registryWithEpoch.Epoch, eventSnapshot.Epoch);
                            // Groups were cleared above; only publish the registry's own state.
                            await ClearChangeMasksExceptAsync(
                                registryWithEpoch,
                                static child => child is GroupState).ConfigureAwait(false);
                        }
                    }
                }

                if (emitEvents && eventSnapshot is not null)
                {
                    XRegistryProjectionEventSnapshot? previous = useSuppliedTransition
                        ? previousEventSnapshot
                        : m_previousEventSnapshot;
                    if (previous is not null &&
                        m_eventEmitter is not null &&
                        TryMarkReportedTransition(previous.Epoch, eventSnapshot.Epoch))
                    {
                        await m_eventEmitter.ReportAsync(
                            m_registryNode,
                            DiffEventSnapshots(previous, eventSnapshot),
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    if (m_previousEventSnapshot is null ||
                        eventSnapshot.Epoch >= m_previousEventSnapshot.Epoch)
                    {
                        m_previousEventSnapshot = eventSnapshot;
                    }
                }
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <summary>
        /// Clears the change masks of <paramref name="node"/> and of every child subtree
        /// except the children selected by <paramref name="skip"/>, which own their clearing.
        /// </summary>
        private async ValueTask ClearChangeMasksExceptAsync(
            NodeState node,
            Func<BaseInstanceState, bool> skip)
        {
            var children = new List<BaseInstanceState>();
            node.GetChildren(m_context.SystemContext, children);
            foreach (BaseInstanceState child in children)
            {
                if (!skip(child))
                {
                    await child.ClearChangeMasksAsync(
                        m_context.SystemContext,
                        includeChildren: true,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            await node.ClearChangeMasksAsync(
                m_context.SystemContext,
                includeChildren: false,
                CancellationToken.None).ConfigureAwait(false);
        }

        private bool TryMarkReportedTransition(uint previousEpoch, uint currentEpoch)
        {
            ulong transition = ((ulong)previousEpoch << 32) | currentEpoch;
            if (!m_reportedTransitions.Add(transition))
            {
                return false;
            }
            m_reportedTransitionOrder.Enqueue(transition);
            if (m_reportedTransitionOrder.Count > 128)
            {
                m_reportedTransitions.Remove(m_reportedTransitionOrder.Dequeue());
            }
            return true;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (m_disposed)
            {
                return;
            }
            m_disposed = true;
            foreach (ResourceEntry prepared in m_preparedVersions.Values)
            {
                prepared.File?.Dispose();
            }
            m_preparedVersions.Clear();
            foreach (GroupEntry group in m_groups.Values)
            {
                foreach (ResourceEntry resource in group.Resources.Values)
                {
                    resource.File?.Dispose();
                }
                foreach (LogicalResourceEntry logical in group.LogicalResources.Values)
                {
                    foreach (ResourceEntry version in logical.Versions.Values)
                    {
                        version.File?.Dispose();
                    }
                }
            }
            m_groups.Clear();
            m_resourcesByXid.Clear();
            m_gate.Dispose();
        }

        /// <summary>
        /// Links generated Method argument properties in a subtree.
        /// </summary>
        public static void LinkMethodArguments(NodeState? node, ISystemContext context)
        {
            if (node is null)
            {
                return;
            }
            if (node is MethodState method)
            {
                var arguments = new List<BaseInstanceState>();
                method.GetChildren(context, arguments);
                foreach (BaseInstanceState child in arguments)
                {
                    if (child is not PropertyState<ArrayOf<Argument>> args)
                    {
                        continue;
                    }
                    if (method.InputArguments is null &&
                        string.Equals(
                            args.BrowseName.Name,
                            Ua.BrowseNames.InputArguments,
                            StringComparison.Ordinal))
                    {
                        method.InputArguments = args;
                    }
                    else if (method.OutputArguments is null &&
                        string.Equals(
                            args.BrowseName.Name,
                            Ua.BrowseNames.OutputArguments,
                            StringComparison.Ordinal))
                    {
                        method.OutputArguments = args;
                    }
                }
            }
            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                LinkMethodArguments(child, context);
            }
        }

        /// <summary>
        /// Sets a property value when the property is present.
        /// </summary>
        /// <typeparam name="T">The property value type.</typeparam>
        /// <param name="property">The property to update.</param>
        /// <param name="value">The value to assign.</param>
        public static void SetValue<T>(PropertyState<T>? property, T value)
        {
            property?.Value = value;
        }

        private async ValueTask ReconcileResourcesAsync(
            GroupEntry entry,
            IXRegistryProjectionGroup group,
            XRegistryProjectionEventSnapshot? eventSnapshot,
            CancellationToken ct)
        {
            if (m_versionedStrategy is not null)
            {
                await ReconcileVersionedResourcesAsync(entry, group, eventSnapshot, ct)
                    .ConfigureAwait(false);
                return;
            }

            var seenResources = new HashSet<ResourceEntryKey>();
            foreach (IXRegistryProjectionResource resource in group.Resources)
            {
                ResourceEntryKey key = ResourceKey(resource);
                seenResources.Add(key);
                object? changeToken = (resource as IXRegistryProjectionResourceChangeToken)?.ChangeToken;
                if (!entry.Resources.TryGetValue(key, out ResourceEntry? res))
                {
                    res = await CreateResourceNodeAsync(entry, resource, eventSnapshot, ct)
                        .ConfigureAwait(false);
                    entry.Resources[key] = res;
                    // The group clear skips Resources, so publish the new subtree here.
                    res.Node.ClearChangeMasks(m_context.SystemContext, includeChildren: true);
                    res.AppliedChangeToken = changeToken;
                }
                else if (changeToken is not null && ReferenceEquals(res.AppliedChangeToken, changeToken))
                {
                    // Unchanged metadata; still publish live file state (Open/Close/Size).
                    ClearFileTypeChangeMasks(res.Node);
                }
                else
                {
                    ApplyResourceProperties(res, resource, eventSnapshot);
                    m_strategy.ConfigureResourceNode(res.Node, resource);
                    if (res.Node.Labels is not null)
                    {
                        await SyncLabelPropertiesAsync(
                            res.Node.Labels,
                            ResourceNodeIdPath(
                                resource.GroupId,
                                resource.ResourceId,
                                resource.VersionId),
                            resource.Labels,
                            ct).ConfigureAwait(false);
                    }
                    if (res.Node.MetaLabels is not null &&
                        resource is IXRegistryProjectionResourceMeta meta)
                    {
                        await SyncLabelPropertiesAsync(
                            res.Node.MetaLabels,
                            ResourceMetaNodeIdPath(
                                resource.GroupId,
                                resource.ResourceId,
                                resource.VersionId),
                            meta.MetaLabels,
                            ct).ConfigureAwait(false);
                    }
                    res.Node.ClearChangeMasks(m_context.SystemContext, includeChildren: true);
                    res.AppliedChangeToken = changeToken;
                }
            }

            foreach (ResourceEntryKey resourceKey in entry.Resources.Keys
                .Where(id => !seenResources.Contains(id)).ToList())
            {
                await RemoveResourceNodeAsync(entry, resourceKey, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Mirrors the default Version's live FileType Properties onto a logical Resource
        /// whose metadata reconcile was skipped, and publishes the FileType Properties of
        /// the logical Resource and its Versions without walking their subtrees.
        /// </summary>
        private void PublishLiveFileTypeState(LogicalResourceEntry logical, string defaultVersionId)
        {
            foreach (ResourceEntry version in logical.Versions.Values)
            {
                ClearFileTypeChangeMasks(version.Node);
            }
            if (logical.Versions.TryGetValue(defaultVersionId, out ResourceEntry? defaultVersion))
            {
                MirrorFileTypeProperties(logical.LogicalNode, defaultVersion.Node);
            }
            ClearFileTypeChangeMasks(logical.LogicalNode);
        }

        /// <summary>
        /// Publishes pending changes of the FileType Properties that file operations
        /// change outside a registry commit.
        /// </summary>
        private void ClearFileTypeChangeMasks(ResourceState node)
        {
            ISystemContext context = m_context.SystemContext;
            node.Size?.ClearChangeMasks(context, includeChildren: false);
            node.Writable?.ClearChangeMasks(context, includeChildren: false);
            node.UserWritable?.ClearChangeMasks(context, includeChildren: false);
            node.OpenCount?.ClearChangeMasks(context, includeChildren: false);
            node.MimeType?.ClearChangeMasks(context, includeChildren: false);
            node.LastModifiedTime?.ClearChangeMasks(context, includeChildren: false);
            node.MaxByteStringLength?.ClearChangeMasks(context, includeChildren: false);
        }

        /// <summary>
        /// Returns the change token shared by every Version of one logical Resource, or
        /// <c>null</c> when a Version has none or they disagree (always reconcile then).
        /// </summary>
        private static object? SharedChangeToken(List<IXRegistryProjectionResource> versions)
        {
            if (versions.Count == 0 ||
                versions[0] is not IXRegistryProjectionResourceChangeToken { ChangeToken: { } shared })
            {
                return null;
            }
            for (int ii = 1; ii < versions.Count; ii++)
            {
                if (versions[ii] is not IXRegistryProjectionResourceChangeToken { ChangeToken: { } token } ||
                    !ReferenceEquals(shared, token))
                {
                    return null;
                }
            }
            return shared;
        }

        private async ValueTask ReconcileVersionedResourcesAsync(
            GroupEntry entry,
            IXRegistryProjectionGroup group,
            XRegistryProjectionEventSnapshot? eventSnapshot,
            CancellationToken ct)
        {
            // Group the snapshot resources by ResourceId.
            var versionsByResource = new Dictionary<string, List<IXRegistryProjectionResource>>(
                StringComparer.Ordinal);
            foreach (IXRegistryProjectionResource resource in group.Resources)
            {
                if (!versionsByResource.TryGetValue(
                    resource.ResourceId,
                    out List<IXRegistryProjectionResource>? list))
                {
                    list = [];
                    versionsByResource[resource.ResourceId] = list;
                }
                list.Add(resource);
            }

            var seenResourceIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<IXRegistryProjectionResource>> pair in versionsByResource)
            {
                string resourceId = pair.Key;
                List<IXRegistryProjectionResource> versions = pair.Value;
                seenResourceIds.Add(resourceId);

                // Find the default version for logical resource property delegation.
                IXRegistryProjectionResource defaultVersion = versions
                    .OfType<IXRegistryProjectionResourceMeta>()
                    .FirstOrDefault(m => m.IsDefaultVersion) as IXRegistryProjectionResource
                    ?? versions[0];

                // Skip a logical Resource whose projected inputs are unchanged since it was
                // last reconciled: one registry change must not revisit every Resource. Live
                // FileType state (OpenCount, Size, ...) changes without a new token, so it is
                // still mirrored from the default Version and published.
                object? changeToken = SharedChangeToken(versions);
                if (changeToken is not null &&
                    entry.LogicalResources.TryGetValue(resourceId, out LogicalResourceEntry? current) &&
                    ReferenceEquals(current.AppliedChangeToken, changeToken))
                {
                    PublishLiveFileTypeState(current, defaultVersion.VersionId);
                    continue;
                }

                if (!entry.LogicalResources.TryGetValue(
                    resourceId,
                    out LogicalResourceEntry? logical))
                {
                    logical = await CreateLogicalResourceNodeAsync(
                        entry,
                        defaultVersion,
                        eventSnapshot,
                        ct).ConfigureAwait(false);
                    entry.LogicalResources[resourceId] = logical;
                }
                else
                {
                    ApplyLogicalResourceProperties(logical, defaultVersion, eventSnapshot);
                    m_strategy.ConfigureResourceNode(logical.LogicalNode, defaultVersion);
                    if (logical.LogicalNode.MetaLabels is not null &&
                        defaultVersion is IXRegistryProjectionResourceMeta meta)
                    {
                        await SyncLabelPropertiesAsync(
                            logical.LogicalNode.MetaLabels,
                            LogicalResourceMetaNodeIdPath(
                                defaultVersion.GroupId,
                                defaultVersion.ResourceId),
                            meta.MetaLabels,
                            ct).ConfigureAwait(false);
                    }
                }

                // Reconcile the per-version nodes under the Versions folder. The logical
                // Resource subtree, which contains the Version nodes, is cleared once below.
                var seenVersions = new HashSet<string>(StringComparer.Ordinal);
                foreach (IXRegistryProjectionResource version in versions)
                {
                    seenVersions.Add(version.VersionId);
                    if (!logical.Versions.TryGetValue(
                        version.VersionId,
                        out ResourceEntry? versionEntry))
                    {
                        versionEntry = await CreateVersionNodeAsync(
                            entry.Node, logical,
                            version,
                            eventSnapshot,
                            ct).ConfigureAwait(false);
                        logical.Versions[version.VersionId] = versionEntry;
                    }
                    else
                    {
                        ApplyVersionProperties(versionEntry, version, eventSnapshot);
                        m_strategy.ConfigureResourceNode(versionEntry.Node, version);
                        if (versionEntry.Node.Labels is not null)
                        {
                            await SyncLabelPropertiesAsync(
                                versionEntry.Node.Labels,
                                VersionNodeIdPath(
                                    version.GroupId,
                                    version.ResourceId,
                                    version.VersionId),
                                version.Labels,
                                ct).ConfigureAwait(false);
                        }
                    }
                }

                // Remove stale version nodes.
                foreach (string staleVersion in logical.Versions.Keys
                    .Where(v => !seenVersions.Contains(v)).ToList())
                {
                    await RemoveVersionNodeAsync(logical, staleVersion, ct)
                        .ConfigureAwait(false);
                }

                // Delegate the logical Resource's (non-Meta) Labels and inherited
                // FileType Properties to the currently selected default Version, now
                // that its node exists/was updated in the loop above. Runs for both a
                // brand-new logical Resource and an existing one being refreshed.
                if (logical.Versions.TryGetValue(
                    defaultVersion.VersionId,
                    out ResourceEntry? defaultVersionEntry))
                {
                    if (logical.LogicalNode.Labels is not null)
                    {
                        await SyncLabelPropertiesAsync(
                            logical.LogicalNode.Labels,
                            LogicalResourceNodeIdPath(
                                defaultVersion.GroupId,
                                defaultVersion.ResourceId),
                            defaultVersion.Labels,
                            ct).ConfigureAwait(false);
                    }
                    MirrorFileTypeProperties(logical.LogicalNode, defaultVersionEntry.Node);
                }
                logical.LogicalNode.ClearChangeMasks(
                    m_context.SystemContext,
                    includeChildren: true);
                logical.AppliedChangeToken = changeToken;
            }

            // Remove stale logical resources.
            foreach (string staleResourceId in entry.LogicalResources.Keys
                .Where(id => !seenResourceIds.Contains(id)).ToList())
            {
                await RemoveLogicalResourceNodeAsync(entry, staleResourceId, ct)
                    .ConfigureAwait(false);
            }
        }

        private async ValueTask<GroupEntry> CreateGroupNodeAsync(
            IXRegistryProjectionGroup group,
            CancellationToken ct)
        {
            BaseObjectState registry = m_registryNode!;
            BaseObjectState owner = m_strategy is IXRegistryCollectionProjection collections
                ? collections.GetGroupCollection(registry, group)
                : registry;
            GroupState node = m_strategy.CreateGroupNode(registry, group);
            NodeId nodeId = GroupNodeId(group.GroupId);
            node.Create(
                m_context.SystemContext,
                nodeId,
                EntityName(group.GroupId),
                new LocalizedText(group.Name),
                assignNodeIds: false);
            node.ReferenceTypeId = ReferenceTypeIds.Organizes;
            node.AddCreateResource(m_context.SystemContext)
                .AddGetOrCreateResource(m_context.SystemContext)
                .AddDelete(m_context.SystemContext)
                .AddName(m_context.SystemContext)
                .AddEpoch(m_context.SystemContext)
                .AddDescription(m_context.SystemContext)
                .AddCreatedAt(m_context.SystemContext)
                .AddModifiedAt(m_context.SystemContext)
                .AddLabels(m_context.SystemContext);
            node.EventNotifier = EventNotifiers.SubscribeToEvents;

            string groupId = group.GroupId;
            ((MethodState?)node.CreateResource)?.OnCall = ToMethodCallHandler(
                (c, m, o, i, ot, t) => OnCreateResourceAsync(groupId, c, i, ot, t));
            ((MethodState?)node.GetOrCreateResource)?.OnCall = ToMethodCallHandler(
                (c, m, o, i, ot, t) => OnGetOrCreateResourceAsync(groupId, c, i, ot, t));
            ((MethodState?)node.Delete)?.OnCall = (c, call) =>
                OnDeleteGroupAsync(groupId, c.SystemContext, call.InputArguments, c.CancellationToken);
            WireLabelsContainer(
                node.Labels,
                (c, i, t) => OnAddGroupLabelAsync(groupId, c, i, t),
                (c, i, t) => OnRemoveGroupLabelAsync(groupId, c, i, t));

            ApplyGroupProperties(node, group);
            DateTime createdAt = DateTime.UtcNow;
            SetValue(node.CreatedAt, (DateTimeUtc)createdAt);
            SetValue(node.ModifiedAt, (DateTimeUtc)createdAt);
            m_strategy.ConfigureGroupNode(node, group);
            m_context.SystemContext.AssignInstanceChildNodeIds(node);
            LinkMethodArguments(node, m_context.SystemContext);

            owner.AddChild(node);
            registry.AddReference(ReferenceTypeIds.HasNotifier, false, nodeId);
            node.AddReference(ReferenceTypeIds.HasNotifier, true, registry.NodeId);

            await m_context.AddNodeAsync(node, ct).ConfigureAwait(false);
            await SyncLabelPropertiesAsync(
                node.Labels!,
                GroupNodeIdPath(group.GroupId),
                group.Labels,
                ct).ConfigureAwait(false);
            return new GroupEntry(node);
        }

        private void ApplyGroupProperties(GroupState node, IXRegistryProjectionGroup group)
        {
            node.DisplayName = new LocalizedText(group.Name);
            SetValue(node.Xid, group.Xid);
            SetValue(node.Epoch, (uint)group.Epoch);
            SetValue(node.Name, group.Name);
            SetValue(node.Description, group.Description);
        }

        private async ValueTask RemoveGroupNodeAsync(string groupId, CancellationToken ct)
        {
            if (!m_groups.TryGetValue(groupId, out GroupEntry? entry))
            {
                return;
            }
            foreach (ResourceEntryKey resourceId in entry.Resources.Keys.ToList())
            {
                await RemoveResourceNodeAsync(entry, resourceId, ct).ConfigureAwait(false);
            }
            foreach (string logicalResourceId in entry.LogicalResources.Keys.ToList())
            {
                await RemoveLogicalResourceNodeAsync(entry, logicalResourceId, ct)
                    .ConfigureAwait(false);
            }
            m_registryNode!.RemoveReference(ReferenceTypeIds.HasNotifier, false, entry.Node.NodeId);
            RemoveFromProjectionOwner(entry.Node);
            await m_context.DeleteNodeAsync(entry.Node.NodeId, ct).ConfigureAwait(false);
            m_groups.Remove(groupId);
        }

        private async ValueTask<ResourceEntry> CreateResourceNodeAsync(
            GroupEntry group,
            IXRegistryProjectionResource resource,
            XRegistryProjectionEventSnapshot? eventSnapshot,
            CancellationToken ct)
        {
            BaseObjectState owner = ResourceOwner(group.Node);
            ResourceState node = m_strategy.CreateResourceNode(group.Node, resource);
            NodeId nodeId = ResourceNodeId(
                resource.GroupId,
                resource.ResourceId,
                resource.VersionId);
            node.Create(
                m_context.SystemContext,
                nodeId,
                EntityName(ProjectedResourceBrowseName(resource)),
                new LocalizedText(resource.Name),
                assignNodeIds: false);
            node.ReferenceTypeId = ReferenceTypeIds.Organizes;
            node.AddVersionId(m_context.SystemContext)
                .AddFormat(m_context.SystemContext)
                .AddContentType(m_context.SystemContext)
                .AddName(m_context.SystemContext)
                .AddEpoch(m_context.SystemContext)
                .AddDescription(m_context.SystemContext)
                .AddCreatedAt(m_context.SystemContext)
                .AddModifiedAt(m_context.SystemContext)
                .AddMetaEpoch(m_context.SystemContext)
                .AddMetaLabels(m_context.SystemContext)
                .AddMetaCreatedAt(m_context.SystemContext)
                .AddMetaModifiedAt(m_context.SystemContext)
                .AddDelete(m_context.SystemContext)
                .AddLabels(m_context.SystemContext);
            node.EventNotifier = EventNotifiers.SubscribeToEvents;

            string groupId = resource.GroupId;
            string resourceId = resource.ResourceId;
            string versionId = resource.VersionId;
            ((MethodState?)node.Delete)?.OnCall =
                (c, call) => OnDeleteResourceAsync(
                    node,
                    groupId,
                    resourceId,
                    versionId,
                    c.SystemContext,
                    call.InputArguments,
                    c.CancellationToken);
            WireLabelsContainer(
                node.Labels,
                (c, i, t) => OnAddResourceLabelAsync(
                    groupId,
                    resourceId,
                    versionId,
                    c,
                    i,
                    t),
                (c, i, t) => OnRemoveResourceLabelAsync(
                    groupId,
                    resourceId,
                    versionId,
                    c,
                    i,
                    t));
            WireLabelsContainer(
                node.MetaLabels,
                (c, i, t) => OnAddResourceMetaLabelAsync(groupId, resourceId, c, i, t),
                (c, i, t) => OnRemoveResourceMetaLabelAsync(groupId, resourceId, c, i, t));

            IXRegistryProjectedResourceFile? file = m_strategy.CreateResourceFile(node, resource);
            var entry = new ResourceEntry(node, file, groupId, resourceId, versionId, resource.Xid);
            ApplyResourceProperties(entry, resource, eventSnapshot);
            m_strategy.ConfigureResourceNode(node, resource);
            m_context.SystemContext.AssignInstanceChildNodeIds(node);
            LinkMethodArguments(node, m_context.SystemContext);

            owner.AddChild(node);
            group.Node.AddReference(ReferenceTypeIds.HasNotifier, false, nodeId);
            node.AddReference(ReferenceTypeIds.HasNotifier, true, group.Node.NodeId);

            await m_context.AddNodeAsync(node, ct).ConfigureAwait(false);
            m_resourcesByXid[resource.Xid] = node;
            await SyncLabelPropertiesAsync(
                node.Labels!,
                ResourceNodeIdPath(groupId, resourceId, versionId),
                resource.Labels,
                ct)
                .ConfigureAwait(false);
            if (node.MetaLabels is not null &&
                resource is IXRegistryProjectionResourceMeta meta)
            {
                await SyncLabelPropertiesAsync(
                    node.MetaLabels,
                    ResourceMetaNodeIdPath(groupId, resourceId, versionId),
                    meta.MetaLabels,
                    ct).ConfigureAwait(false);
            }
            return entry;
        }

        private void ApplyResourceProperties(
            ResourceEntry entry,
            IXRegistryProjectionResource resource,
            XRegistryProjectionEventSnapshot? eventSnapshot)
        {
            entry.Node.BrowseName = EntityName(ProjectedResourceBrowseName(resource));
            SetValue(entry.Node.VersionId, resource.VersionId);
            SetValue(entry.Node.Format, resource.Format);
            SetValue(entry.Node.ContentType, resource.ContentType);
            SetValue(entry.Node.Xid, resource.Xid);
            SetValue(entry.Node.Epoch, (uint)resource.Epoch);
            SetValue(entry.Node.Name, resource.Name);
            SetValue(entry.Node.Description, resource.Description);
            if (resource.CreatedAt != default)
            {
                SetValue(entry.Node.CreatedAt, (DateTimeUtc)resource.CreatedAt);
            }
            SetValue(entry.Node.ModifiedAt, (DateTimeUtc)resource.ModifiedAt);
            if (resource is IXRegistryProjectionResourceMeta meta)
            {
                SetValue(entry.Node.MetaEpoch, checked((uint)meta.MetaEpoch));
                SetValue(entry.Node.MetaCreatedAt, (DateTimeUtc)meta.MetaCreatedAt);
                SetValue(entry.Node.MetaModifiedAt, (DateTimeUtc)meta.MetaModifiedAt);
                if (meta.IsDefaultVersion)
                {
                    if (m_strategy is not IXRegistryCollectionProjection)
                    {
                        m_resourcesByXid[ResourceSubject(resource.GroupId, resource.ResourceId)] = entry.Node;
                    }
                    if (FindEventResource(
                        eventSnapshot,
                        resource.GroupId,
                        resource.ResourceId) is { } logicalResource)
                    {
                        m_resourcesByXid[logicalResource.Xid] = entry.Node;
                    }
                }
            }
            else if (FindEventResource(
                eventSnapshot,
                resource.GroupId,
                resource.ResourceId) is { } eventResource)
            {
                SetValue(entry.Node.MetaEpoch, eventResource.MetaEpoch);
                SetValue(entry.Node.MetaCreatedAt, (DateTimeUtc)eventResource.MetaCreatedAt);
                SetValue(entry.Node.MetaModifiedAt, (DateTimeUtc)eventResource.MetaModifiedAt);
            }
            entry.File?.ApplyResource(resource);
        }

        private string ProjectedResourceBrowseName(IXRegistryProjectionResource resource)
        {
            if (m_versionedStrategy is null)
            {
                return resource.ResourceId;
            }
            return resource is IXRegistryProjectionResourceMeta { IsDefaultVersion: true }
                ? resource.ResourceId
                : resource.VersionId;
        }

        private static XRegistryProjectionEventResource? FindEventResource(
            XRegistryProjectionEventSnapshot? eventSnapshot,
            string groupId,
            string resourceId)
        {
            if (eventSnapshot is null)
            {
                return null;
            }
            foreach (XRegistryProjectionEventGroup group in eventSnapshot.Groups)
            {
                if (!string.Equals(group.GroupId, groupId, StringComparison.Ordinal))
                {
                    continue;
                }
                return group.Resources.FirstOrDefault(
                    resource =>
                        string.Equals(resource.ResourceId, resourceId, StringComparison.Ordinal));
            }
            return null;
        }

        private async ValueTask RemoveResourceNodeAsync(
            GroupEntry group,
            ResourceEntryKey resourceKey,
            CancellationToken ct)
        {
            if (!group.Resources.TryGetValue(resourceKey, out ResourceEntry? entry))
            {
                return;
            }
            entry.File?.Dispose();
            foreach (KeyValuePair<string, ResourceState> mapped in m_resourcesByXid
                .Where(mapped => ReferenceEquals(mapped.Value, entry.Node)).ToList())
            {
                m_resourcesByXid.TryRemove(mapped.Key, out _);
            }
            group.Node.RemoveReference(ReferenceTypeIds.HasNotifier, false, entry.Node.NodeId);
            RemoveFromProjectionOwner(entry.Node);
            await m_context.DeleteNodeAsync(entry.Node.NodeId, ct).ConfigureAwait(false);
            group.Resources.Remove(resourceKey);
        }

        private async ValueTask<LogicalResourceEntry> CreateLogicalResourceNodeAsync(
            GroupEntry group,
            IXRegistryProjectionResource defaultVersion,
            XRegistryProjectionEventSnapshot? eventSnapshot,
            CancellationToken ct)
        {
            string groupId = defaultVersion.GroupId;
            string resourceId = defaultVersion.ResourceId;

            BaseObjectState owner = ResourceOwner(group.Node);
            ResourceState node = m_strategy.CreateResourceNode(group.Node, defaultVersion);
            NodeId logicalNodeId = LogicalResourceNodeId(groupId, resourceId);
            node.Create(
                m_context.SystemContext,
                logicalNodeId,
                EntityName(resourceId),
                new LocalizedText(defaultVersion.Name),
                assignNodeIds: false);
            node.ReferenceTypeId = ReferenceTypeIds.Organizes;

            // Logical Resource carries Meta-prefixed members, stable Xid, Delete and Labels.
            node.AddVersionId(m_context.SystemContext)
                .AddFormat(m_context.SystemContext)
                .AddContentType(m_context.SystemContext)
                .AddName(m_context.SystemContext)
                .AddEpoch(m_context.SystemContext)
                .AddDescription(m_context.SystemContext)
                .AddCreatedAt(m_context.SystemContext)
                .AddModifiedAt(m_context.SystemContext)
                .AddMetaEpoch(m_context.SystemContext)
                .AddMetaLabels(m_context.SystemContext)
                .AddMetaCreatedAt(m_context.SystemContext)
                .AddMetaModifiedAt(m_context.SystemContext)
                .AddDelete(m_context.SystemContext)
                .AddLabels(m_context.SystemContext);
            node.EventNotifier = EventNotifiers.SubscribeToEvents;

            // Delete on the logical Resource always uses Resource-delete semantics.
            ((MethodState?)node.Delete)?.OnCall =
                (c, call) => OnDeleteLogicalResourceAsync(
                    groupId,
                    resourceId,
                    c.SystemContext,
                    call.InputArguments,
                    c.CancellationToken);

            WireLabelsContainer(
                node.MetaLabels,
                (c, i, t) => OnAddResourceMetaLabelAsync(groupId, resourceId, c, i, t),
                (c, i, t) => OnRemoveResourceMetaLabelAsync(groupId, resourceId, c, i, t));

            // The logical Resource's (non-Meta) Labels represent "the represented
            // Version's attributes" (per ResourceType), so a mutation is delegated to
            // whichever Version is currently the resolved default — resolved dynamically
            // at call time, exactly like the FileType forwarding above, since the default
            // can change over the node's lifetime. The Property children themselves are
            // kept in sync with the default Version's labels on every reconciliation pass
            // (see ReconcileVersionedResourcesAsync).
            WireLabelsContainer(
                node.Labels,
                (c, i, t) => OnAddResourceLabelAsync(
                    groupId,
                    resourceId,
                    node.VersionId?.Value ?? string.Empty,
                    c,
                    i,
                    t),
                (c, i, t) => OnRemoveResourceLabelAsync(
                    groupId,
                    resourceId,
                    node.VersionId?.Value ?? string.Empty,
                    c,
                    i,
                    t));

            // Create the Versions folder — child of the logical Resource.
            node.AddVersions(m_context.SystemContext);
            ResourceVersionsState versionsFolder = node.Versions!;
            versionsFolder.NodeId = VersionsFolderNodeId(groupId, resourceId);
            versionsFolder.ReferenceTypeId = ReferenceTypeIds.HasComponent;

            var logical = new LogicalResourceEntry(node, versionsFolder, groupId, resourceId);
            ApplyLogicalResourceProperties(logical, defaultVersion, eventSnapshot);
            m_strategy.ConfigureResourceNode(node, defaultVersion);
            m_context.SystemContext.AssignInstanceChildNodeIds(node);
            LinkMethodArguments(node, m_context.SystemContext);

            owner.AddChild(node);
            group.Node.AddReference(ReferenceTypeIds.HasNotifier, false, logicalNodeId);
            node.AddReference(ReferenceTypeIds.HasNotifier, true, group.Node.NodeId);

            await m_context.AddNodeAsync(node, ct).ConfigureAwait(false);

            // Register the logical resource in the xid index.
            if (m_strategy is not IXRegistryCollectionProjection)
            {
                m_resourcesByXid[ResourceSubject(groupId, resourceId)] = node;
            }
            if (FindEventResource(eventSnapshot, groupId, resourceId) is { } logicalResource)
            {
                m_resourcesByXid[logicalResource.Xid] = node;
            }

            if (node.MetaLabels is not null &&
                defaultVersion is IXRegistryProjectionResourceMeta meta)
            {
                await SyncLabelPropertiesAsync(
                    node.MetaLabels,
                    LogicalResourceMetaNodeIdPath(groupId, resourceId),
                    meta.MetaLabels,
                    ct).ConfigureAwait(false);
            }

            // Wire the logical Resource's inherited FileType methods to forward through the
            // resolved default Version's file manager, pinning the Version at Open time.
            WireLogicalResourceFileForwarding(logical);

            return logical;
        }

        /// <summary>
        /// Wires the logical Resource's inherited FileType Open/Read/Write/Close/GetPosition/
        /// SetPosition methods to forward through the resolved default Version's file manager.
        /// The Version is pinned at Open time: once a handle is opened, switching the default
        /// Version does not redirect that handle.
        /// </summary>
        private void WireLogicalResourceFileForwarding(LogicalResourceEntry logical)
        {
            ResourceState node = logical.LogicalNode;

            node.Open?.OnCall = (context, method, objectId, mode) =>
                OpenLogicalResourceAsync(logical, context.SystemContext, method, objectId, mode, context.CancellationToken);

            node.Close?.OnCall = new CloseMethodStateMethodCallHandler(
                async (
                    callContext,
                    method,
                    objectId,
                    fileHandle) =>
                {
                    ISystemContext context = callContext.SystemContext;
                    CancellationToken ct = callContext.CancellationToken;
                    // Peek only: do not remove the pin until we know either (a) this
                    // is not the owning session, in which case the pin must survive
                    // for the rightful owner's later Close, or (b) the underlying
                    // manager has actually been given the chance to consume the
                    // handle. Removing eagerly here previously let a different
                    // session guess/replay another session's synthetic handle,
                    // strip the pin, and receive the underlying manager's
                    // BadUserAccessDenied — after which the underlying writer
                    // reservation was still held (not released) but the rightful
                    // owner's own later Close could no longer find its pin at this
                    // layer, stranding the handle and its writer slot forever.
                    if (!logical.PinnedHandles.TryGetValue(fileHandle, out PinnedFileHandle pinned))
                    {
                        return new CloseMethodStateResult
                        {
                            ServiceResult = ServiceResult.Create(
                                StatusCodes.BadInvalidArgument,
                                "Unknown file handle.")
                        };
                    }

                    NodeId callerSessionId = SessionIdOf(context);
                    if (pinned.SessionId != callerSessionId)
                    {
                        // Reject outright without forwarding to the underlying
                        // manager and without removing the pin, so the rightful
                        // owner can still close (and release the writer slot) later.
                        return new CloseMethodStateResult
                        {
                            ServiceResult = ServiceResult.Create(
                                StatusCodes.BadUserAccessDenied,
                                "File handle is owned by another session.")
                        };
                    }

                    // Ownership confirmed, including matching in-process scopes:
                    // the underlying manager will now either
                    // release the handle on success, or on any failure path reached
                    // past its own session check (unknown handle, commit-authorization
                    // failure, stale content, ...), all of which also remove it from
                    // the underlying manager's own handle table. It is therefore safe
                    // to remove our pin unconditionally after forwarding.
                    ServiceResult result = await pinned.Forwarder.ForwardCloseAsync(
                        context,
                        method,
                        objectId,
                        pinned.UnderlyingHandle,
                        ct)
                        .ConfigureAwait(false);
                    logical.PinnedHandles.TryRemove(fileHandle, out _);

                    // Close consumes the old pin, but the logical view still belongs
                    // to the current default. Serialize selection with reconciliation.
                    await m_gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        string? selected = node.VersionId?.Value;
                        if (selected is not null &&
                            logical.Versions.TryGetValue(selected, out ResourceEntry? current))
                        {
                            MirrorFileTypeProperties(node, current.Node);
                        }
                    }
                    finally
                    {
                        m_gate.Release();
                    }
                    node.ClearChangeMasks(m_context.SystemContext, includeChildren: true);
                    return new CloseMethodStateResult { ServiceResult = result };
                });

            node.Read?.OnCall = new ReadMethodStateMethodCallHandler(
                async (
                    callContext,
                    method,
                    objectId,
                    fileHandle,
                    length) =>
                {
                    ISystemContext context = callContext.SystemContext;
                    CancellationToken ct = callContext.CancellationToken;
                    if (!logical.PinnedHandles.TryGetValue(fileHandle, out PinnedFileHandle pinned))
                    {
                        return new ReadMethodStateResult
                        {
                            ServiceResult = ServiceResult.Create(
                                StatusCodes.BadInvalidArgument,
                                "Unknown file handle.")
                        };
                    }
                    (ServiceResult status, ByteString data) = await pinned.Forwarder.ForwardReadAsync(
                        context,
                        method,
                        objectId,
                        pinned.UnderlyingHandle,
                        length,
                        ct)
                        .ConfigureAwait(false);
                    return new ReadMethodStateResult { ServiceResult = status, Data = data };
                });

            node.Write?.OnCall = new WriteMethodStateMethodCallHandler(
                (
                    context,
                    method,
                    objectId,
                    fileHandle,
                    data) =>
                {
                    if (!logical.PinnedHandles.TryGetValue(fileHandle, out PinnedFileHandle pinned))
                    {
                        return new ValueTask<WriteMethodStateResult>(ServiceResult.Create(
                            StatusCodes.BadInvalidArgument,
                            "Unknown file handle."));
                    }
                    return new ValueTask<WriteMethodStateResult>(pinned.Forwarder.ForwardWrite(
                        context.SystemContext,
                        method,
                        objectId,
                        pinned.UnderlyingHandle,
                        data));
                });

            node.GetPosition?.OnCall = new GetPositionMethodStateMethodCallHandler(
                (
                    context,
                    method,
                    objectId,
                    fileHandle) =>
                {
                    if (!logical.PinnedHandles.TryGetValue(fileHandle, out PinnedFileHandle pinned))
                    {
                        return new ValueTask<GetPositionMethodStateResult>(ServiceResult.Create(
                            StatusCodes.BadInvalidArgument,
                            "Unknown file handle."));
                    }
                    ulong position = 0;
                    ServiceResult result = pinned.Forwarder.ForwardGetPosition(
                        context.SystemContext,
                        method,
                        objectId,
                        pinned.UnderlyingHandle,
                        ref position);
                    return new ValueTask<GetPositionMethodStateResult>(
                        new GetPositionMethodStateResult { ServiceResult = result, Position = position });
                });

            node.SetPosition?.OnCall = new SetPositionMethodStateMethodCallHandler(
                (
                    context,
                    method,
                    objectId,
                    fileHandle,
                    position) =>
                {
                    if (!logical.PinnedHandles.TryGetValue(fileHandle, out PinnedFileHandle pinned))
                    {
                        return new ValueTask<SetPositionMethodStateResult>(ServiceResult.Create(
                            StatusCodes.BadInvalidArgument,
                            "Unknown file handle."));
                    }
                    return new ValueTask<SetPositionMethodStateResult>(pinned.Forwarder.ForwardSetPosition(
                        context.SystemContext,
                        method,
                        objectId,
                        pinned.UnderlyingHandle,
                        position));
                });
        }

        /// <summary>
        /// Opens the default Version through a synchronous forwarder and pins the handle.
        /// </summary>
        private ServiceResult OpenLogicalResource(
            LogicalResourceEntry logical,
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            byte mode,
            ref uint fileHandle)
        {
            ResourceState node = logical.LogicalNode;
            ResourceState? openedVersion = null;
            ServiceResult result;
            lock (m_fileHandlesGate)
            {
                if (IsSessionClosing(context))
                {
                    return StatusCodes.BadSessionClosed;
                }
                string? defaultVersionId = node.VersionId?.Value;
                if (string.IsNullOrEmpty(defaultVersionId) ||
                    !logical.Versions.TryGetValue(defaultVersionId, out ResourceEntry? vEntry) ||
                    vEntry.File is not IXRegistryProjectedResourceFileHandleForwarder forwarder)
                {
                    return StatusCodes.BadNotSupported;
                }
                uint underlyingHandle = 0;
                result = forwarder.ForwardOpen(
                    context,
                    method,
                    objectId,
                    mode,
                    ref underlyingHandle);
                if (ServiceResult.IsGood(result))
                {
                    // Publish the pin in the same critical section as Open, so Session
                    // cleanup cannot pass between the underlying reservation and its pin.
                    uint syntheticHandle = logical.AllocatePinnedHandle();
                    logical.PinnedHandles[syntheticHandle] = new PinnedFileHandle(
                        forwarder,
                        vEntry.Node,
                        underlyingHandle,
                        SessionIdOf(context));
                    fileHandle = syntheticHandle;
                    openedVersion = vEntry.Node;
                }
            }
            if (openedVersion is not null && !IsSessionClosing(context))
            {
                MirrorFileTypeProperties(node, openedVersion);
                node.ClearChangeMasks(m_context.SystemContext, includeChildren: true);
            }
            return result;
        }

        private async ValueTask<OpenMethodStateResult> OpenLogicalResourceAsync(
            LogicalResourceEntry logical,
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            byte mode,
            CancellationToken cancellationToken)
        {
            IXRegistryAsyncProjectedResourceFileHandleForwarder? forwarder = null;
            ResourceState? versionNode = null;
            uint handle = 0;
            PinnedFileHandle pending = default;
            await m_gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (m_fileHandlesGate)
                {
                    if (IsSessionClosing(context))
                    {
                        return new OpenMethodStateResult { ServiceResult = StatusCodes.BadSessionClosed };
                    }
                    string? versionId = logical.LogicalNode.VersionId?.Value;
                    if (versionId is not null &&
                        logical.Versions.TryGetValue(versionId, out ResourceEntry? version) &&
                        version.File is IXRegistryAsyncProjectedResourceFileHandleForwarder asynchronous)
                    {
                        forwarder = asynchronous;
                        versionNode = version.Node;
                        handle = logical.AllocatePinnedHandle();
                        pending = new PinnedFileHandle(forwarder, versionNode, 0, SessionIdOf(context));
                        logical.PinnedHandles[handle] = pending;
                    }
                }
            }
            finally
            {
                m_gate.Release();
            }
            if (forwarder is null)
            {
                uint legacyHandle = 0;
                ServiceResult legacy = OpenLogicalResource(
                    logical,
                    context,
                    method,
                    objectId,
                    mode,
                    ref legacyHandle);
                return new OpenMethodStateResult { ServiceResult = legacy, FileHandle = legacyHandle };
            }
            uint underlying = 0;
            bool returned = false;
            try
            {
                OpenMethodStateResult opened = await forwarder.ForwardOpenAsync(
                    context,
                    method,
                    objectId,
                    mode,
                    cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(opened.ServiceResult))
                {
                    return opened;
                }
                underlying = opened.FileHandle;
                cancellationToken.ThrowIfCancellationRequested();
                lock (m_fileHandlesGate)
                {
                    if (IsSessionClosing(context) ||
                        !logical.PinnedHandles.TryUpdate(
                            handle,
                            new PinnedFileHandle(forwarder, versionNode!, underlying, SessionIdOf(context)),
                            pending))
                    {
                        return new OpenMethodStateResult { ServiceResult = StatusCodes.BadSessionClosed };
                    }
                    string? current = logical.LogicalNode.VersionId?.Value;
                    if (current is not null && logical.Versions.TryGetValue(current, out ResourceEntry? selected))
                    {
                        MirrorFileTypeProperties(logical.LogicalNode, selected.Node);
                    }
                }
                await logical.LogicalNode.ClearChangeMasksAsync(
                    m_context.SystemContext,
                    includeChildren: true,
                    cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                returned = true;
                return new OpenMethodStateResult { ServiceResult = ServiceResult.Good, FileHandle = handle };
            }
            finally
            {
                if (!returned)
                {
                    logical.PinnedHandles.TryRemove(handle, out _);
                    if (underlying != 0)
                    {
                        await forwarder.ForwardCloseAsync(
                            context,
                            method,
                            objectId,
                            underlying,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// Gets the session a call arrived on, or a null NodeId for an in-process
        /// call or a context without session information.
        /// </summary>
        private static NodeId SessionIdOf(ISystemContext? context)
        {
            return context is ISessionSystemContext { SessionId: { IsNull: false } sessionId }
                ? sessionId
                : NodeId.Null;
        }

        private static bool IsSessionClosing(ISystemContext context)
        {
            return context is SessionSystemContext
            {
                OperationContext: Ua.Server.OperationContext { Session.IsClosing: true }
            };
        }

        /// <summary>
        /// Mirrors the selected Version's inherited FileType Properties onto its logical Resource.
        /// </summary>
        /// <param name="target">The logical Resource that receives the mirrored Properties.</param>
        /// <param name="source">The selected default Version that owns the Properties.</param>
        internal static void MirrorFileTypeProperties(ResourceState target, ResourceState source)
        {
            if (source.Size is not null)
            {
                SetValue(target.Size, source.Size.Value);
            }
            if (source.Writable is not null)
            {
                SetValue(target.Writable, source.Writable.Value);
            }
            if (source.UserWritable is not null)
            {
                SetValue(target.UserWritable, source.UserWritable.Value);
            }
            if (source.OpenCount is not null)
            {
                SetValue(target.OpenCount, source.OpenCount.Value);
            }
            if (source.MimeType is not null)
            {
                SetValue(target.MimeType, source.MimeType.Value);
            }
            if (source.LastModifiedTime is not null)
            {
                SetValue(target.LastModifiedTime, source.LastModifiedTime.Value);
            }
            if (source.MaxByteStringLength is not null)
            {
                SetValue(target.MaxByteStringLength, source.MaxByteStringLength.Value);
            }
        }

        private async ValueTask<ResourceEntry> CreateVersionNodeAsync(
            GroupState groupNode,
            LogicalResourceEntry logical,
            IXRegistryProjectionResource version,
            XRegistryProjectionEventSnapshot? eventSnapshot,
            CancellationToken ct)
        {
            string groupId = version.GroupId;
            string resourceId = version.ResourceId;
            string versionId = version.VersionId;

            NodeId versionNodeId = VersionNodeId(groupId, resourceId, versionId);
            ResourceEntry entry = m_preparedVersions.Remove(versionNodeId, out ResourceEntry? prepared)
                ? prepared
                : CreateVersionEntry(groupNode, version, eventSnapshot);
            ResourceState node = entry.Node;
            ApplyVersionProperties(entry, version, eventSnapshot);
            m_strategy.ConfigureResourceNode(node, version);

            logical.VersionsFolder.AddChild(node);
            logical.LogicalNode.AddReference(ReferenceTypeIds.HasNotifier, false, versionNodeId);
            node.AddReference(ReferenceTypeIds.HasNotifier, true, logical.LogicalNode.NodeId);

            await m_context.AddNodeAsync(node, ct).ConfigureAwait(false);
            m_resourcesByXid[version.Xid] = node;
            await SyncLabelPropertiesAsync(
                node.Labels!,
                VersionNodeIdPath(groupId, resourceId, versionId),
                version.Labels,
                ct)
                .ConfigureAwait(false);
            return entry;
        }

        private ResourceEntry CreateVersionEntry(
            GroupState groupNode,
            IXRegistryProjectionResource version,
            XRegistryProjectionEventSnapshot? eventSnapshot)
        {
            string groupId = version.GroupId;
            string resourceId = version.ResourceId;
            string versionId = version.VersionId;
            ResourceState node = m_strategy.CreateResourceNode(groupNode, version);
            NodeId versionNodeId = VersionNodeId(groupId, resourceId, versionId);
            node.Create(
                m_context.SystemContext,
                versionNodeId,
                EntityName(versionId),
                new LocalizedText(version.Name),
                assignNodeIds: false);
            node.ReferenceTypeId = ReferenceTypeIds.Organizes;

            // Version carries its own Xid, Epoch, Labels, CreatedAt, ModifiedAt, Delete.
            node.AddVersionId(m_context.SystemContext)
                .AddFormat(m_context.SystemContext)
                .AddContentType(m_context.SystemContext)
                .AddName(m_context.SystemContext)
                .AddEpoch(m_context.SystemContext)
                .AddDescription(m_context.SystemContext)
                .AddCreatedAt(m_context.SystemContext)
                .AddModifiedAt(m_context.SystemContext)
                .AddDelete(m_context.SystemContext)
                .AddLabels(m_context.SystemContext);
            node.EventNotifier = EventNotifiers.SubscribeToEvents;

            // Delete on a Version always uses Version-delete semantics.
            ((MethodState?)node.Delete)?.OnCall =
                (c, call) => OnDeleteVersionAsync(
                    groupId,
                    resourceId,
                    versionId,
                    c.SystemContext,
                    call.InputArguments,
                    c.CancellationToken);

            WireLabelsContainer(
                node.Labels,
                (c, i, t) => OnAddResourceLabelAsync(groupId, resourceId, versionId, c, i, t),
                (c, i, t) => OnRemoveResourceLabelAsync(groupId, resourceId, versionId, c, i, t));

            IXRegistryProjectedResourceFile? file = m_strategy.CreateResourceFile(node, version);
            var entry = new ResourceEntry(node, file, groupId, resourceId, versionId, version.Xid);
            ApplyVersionProperties(entry, version, eventSnapshot);
            m_strategy.ConfigureResourceNode(node, version);
            m_context.SystemContext.AssignInstanceChildNodeIds(node);
            LinkMethodArguments(node, m_context.SystemContext);

            return entry;
        }

        private void ApplyLogicalResourceProperties(
            LogicalResourceEntry logical,
            IXRegistryProjectionResource defaultVersion,
            XRegistryProjectionEventSnapshot? eventSnapshot)
        {
            ResourceState node = logical.LogicalNode;
            node.DisplayName = new LocalizedText(defaultVersion.Name);
            node.BrowseName = EntityName(defaultVersion.ResourceId);
            // Delegated properties from the selected default Version.
            SetValue(node.VersionId, defaultVersion.VersionId);
            SetValue(node.Format, defaultVersion.Format);
            SetValue(node.ContentType, defaultVersion.ContentType);
            SetValue(node.Epoch, (uint)defaultVersion.Epoch);
            SetValue(node.Name, defaultVersion.Name);
            SetValue(node.Description, defaultVersion.Description);
            if (defaultVersion.CreatedAt != default)
            {
                SetValue(node.CreatedAt, (DateTimeUtc)defaultVersion.CreatedAt);
            }
            SetValue(node.ModifiedAt, (DateTimeUtc)defaultVersion.ModifiedAt);

            // Stable Resource Xid = resource path without version.
            string resourceXid = defaultVersion.Xid;
            int versionsIdx = m_strategy is IXRegistryCollectionProjection
                ? resourceXid.LastIndexOf("/versions/", StringComparison.Ordinal)
                : resourceXid.IndexOf("/versions/", StringComparison.Ordinal);
            if (versionsIdx >= 0)
            {
                resourceXid = resourceXid[..versionsIdx];
            }
            SetValue(node.Xid, resourceXid);
            if (m_strategy is IXRegistryCollectionProjection)
            {
                m_resourcesByXid[resourceXid] = node;
            }

            if (defaultVersion is IXRegistryProjectionResourceMeta meta)
            {
                SetValue(node.MetaEpoch, checked((uint)meta.MetaEpoch));
                SetValue(node.MetaCreatedAt, (DateTimeUtc)meta.MetaCreatedAt);
                SetValue(node.MetaModifiedAt, (DateTimeUtc)meta.MetaModifiedAt);

                // Register the logical node in the xid index.
                if (m_strategy is not IXRegistryCollectionProjection)
                {
                    m_resourcesByXid[ResourceSubject(defaultVersion.GroupId, defaultVersion.ResourceId)] = node;
                }
            }
            else if (FindEventResource(
                eventSnapshot,
                defaultVersion.GroupId,
                defaultVersion.ResourceId) is { } eventResource)
            {
                SetValue(node.MetaEpoch, eventResource.MetaEpoch);
                SetValue(node.MetaCreatedAt, (DateTimeUtc)eventResource.MetaCreatedAt);
                SetValue(node.MetaModifiedAt, (DateTimeUtc)eventResource.MetaModifiedAt);
            }
        }

        private void ApplyVersionProperties(
            ResourceEntry entry,
            IXRegistryProjectionResource version,
            XRegistryProjectionEventSnapshot? eventSnapshot)
        {
            entry.Node.DisplayName = new LocalizedText(version.Name);
            entry.Node.BrowseName = EntityName(version.VersionId);
            SetValue(entry.Node.VersionId, version.VersionId);
            SetValue(entry.Node.Format, version.Format);
            SetValue(entry.Node.ContentType, version.ContentType);
            SetValue(entry.Node.Xid, version.Xid);
            SetValue(entry.Node.Epoch, (uint)version.Epoch);
            SetValue(entry.Node.Name, version.Name);
            SetValue(entry.Node.Description, version.Description);
            if (version.CreatedAt != default)
            {
                SetValue(entry.Node.CreatedAt, (DateTimeUtc)version.CreatedAt);
            }
            SetValue(entry.Node.ModifiedAt, (DateTimeUtc)version.ModifiedAt);
            entry.File?.ApplyResource(version);
        }

        private async ValueTask RemoveLogicalResourceNodeAsync(
            GroupEntry group,
            string resourceId,
            CancellationToken ct)
        {
            if (!group.LogicalResources.TryGetValue(
                resourceId,
                out LogicalResourceEntry? logical))
            {
                return;
            }
            // Remove all version nodes first.
            foreach (string versionId in logical.Versions.Keys.ToList())
            {
                await RemoveVersionNodeAsync(logical, versionId, ct).ConfigureAwait(false);
            }
            // Remove the logical resource xid mappings.
            foreach (KeyValuePair<string, ResourceState> mapped in m_resourcesByXid
                .Where(m => ReferenceEquals(m.Value, logical.LogicalNode)).ToList())
            {
                m_resourcesByXid.TryRemove(mapped.Key, out _);
            }
            group.Node.RemoveReference(
                ReferenceTypeIds.HasNotifier,
                false,
                logical.LogicalNode.NodeId);
            RemoveFromProjectionOwner(logical.LogicalNode);
            await m_context.DeleteNodeAsync(logical.LogicalNode.NodeId, ct).ConfigureAwait(false);
            group.LogicalResources.Remove(resourceId);
        }

        private async ValueTask RemoveVersionNodeAsync(
            LogicalResourceEntry logical,
            string versionId,
            CancellationToken ct)
        {
            if (!logical.Versions.TryGetValue(versionId, out ResourceEntry? entry))
            {
                return;
            }
            entry.File?.Dispose();
            foreach (KeyValuePair<string, ResourceState> mapped in m_resourcesByXid
                .Where(m => ReferenceEquals(m.Value, entry.Node)).ToList())
            {
                m_resourcesByXid.TryRemove(mapped.Key, out _);
            }
            logical.LogicalNode.RemoveReference(
                ReferenceTypeIds.HasNotifier,
                false,
                entry.Node.NodeId);
            logical.VersionsFolder.RemoveChild(entry.Node);
            await m_context.DeleteNodeAsync(entry.Node.NodeId, ct).ConfigureAwait(false);
            logical.Versions.TryRemove(versionId, out _);
        }

        private async ValueTask<ServiceResult> OnDeleteLogicalResourceAsync(
            string groupId,
            string resourceId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "DeleteResource");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            long? expectedEpoch = OptionalEpoch(input, 0);

            // Resource-delete: always uses MetaEpoch check, deletes the logical
            // Resource and ALL its Versions.
            ServiceResult result = await DeleteProjectedEntityAsync(
                    groupId,
                    resourceId,
                    versionId: string.Empty,
                    deleteLogicalResource: true,
                    expectedEpoch,
                    context,
                    ct)
                .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ServiceResult> OnDeleteVersionAsync(
            string groupId,
            string resourceId,
            string versionId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "DeleteResource");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            long? expectedEpoch = OptionalEpoch(input, 0);

            // Version-delete: always uses that Version's own Epoch check,
            // deletes ONLY that Version. Last-version/default-reassignment
            // rules are applied by the strategy.
            ServiceResult result = await DeleteProjectedEntityAsync(
                    groupId,
                    resourceId,
                    versionId,
                    deleteLogicalResource: false,
                    expectedEpoch,
                    context,
                    ct)
                .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ServiceResult> OnCreateGroupAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> input,
            List<Variant> output,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "CreateGroup");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            string? groupId = GetString(input, 0);
            if (string.IsNullOrWhiteSpace(groupId))
            {
                return StatusCodes.BadInvalidArgument;
            }
            IXRegistryProjectionGroup? group = await m_strategy
                .CreateGroupAsync(groupId!, ct).ConfigureAwait(false);
            if (group is null)
            {
                return ServiceResult.Create(
                    StatusCodes.BadNodeIdExists,
                    $"Group '{groupId}' already exists.");
            }
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            output.Clear();
            output.Add(new Variant(GroupNodeId(group.GroupId)));
            return ServiceResult.Good;
        }

        private async ValueTask<ServiceResult> OnGetOrCreateGroupAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> input,
            List<Variant> output,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "GetOrCreateGroup");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            string? groupId = GetString(input, 0);
            if (string.IsNullOrWhiteSpace(groupId))
            {
                return StatusCodes.BadInvalidArgument;
            }
            (IXRegistryProjectionGroup group, bool created) = await m_strategy
                .GetOrCreateGroupAsync(groupId!, ct).ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            output.Clear();
            output.Add(new Variant(GroupNodeId(group.GroupId)));
            output.Add(new Variant(created));
            return ServiceResult.Good;
        }

        private async ValueTask<ServiceResult> OnCreateResourceAsync(
            string groupId,
            ISystemContext context,
            ArrayOf<Variant> input,
            List<Variant> output,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "CreateResource");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            string? resourceId = GetString(input, 0);
            string versionId = GetString(input, 1) ?? string.Empty;
            bool requestOpen = GetBool(input, 2, false);
            if (string.IsNullOrWhiteSpace(resourceId))
            {
                return StatusCodes.BadInvalidArgument;
            }
            IXRegistryProjectionResource? resource = m_versionedStrategy is null
                ? await m_strategy.CreateResourceAsync(groupId, resourceId!, ct)
                    .ConfigureAwait(false)
                : await m_versionedStrategy.CreateResourceAsync(
                    groupId,
                    resourceId!,
                    versionId,
                    ct)
                    .ConfigureAwait(false);
            if (resource is null)
            {
                if (requestOpen)
                {
                    (bool handled, ServiceResult result) =
                        await TryOpenExistingContentlessResourceAsync(
                            groupId,
                            resourceId!,
                            versionId,
                            context,
                            output,
                            ct)
                            .ConfigureAwait(false);
                    if (handled)
                    {
                        return result;
                    }
                }
                return ServiceResult.Create(
                    StatusCodes.BadNodeIdExists,
                    $"Resource '{resourceId}' already exists in group '{groupId}'.");
            }
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return await CompleteResourceOutputAsync(
                resource,
                requestOpen,
                context,
                output,
                created: null,
                ct)
                .ConfigureAwait(false);
        }

        private async ValueTask<(bool Handled, ServiceResult Result)>
            TryOpenExistingContentlessResourceAsync(
                string groupId,
                string resourceId,
                string versionId,
                ISystemContext context,
                List<Variant> output,
                CancellationToken ct)
        {
            ResourceEntry? entry = null;
            IXRegistryAsyncProjectedContentlessResourceFile? asynchronous = null;
            uint fileHandle = 0;
            ServiceResult open = ServiceResult.Good;
            await m_gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (IsSessionClosing(context))
                {
                    return (true, StatusCodes.BadSessionClosed);
                }
                if (m_versionedStrategy is not null)
                {
                    if (m_groups.TryGetValue(groupId, out GroupEntry? grp) &&
                        grp.LogicalResources.TryGetValue(
                            resourceId,
                            out LogicalResourceEntry? logical))
                    {
                        logical.Versions.TryGetValue(versionId, out entry);
                    }
                }
                else
                {
                    var key = new ResourceEntryKey(resourceId, string.Empty);
                    if (m_groups.TryGetValue(groupId, out GroupEntry? grp))
                    {
                        grp.Resources.TryGetValue(key, out entry);
                    }
                }

                if (entry?.File is not IXRegistryProjectedContentlessResourceFile contentlessFile)
                {
                    return (false, ServiceResult.Good);
                }

                if (contentlessFile is IXRegistryAsyncProjectedContentlessResourceFile asyncFile)
                {
                    asynchronous = asyncFile;
                }
                else
                {
                    open = contentlessFile.TryOpenContentlessWriteHandle(context, out fileHandle);
                }
            }
            finally
            {
                m_gate.Release();
            }
            if (asynchronous is not null)
            {
                OpenMethodStateResult opened = await asynchronous.OpenContentlessWriteAsync(context, ct)
                    .ConfigureAwait(false);
                open = opened.ServiceResult;
                fileHandle = opened.FileHandle;
                if (ServiceResult.IsGood(open) && IsSessionClosing(context))
                {
                    // Session cleanup won the race against the provider open: release the handle.
                    if (entry!.File is IXRegistryProjectedResourceFileHandleForwarder forwarder)
                    {
                        await forwarder.ForwardCloseAsync(
                            context,
                            entry.Node.Close!,
                            entry.Node.NodeId,
                            fileHandle,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    return (true, StatusCodes.BadSessionClosed);
                }
            }
            if (ServiceResult.IsBad(open))
            {
                return open.StatusCode == StatusCodes.BadInvalidState
                    ? (
                        true,
                        ServiceResult.Create(
                            StatusCodes.BadNodeIdExists,
                            $"Resource '{resourceId}' already contains document content."))
                    : (true, open);
            }
            output.Clear();
            output.Add(new Variant(entry!.Node.NodeId));
            output.Add(new Variant(entry.VersionId));
            output.Add(new Variant(fileHandle));
            return (true, ServiceResult.Good);
        }

        private async ValueTask<ServiceResult> OnGetOrCreateResourceAsync(
            string groupId,
            ISystemContext context,
            ArrayOf<Variant> input,
            List<Variant> output,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "GetOrCreateResource");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            string? resourceId = GetString(input, 0);
            string versionId = GetString(input, 1) ?? string.Empty;
            bool requestOpen = GetBool(input, 2, false);
            if (string.IsNullOrWhiteSpace(resourceId))
            {
                return StatusCodes.BadInvalidArgument;
            }
            (IXRegistryProjectionResource resource, bool created) = m_versionedStrategy is null
                ? await m_strategy.GetOrCreateResourceAsync(groupId, resourceId!, ct)
                    .ConfigureAwait(false)
                : await m_versionedStrategy.GetOrCreateResourceAsync(
                    groupId,
                    resourceId!,
                    versionId,
                    ct)
                    .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return await CompleteResourceOutputAsync(
                resource,
                requestOpen,
                context,
                output,
                created,
                ct)
                .ConfigureAwait(false);
        }

        private async ValueTask<ServiceResult> CompleteResourceOutputAsync(
            IXRegistryProjectionResource resource,
            bool requestOpen,
            ISystemContext context,
            List<Variant> output,
            bool? created,
            CancellationToken ct)
        {
            string groupId = resource.GroupId;
            string resourceId = resource.ResourceId;
            string versionId = resource.VersionId;

            // In versioned mode, ResourceNodeId identifies the exact VERSION.
            NodeId nodeId = m_versionedStrategy is not null
                ? VersionNodeId(groupId, resourceId, versionId)
                : ResourceNodeId(groupId, resourceId, versionId);

            uint fileHandle = 0;
            ResourceEntry? asynchronous = null;
            await m_gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (requestOpen && IsSessionClosing(context))
                {
                    return StatusCodes.BadSessionClosed;
                }
                if (requestOpen &&
                    m_groups.TryGetValue(groupId, out GroupEntry? group))
                {
                    ResourceEntry? entry = null;
                    if (m_versionedStrategy is not null)
                    {
                        if (group.LogicalResources.TryGetValue(
                            resourceId,
                            out LogicalResourceEntry? logical))
                        {
                            logical.Versions.TryGetValue(versionId, out entry);
                        }
                    }
                    else
                    {
                        group.Resources.TryGetValue(ResourceKey(resource), out entry);
                    }
                    if (entry?.File is not null)
                    {
                        if (entry.File is IXRegistryAsyncProjectedResourceFileHandleForwarder)
                        {
                            asynchronous = entry;
                        }
                        else
                        {
                            ServiceResult open = entry.File.TryOpenWriteHandle(context, out fileHandle);
                            if (ServiceResult.IsBad(open))
                            {
                                return open;
                            }
                        }
                    }
                }
            }
            finally
            {
                m_gate.Release();
            }
            if (asynchronous?.File is IXRegistryAsyncProjectedResourceFileHandleForwarder forwarder)
            {
                OpenMethodStateResult opened = await forwarder.ForwardOpenAsync(
                    context,
                    asynchronous.Node.Open!,
                    nodeId,
                    6,
                    ct).ConfigureAwait(false);
                if (ServiceResult.IsBad(opened.ServiceResult))
                {
                    return opened.ServiceResult;
                }
                fileHandle = opened.FileHandle;
                if (IsSessionClosing(context))
                {
                    await forwarder.ForwardCloseAsync(
                        context,
                        asynchronous.Node.Close!,
                        nodeId,
                        fileHandle,
                        CancellationToken.None)
                        .ConfigureAwait(false);
                    return StatusCodes.BadSessionClosed;
                }
            }

            output.Clear();
            output.Add(new Variant(nodeId));
            output.Add(new Variant(versionId));
            output.Add(new Variant(fileHandle));
            if (created is { } wasCreated)
            {
                output.Add(new Variant(wasCreated));
            }
            return ServiceResult.Good;
        }

        private async ValueTask<ServiceResult> OnDeleteGroupAsync(
            string groupId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "DeleteGroup");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            long? expectedEpoch = OptionalEpoch(input, 0);
            ServiceResult result = m_contextualDelete is not null
                ? await m_contextualDelete.DeleteGroupAsync(groupId, expectedEpoch, context, ct)
                    .ConfigureAwait(false)
                : await m_strategy.DeleteGroupAsync(groupId, expectedEpoch, ct).ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private ValueTask<ServiceResult> DeleteProjectedEntityAsync(
            string groupId,
            string resourceId,
            string versionId,
            bool deleteLogicalResource,
            long? expectedEpoch,
            ISystemContext context,
            CancellationToken ct)
        {
            return m_contextualDelete is not null
                ? m_contextualDelete.DeleteProjectedEntityAsync(
                    groupId, resourceId, versionId, deleteLogicalResource, expectedEpoch, context, ct)
                : m_versionedStrategy!.DeleteProjectedEntityAsync(
                    groupId, resourceId, versionId, deleteLogicalResource, expectedEpoch, ct);
        }

        private async ValueTask<ServiceResult> OnDeleteResourceAsync(
            ResourceState node,
            string groupId,
            string resourceId,
            string versionId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "DeleteResource");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            long? expectedEpoch = OptionalEpoch(input, 0);
            // Collection-backed logical Resources have their own Delete handler.
            bool deleteLogicalResource = m_strategy is not IXRegistryCollectionProjection &&
                m_resourcesByXid.TryGetValue(
                    ResourceSubject(groupId, resourceId),
                    out ResourceState? logicalResource) &&
                ReferenceEquals(logicalResource, node);
            ServiceResult result = m_versionedStrategy is null
                ? await m_strategy.DeleteResourceAsync(
                    groupId,
                    resourceId,
                    expectedEpoch,
                    ct)
                    .ConfigureAwait(false)
                : await DeleteProjectedEntityAsync(
                        groupId,
                        resourceId,
                        versionId,
                        deleteLogicalResource,
                        expectedEpoch,
                        context,
                        ct)
                    .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private void WireLabelsContainer(
            AttributesState? labels,
            Func<ISystemContext, ArrayOf<Variant>, CancellationToken, ValueTask<ServiceResult>> onAdd,
            Func<ISystemContext, ArrayOf<Variant>, CancellationToken, ValueTask<ServiceResult>> onRemove)
        {
            if (labels is null)
            {
                return;
            }
            labels.AddAddAttribute(m_context.SystemContext)
                .AddRemoveAttribute(m_context.SystemContext);
            ((MethodState?)labels.AddAttribute)?.OnCall = (c, call) =>
                onAdd(c.SystemContext, call.InputArguments, c.CancellationToken);
            ((MethodState?)labels.RemoveAttribute)?.OnCall = (c, call) =>
                onRemove(c.SystemContext, call.InputArguments, c.CancellationToken);
        }

        private async ValueTask SyncLabelPropertiesAsync(
            AttributesState labels,
            string basePath,
            ImmutableSortedDictionary<string, string> desired,
            CancellationToken ct)
        {
            ISystemContext context = m_context.SystemContext;
            var existing = new Dictionary<string, PropertyState<string>>(StringComparer.Ordinal);
            var children = new List<BaseInstanceState>();
            labels.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                if (child is PropertyState<string> property && property.BrowseName.Name is string name)
                {
                    existing[name] = property;
                }
            }

            foreach (KeyValuePair<string, string> label in desired)
            {
                if (existing.TryGetValue(label.Key, out PropertyState<string>? property))
                {
                    if (!string.Equals(property.Value, label.Value, StringComparison.Ordinal))
                    {
                        property.Value = label.Value;
                        property.ClearChangeMasks(context, includeChildren: false);
                    }
                    continue;
                }
                PropertyState<string> created = labels.AddAttribute_Placeholder(
                    context,
                    new QualifiedName(label.Key, m_context.ModelNamespaceIndex));
                created.NodeId = LabelNodeId(basePath, label.Key);
                created.Value = label.Value;
                await m_context.AddNodeAsync(created, ct).ConfigureAwait(false);
            }

            foreach (KeyValuePair<string, PropertyState<string>> stale in existing
                .Where(kv => !desired.ContainsKey(kv.Key)).ToList())
            {
                labels.RemoveChild(stale.Value);
                await m_context.DeleteNodeAsync(stale.Value.NodeId, ct).ConfigureAwait(false);
            }
        }

        private NodeId LabelNodeId(string basePath, string key)
        {
            return new NodeId($"{basePath}/labels/{key}", m_context.ModelNamespaceIndex);
        }

        private async ValueTask<ServiceResult> OnAddRegistryLabelAsync(
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "AddAttribute");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            ServiceResult result = await m_strategy
                .AddRegistryLabelAsync(
                    GetString(input, 0) ?? string.Empty,
                    GetString(input, 1) ?? string.Empty,
                    OptionalEpoch(input, 2),
                    ct)
                .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ServiceResult> OnRemoveRegistryLabelAsync(
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "RemoveAttribute");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            ServiceResult result = await m_strategy
                .RemoveRegistryLabelAsync(GetString(input, 0) ?? string.Empty, OptionalEpoch(input, 1), ct)
                .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ServiceResult> OnAddGroupLabelAsync(
            string groupId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "AddAttribute");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            ServiceResult result = await m_strategy
                .AddGroupLabelAsync(
                    groupId,
                    GetString(input, 0) ?? string.Empty,
                    GetString(input, 1) ?? string.Empty,
                    OptionalEpoch(input, 2),
                    ct)
                .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ServiceResult> OnRemoveGroupLabelAsync(
            string groupId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "RemoveAttribute");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            ServiceResult result = await m_strategy
                .RemoveGroupLabelAsync(
                    groupId,
                    GetString(input, 0) ?? string.Empty,
                    OptionalEpoch(input, 1),
                    ct)
                .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ServiceResult> OnAddResourceLabelAsync(
            string groupId,
            string resourceId,
            string versionId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "AddAttribute");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            ServiceResult result = m_versionedStrategy is null
                ? await m_strategy.AddResourceLabelAsync(
                    groupId,
                    resourceId,
                    GetString(input, 0) ?? string.Empty,
                    GetString(input, 1) ?? string.Empty,
                    OptionalEpoch(input, 2),
                    ct)
                    .ConfigureAwait(false)
                : await m_versionedStrategy.AddVersionLabelAsync(
                    groupId,
                    resourceId,
                    versionId,
                    GetString(input, 0) ?? string.Empty,
                    GetString(input, 1) ?? string.Empty,
                    OptionalEpoch(input, 2),
                    ct)
                    .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ServiceResult> OnRemoveResourceLabelAsync(
            string groupId,
            string resourceId,
            string versionId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "RemoveAttribute");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            ServiceResult result = m_versionedStrategy is null
                ? await m_strategy.RemoveResourceLabelAsync(
                    groupId,
                    resourceId,
                    GetString(input, 0) ?? string.Empty,
                    OptionalEpoch(input, 1),
                    ct)
                    .ConfigureAwait(false)
                : await m_versionedStrategy.RemoveVersionLabelAsync(
                    groupId,
                    resourceId,
                    versionId,
                    GetString(input, 0) ?? string.Empty,
                    OptionalEpoch(input, 1),
                    ct)
                    .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ServiceResult> OnAddResourceMetaLabelAsync(
            string groupId,
            string resourceId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "AddAttribute");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            if (m_versionedStrategy is null)
            {
                return StatusCodes.BadNotSupported;
            }
            ServiceResult result = await m_versionedStrategy.AddResourceMetaLabelAsync(
                groupId,
                resourceId,
                GetString(input, 0) ?? string.Empty,
                GetString(input, 1) ?? string.Empty,
                OptionalEpoch(input, 2),
                ct)
                .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private async ValueTask<ServiceResult> OnRemoveResourceMetaLabelAsync(
            string groupId,
            string resourceId,
            ISystemContext context,
            ArrayOf<Variant> input,
            CancellationToken ct)
        {
            ServiceResult access = m_context.CheckManagementAccess(context, "RemoveAttribute");
            if (ServiceResult.IsBad(access))
            {
                return access;
            }
            if (m_versionedStrategy is null)
            {
                return StatusCodes.BadNotSupported;
            }
            ServiceResult result = await m_versionedStrategy.RemoveResourceMetaLabelAsync(
                groupId,
                resourceId,
                GetString(input, 0) ?? string.Empty,
                OptionalEpoch(input, 1),
                ct)
                .ConfigureAwait(false);
            await ReconcileProjectionAsync(ct).ConfigureAwait(false);
            return result;
        }

        private NodeId GroupNodeId(string groupId)
        {
            return new NodeId(GroupNodeIdPath(groupId), m_context.ModelNamespaceIndex);
        }

        private QualifiedName EntityName(string identifier)
        {
            return new QualifiedName(identifier, m_strategy is IXRegistryCollectionProjection collections
                ? collections.EntityBrowseNameNamespaceIndex
                : m_context.ModelNamespaceIndex);
        }

        private BaseObjectState ResourceOwner(GroupState group)
        {
            return m_strategy is IXRegistryCollectionProjection collections
                ? collections.GetResourceCollection(group)
                : group;
        }

        private static void RemoveFromProjectionOwner(BaseInstanceState node)
        {
            NodeState owner = node.Parent ?? throw new InvalidOperationException("The projected node has no owner.");
            owner.RemoveChild(node);
        }

        private NodeId ResourceNodeId(
            string groupId,
            string resourceId,
            string versionId = "")
        {
            return new NodeId(
                ResourceNodeIdPath(groupId, resourceId, versionId),
                m_context.ModelNamespaceIndex);
        }

        private string GroupNodeIdPath(string groupId)
        {
            return $"{m_registryNodeIdPath}/groups/{groupId}";
        }

        private static string ResourceSubject(string groupId, string resourceId)
        {
            return $"/groups/{groupId}/resources/{resourceId}";
        }

        private string ResourceNodeIdPath(
            string groupId,
            string resourceId,
            string versionId = "")
        {
            string path = $"{m_registryNodeIdPath}/groups/{groupId}/resources/{resourceId}";
            return m_versionedStrategy is null
                ? path
                : $"{path}/versions/{versionId}";
        }

        private string ResourceMetaNodeIdPath(
            string groupId,
            string resourceId,
            string versionId)
        {
            return $"{ResourceNodeIdPath(groupId, resourceId, versionId)}/meta";
        }

        private NodeId LogicalResourceNodeId(string groupId, string resourceId)
        {
            return new NodeId(
                LogicalResourceNodeIdPath(groupId, resourceId),
                m_context.ModelNamespaceIndex);
        }

        private string LogicalResourceNodeIdPath(string groupId, string resourceId)
        {
            return $"{m_registryNodeIdPath}/groups/{groupId}/resources/{resourceId}";
        }

        private string LogicalResourceMetaNodeIdPath(string groupId, string resourceId)
        {
            return $"{LogicalResourceNodeIdPath(groupId, resourceId)}/meta";
        }

        private NodeId VersionsFolderNodeId(string groupId, string resourceId)
        {
            return new NodeId(
                VersionsFolderNodeIdPath(groupId, resourceId),
                m_context.ModelNamespaceIndex);
        }

        private string VersionsFolderNodeIdPath(string groupId, string resourceId)
        {
            return $"{m_registryNodeIdPath}/groups/{groupId}/resources/{resourceId}/versions";
        }

        private NodeId VersionNodeId(string groupId, string resourceId, string versionId)
        {
            return new NodeId(
                VersionNodeIdPath(groupId, resourceId, versionId),
                m_context.ModelNamespaceIndex);
        }

        private string VersionNodeIdPath(string groupId, string resourceId, string versionId)
        {
            return $"{m_registryNodeIdPath}/groups/{groupId}/resources/{resourceId}/versions/{versionId}";
        }

        private ResourceEntryKey ResourceKey(IXRegistryProjectionResource resource)
        {
            return new ResourceEntryKey(
                resource.ResourceId,
                m_versionedStrategy is null ? string.Empty : resource.VersionId);
        }

        private void WireMethod(
            BaseObjectState parent,
            string browseName,
            ListOutputMethodHandler handler)
        {
            ushort xRegistryNs = (ushort)m_context.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            MethodState? method =
                parent.FindChild(m_context.SystemContext, new QualifiedName(browseName, xRegistryNs)) as MethodState
                ?? parent.FindChild(
                    m_context.SystemContext,
                    new QualifiedName(browseName, m_context.ModelNamespaceIndex)) as MethodState;
            method?.OnCall = ToMethodCallHandler(handler);
        }

        /// <summary>
        /// Adapts a handler that fills an output list (pre-filled with the declared output
        /// defaults) to <see cref="MethodState.OnCall"/>.
        /// </summary>
        private static MethodCallHandler ToMethodCallHandler(ListOutputMethodHandler handler)
        {
            return async (context, call) =>
            {
                var output = new List<Variant>(call.OutputArguments);
                ServiceResult result = await handler(
                    context.SystemContext,
                    call.Method,
                    call.ObjectId,
                    call.InputArguments,
                    output,
                    context.CancellationToken).ConfigureAwait(false);
                for (int ii = 0; ii < output.Count && ii < call.OutputArguments.Length; ii++)
                {
                    call.OutputArguments[ii] = output[ii];
                }
                return result;
            };
        }

        /// <summary>
        /// A method handler that writes its outputs to a list.
        /// </summary>
        private delegate ValueTask<ServiceResult> ListOutputMethodHandler(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments,
            CancellationToken cancellationToken);

        private static string? GetString(ArrayOf<Variant> input, int index)
        {
            return index < input.Count && input[index].AsBoxedObject(Variant.BoxingBehavior.Legacy) is string s
                ? s : null;
        }

        private static bool GetBool(ArrayOf<Variant> input, int index, bool fallback)
        {
            return index < input.Count && input[index].AsBoxedObject(Variant.BoxingBehavior.Legacy) is bool b
                ? b : fallback;
        }

        private static long? OptionalEpoch(ArrayOf<Variant> input, int index)
        {
            if (index >= input.Count)
            {
                return null;
            }
            return input[index].AsBoxedObject(Variant.BoxingBehavior.Legacy) switch
            {
                uint u => u == 0 ? null : u,
                int i => i == 0 ? null : i,
                long l => l == 0 ? null : l,
                _ => null
            };
        }

        private List<XRegistryEventChange> DiffEventSnapshots(
            XRegistryProjectionEventSnapshot previous,
            XRegistryProjectionEventSnapshot current)
        {
            var changes = new List<XRegistryEventChange>();
            NodeId registryNodeId = m_registryNode!.NodeId;
            if (!previous.Labels.SequenceEqual(current.Labels))
            {
                changes.Add(
                    new XRegistryEventChange(
                        XRegistryEventKind.RegistryUpdated,
                        current.Xid,
                        registryNodeId,
                        current.Epoch,
                        Changed: ["epoch", "labels", "modifiedat"]));
            }

            var oldGroups =
                previous.Groups.ToDictionary(group => group.GroupId, StringComparer.Ordinal);
            var newGroups =
                current.Groups.ToDictionary(group => group.GroupId, StringComparer.Ordinal);

            foreach (XRegistryProjectionEventGroup oldGroup in previous.Groups
                .Where(group => !newGroups.ContainsKey(group.GroupId)))
            {
                foreach (XRegistryProjectionEventResource resource in oldGroup.Resources)
                {
                    foreach (XRegistryProjectionEventVersion version in resource.Versions)
                    {
                        changes.Add(
                            new XRegistryEventChange(
                                XRegistryEventKind.VersionDeleted,
                                version.Xid,
                                VersionSourceNode(version, resource)));
                    }
                    changes.Add(
                        new XRegistryEventChange(
                            XRegistryEventKind.ResourceDeleted,
                            resource.Xid,
                            ResourceSourceNode(resource)));
                }
                changes.Add(
                    new XRegistryEventChange(
                        XRegistryEventKind.GroupDeleted,
                        oldGroup.Xid,
                        GroupSourceNode(oldGroup)));
                AddRegistryCollectionUpdated(changes, current);
            }

            foreach (XRegistryProjectionEventGroup newGroup in current.Groups)
            {
                if (!oldGroups.TryGetValue(newGroup.GroupId, out XRegistryProjectionEventGroup? oldGroup))
                {
                    changes.Add(
                        new XRegistryEventChange(
                            XRegistryEventKind.GroupCreated,
                            newGroup.Xid,
                            GroupSourceNode(newGroup),
                            newGroup.Epoch));
                    if (DeprecatedFingerprint(newGroup) is not null)
                    {
                        changes.Add(
                            new XRegistryEventChange(
                                XRegistryEventKind.GroupDeprecated,
                                newGroup.Xid,
                                GroupSourceNode(newGroup)));
                    }
                    AddRegistryCollectionUpdated(changes, current);
                    foreach (XRegistryProjectionEventResource resource in newGroup.Resources)
                    {
                        AddCreatedResource(changes, newGroup, resource);
                    }
                    continue;
                }
                DiffGroup(changes, oldGroup, newGroup);
            }
            return RouteEventChanges(changes, previous, current);
        }

        private void DiffGroup(
            List<XRegistryEventChange> changes,
            XRegistryProjectionEventGroup previous,
            XRegistryProjectionEventGroup current)
        {
            var groupChanged = new List<string>();
            if (!previous.Labels.SequenceEqual(current.Labels))
            {
                groupChanged.Add("labels");
            }
            if (previous.Epoch != current.Epoch)
            {
                groupChanged.Add("epoch");
                groupChanged.Add("modifiedat");
            }
            string? previousDeprecated = DeprecatedFingerprint(previous);
            string? currentDeprecated = DeprecatedFingerprint(current);
            if (!string.Equals(
                previousDeprecated,
                currentDeprecated,
                StringComparison.Ordinal))
            {
                groupChanged.Add("deprecated");
                changes.Add(
                    new XRegistryEventChange(
                        currentDeprecated is not null
                            ? XRegistryEventKind.GroupDeprecated
                            : XRegistryEventKind.GroupUndeprecated,
                        current.Xid,
                        GroupSourceNode(current)));
            }

            var oldResources =
                previous.Resources.ToDictionary(resource => resource.ResourceId, StringComparer.Ordinal);
            var newResources =
                current.Resources.ToDictionary(resource => resource.ResourceId, StringComparer.Ordinal);
            foreach (XRegistryProjectionEventResource oldResource in previous.Resources
                .Where(resource => !newResources.ContainsKey(resource.ResourceId)))
            {
                foreach (XRegistryProjectionEventVersion version in oldResource.Versions)
                {
                    changes.Add(
                        new XRegistryEventChange(
                            XRegistryEventKind.VersionDeleted,
                            version.Xid,
                            VersionSourceNode(version, oldResource)));
                }
                changes.Add(
                    new XRegistryEventChange(
                        XRegistryEventKind.ResourceDeleted,
                        oldResource.Xid,
                        ResourceSourceNode(oldResource)));
                AddCollectionChanged(groupChanged, m_eventOptions!.ResourcesAttributeName);
            }
            foreach (XRegistryProjectionEventResource newResource in current.Resources)
            {
                if (!oldResources.TryGetValue(
                    newResource.ResourceId,
                    out XRegistryProjectionEventResource? oldResource))
                {
                    AddCreatedResource(changes, current, newResource);
                    AddCollectionChanged(groupChanged, m_eventOptions!.ResourcesAttributeName);
                }
                else
                {
                    DiffResource(changes, oldResource, newResource);
                }
            }
            if (groupChanged.Count > 0)
            {
                changes.Add(
                    new XRegistryEventChange(
                        XRegistryEventKind.GroupUpdated,
                        current.Xid,
                        GroupSourceNode(current),
                        current.Epoch,
                        Changed: [.. groupChanged]));
            }
        }

        private void AddCreatedResource(
            List<XRegistryEventChange> changes,
            XRegistryProjectionEventGroup group,
            XRegistryProjectionEventResource resource)
        {
            changes.Add(
                new XRegistryEventChange(
                    XRegistryEventKind.ResourceCreated,
                    resource.Xid,
                    ResourceSourceNode(resource),
                    resource.Epoch,
                    resource.MetaEpoch));
            if (DeprecatedFingerprint(resource) is not null)
            {
                changes.Add(
                    new XRegistryEventChange(
                        XRegistryEventKind.ResourceDeprecated,
                        resource.Xid,
                        ResourceSourceNode(resource)));
            }
            foreach (XRegistryProjectionEventVersion version in resource.Versions)
            {
                changes.Add(
                    new XRegistryEventChange(
                        XRegistryEventKind.VersionCreated,
                        version.Xid,
                        VersionSourceNode(version, resource),
                        version.Epoch));
            }
        }

        private void DiffResource(
            List<XRegistryEventChange> changes,
            XRegistryProjectionEventResource previous,
            XRegistryProjectionEventResource current)
        {
            var resourceChanged = new List<string>();
            if (!string.Equals(previous.Name, current.Name, StringComparison.Ordinal))
            {
                resourceChanged.Add("name");
            }
            if (!string.Equals(
                previous.Description,
                current.Description,
                StringComparison.Ordinal))
            {
                resourceChanged.Add("description");
            }
            if (!previous.Labels.SequenceEqual(current.Labels))
            {
                resourceChanged.Add("meta.labels");
            }
            if (previous.MetaEpoch != current.MetaEpoch)
            {
                resourceChanged.Add("meta.epoch");
                resourceChanged.Add("meta.modifiedat");
            }
            else if (previous.MetaModifiedAt != current.MetaModifiedAt)
            {
                resourceChanged.Add("meta.modifiedat");
            }
            string? previousDeprecated = DeprecatedFingerprint(previous);
            string? currentDeprecated = DeprecatedFingerprint(current);
            if (!string.Equals(
                previousDeprecated,
                currentDeprecated,
                StringComparison.Ordinal))
            {
                resourceChanged.Add("meta.deprecated");
                changes.Add(
                    new XRegistryEventChange(
                        currentDeprecated is not null
                            ? XRegistryEventKind.ResourceDeprecated
                            : XRegistryEventKind.ResourceUndeprecated,
                        current.Xid,
                        ResourceSourceNode(current)));
            }

            var oldVersions =
                previous.Versions.ToDictionary(version => version.VersionId, StringComparer.Ordinal);
            var newVersions =
                current.Versions.ToDictionary(version => version.VersionId, StringComparer.Ordinal);
            foreach (XRegistryProjectionEventVersion oldVersion in previous.Versions
                .Where(version => !newVersions.ContainsKey(version.VersionId)))
            {
                changes.Add(
                    new XRegistryEventChange(
                        XRegistryEventKind.VersionDeleted,
                        oldVersion.Xid,
                        VersionSourceNode(oldVersion, previous)));
                AddVersionCollectionChanged(resourceChanged);
            }
            foreach (XRegistryProjectionEventVersion newVersion in current.Versions)
            {
                if (!oldVersions.TryGetValue(
                    newVersion.VersionId,
                    out XRegistryProjectionEventVersion? oldVersion))
                {
                    changes.Add(
                        new XRegistryEventChange(
                            XRegistryEventKind.VersionCreated,
                            newVersion.Xid,
                            VersionSourceNode(newVersion, current),
                            newVersion.Epoch));
                    AddVersionCollectionChanged(resourceChanged);
                    continue;
                }
                List<string> versionChanged = ChangedKeys(
                    oldVersion.Attributes,
                    newVersion.Attributes);
                if (!oldVersion.Labels.SequenceEqual(newVersion.Labels))
                {
                    versionChanged.Add("labels");
                }
                if (oldVersion.Epoch != newVersion.Epoch)
                {
                    versionChanged.Add("epoch");
                    versionChanged.Add("modifiedat");
                }
                else if (oldVersion.ModifiedAt != newVersion.ModifiedAt)
                {
                    versionChanged.Add("modifiedat");
                }
                if (versionChanged.Count > 0)
                {
                    changes.Add(
                        new XRegistryEventChange(
                            XRegistryEventKind.VersionUpdated,
                            newVersion.Xid,
                            VersionSourceNode(newVersion, current),
                            newVersion.Epoch,
                            Changed: [.. versionChanged]));
                    if (string.Equals(
                        current.DefaultVersionId,
                        newVersion.VersionId,
                        StringComparison.Ordinal))
                    {
                        resourceChanged.AddRange(versionChanged);
                    }
                }
            }

            if (!string.Equals(
                previous.DefaultVersionId,
                current.DefaultVersionId,
                StringComparison.Ordinal))
            {
                resourceChanged.Add("meta.defaultversionid");
                AddDefaultVersionAttributes(resourceChanged, previous, previous.DefaultVersionId);
                AddDefaultVersionAttributes(resourceChanged, current, current.DefaultVersionId);
            }

            if (resourceChanged.Count > 0)
            {
                changes.Add(
                    new XRegistryEventChange(
                        XRegistryEventKind.ResourceUpdated,
                        current.Xid,
                        ResourceSourceNode(current),
                        current.Epoch,
                        current.MetaEpoch,
                        [.. resourceChanged]));
            }
        }

        private void AddRegistryCollectionUpdated(
            List<XRegistryEventChange> changes,
            XRegistryProjectionEventSnapshot current)
        {
            string attribute = m_eventOptions!.GroupsAttributeName;
            changes.Add(
                new XRegistryEventChange(
                    XRegistryEventKind.RegistryUpdated,
                    current.Xid,
                    m_registryNode!.NodeId,
                    current.Epoch,
                    Changed: [attribute, attribute + "count", "epoch", "modifiedat"]));
        }

        private List<XRegistryEventChange> RouteEventChanges(
            List<XRegistryEventChange> changes,
            XRegistryProjectionEventSnapshot previous,
            XRegistryProjectionEventSnapshot current)
        {
            for (int index = 0; index < changes.Count; index++)
            {
                XRegistryEventChange change = changes[index];
                NodeState notifier = ResolveEventNotifier(change, previous, current);
                changes[index] = change with
                {
                    SourceName = ResolveSourceName(change.Subject, previous, current),
                    Notifier = notifier
                };
            }
            return changes;
        }

        private NodeState ResolveEventNotifier(
            XRegistryEventChange change,
            XRegistryProjectionEventSnapshot previous,
            XRegistryProjectionEventSnapshot current)
        {
            if (change.Kind == XRegistryEventKind.GroupDeleted)
            {
                return m_registryNode!;
            }
            if (change.Kind == XRegistryEventKind.ResourceDeleted)
            {
                XRegistryProjectionEventResource? oldResource =
                    FindResourceBySubject(previous, change.Subject);
                if (oldResource is not null &&
                    m_groups.TryGetValue(oldResource.GroupId, out GroupEntry? group))
                {
                    return group.Node;
                }
                return m_registryNode!;
            }
            if (change.Kind == XRegistryEventKind.VersionDeleted)
            {
                XRegistryProjectionEventResource? oldResource =
                    FindVersionOwner(previous, change.Subject);
                if (oldResource is not null)
                {
                    // In versioned mode, route to the logical Resource node if it
                    // still exists (nearest surviving notifier ancestor).
                    if (m_versionedStrategy is not null &&
                        m_groups.TryGetValue(
                            oldResource.GroupId,
                            out GroupEntry? versGroup) &&
                        versGroup.LogicalResources.TryGetValue(
                            oldResource.ResourceId,
                            out LogicalResourceEntry? logical))
                    {
                        return logical.LogicalNode;
                    }

                    XRegistryProjectionEventResource? currentResource =
                        FindResourceBySubject(current, oldResource.Xid);
                    if (currentResource is not null &&
                        m_groups.TryGetValue(
                            currentResource.GroupId,
                            out GroupEntry? currentGroup) &&
                        FindResourceEntry(
                            currentGroup,
                            currentResource.ResourceId,
                            currentResource.DefaultVersionId) is { } resource)
                    {
                        return resource.Node;
                    }
                    if (m_groups.TryGetValue(oldResource.GroupId, out GroupEntry? survivingGroup))
                    {
                        return survivingGroup.Node;
                    }
                }
                return m_registryNode!;
            }

            NodeState? live = FindLiveNode(change.SourceNodeId);
            if (live is not null)
            {
                return live;
            }
            XRegistryProjectionEventResource? owner =
                FindVersionOwner(current, change.Subject) ??
                FindResourceBySubject(current, change.Subject);
            if (owner is not null &&
                m_groups.TryGetValue(owner.GroupId, out GroupEntry? groupEntry))
            {
                // In versioned mode, use the logical resource node for routing.
                if (m_versionedStrategy is not null &&
                    groupEntry.LogicalResources.TryGetValue(
                        owner.ResourceId,
                        out LogicalResourceEntry? logicalRes))
                {
                    return logicalRes.LogicalNode;
                }
                if (FindResourceEntry(
                    groupEntry,
                    owner.ResourceId,
                    owner.DefaultVersionId) is { } resourceEntry)
                {
                    return resourceEntry.Node;
                }
            }
            return m_registryNode!;
        }

        private ResourceEntry? FindResourceEntry(
            GroupEntry group,
            string resourceId,
            string? versionId)
        {
            if (m_versionedStrategy is null)
            {
                group.Resources.TryGetValue(
                    new ResourceEntryKey(resourceId, string.Empty),
                    out ResourceEntry? resource);
                return resource;
            }
            // In versioned mode, look in LogicalResources.
            if (group.LogicalResources.TryGetValue(
                resourceId,
                out LogicalResourceEntry? logical))
            {
                if (!string.IsNullOrEmpty(versionId) &&
                    logical.Versions.TryGetValue(versionId!, out ResourceEntry? version))
                {
                    return version;
                }
                return logical.Versions.Values.FirstOrDefault();
            }
            return null;
        }

        private NodeState? FindLiveNode(NodeId nodeId)
        {
            if (nodeId.IsNull)
            {
                return null;
            }
            if (m_registryNode?.NodeId == nodeId)
            {
                return m_registryNode;
            }
            foreach (GroupEntry group in m_groups.Values)
            {
                if (group.Node.NodeId == nodeId)
                {
                    return group.Node;
                }
                foreach (ResourceEntry resource in group.Resources.Values)
                {
                    if (resource.Node.NodeId == nodeId)
                    {
                        return resource.Node;
                    }
                }
                foreach (LogicalResourceEntry logical in group.LogicalResources.Values)
                {
                    if (logical.LogicalNode.NodeId == nodeId)
                    {
                        return logical.LogicalNode;
                    }
                    foreach (ResourceEntry version in logical.Versions.Values)
                    {
                        if (version.Node.NodeId == nodeId)
                        {
                            return version.Node;
                        }
                    }
                }
            }
            return null;
        }

        private static string ResolveSourceName(
            string subject,
            XRegistryProjectionEventSnapshot previous,
            XRegistryProjectionEventSnapshot current)
        {
            return FindSourceName(current, subject) ??
                FindSourceName(previous, subject) ??
                subject;
        }

        private static string? FindSourceName(
            XRegistryProjectionEventSnapshot snapshot,
            string subject)
        {
            foreach (XRegistryProjectionEventGroup group in snapshot.Groups)
            {
                if (string.Equals(group.Xid, subject, StringComparison.Ordinal))
                {
                    return group.SourceName ?? group.GroupId;
                }
                foreach (XRegistryProjectionEventResource resource in group.Resources)
                {
                    if (string.Equals(resource.Xid, subject, StringComparison.Ordinal))
                    {
                        return resource.SourceName ?? resource.ResourceId;
                    }
                    foreach (XRegistryProjectionEventVersion version in resource.Versions)
                    {
                        if (string.Equals(version.Xid, subject, StringComparison.Ordinal))
                        {
                            return version.SourceName ?? version.VersionId;
                        }
                    }
                }
            }
            return null;
        }

        private static XRegistryProjectionEventResource? FindResourceBySubject(
            XRegistryProjectionEventSnapshot snapshot,
            string subject)
        {
            return snapshot.Groups
                .SelectMany(group => group.Resources)
                .FirstOrDefault(
                    resource =>
                        string.Equals(resource.Xid, subject, StringComparison.Ordinal));
        }

        private static XRegistryProjectionEventResource? FindVersionOwner(
            XRegistryProjectionEventSnapshot snapshot,
            string subject)
        {
            return snapshot.Groups
                .SelectMany(group => group.Resources)
                .FirstOrDefault(
                    resource => resource.Versions.Any(
                        version =>
                            string.Equals(version.Xid, subject, StringComparison.Ordinal)));
        }

        private NodeId GroupSourceNode(XRegistryProjectionEventGroup group)
        {
            return group.SourceNodeId.IsNull
                ? GroupNodeId(group.GroupId)
                : group.SourceNodeId;
        }

        private NodeId ResourceSourceNode(XRegistryProjectionEventResource resource)
        {
            if (!resource.SourceNodeId.IsNull)
            {
                return resource.SourceNodeId;
            }
            // In versioned mode, Resource events use the logical Resource NodeId.
            return m_versionedStrategy is not null
                ? LogicalResourceNodeId(resource.GroupId, resource.ResourceId)
                : ResourceNodeId(
                    resource.GroupId,
                    resource.ResourceId,
                    resource.DefaultVersionId ?? string.Empty);
        }

        private NodeId VersionSourceNode(
            XRegistryProjectionEventVersion version,
            XRegistryProjectionEventResource resource)
        {
            if (!version.SourceNodeId.IsNull)
            {
                return version.SourceNodeId;
            }
            // In versioned mode, Version events use the exact Version NodeId.
            return m_versionedStrategy is not null
                ? VersionNodeId(resource.GroupId, resource.ResourceId, version.VersionId)
                : ResourceNodeId(
                    resource.GroupId,
                    resource.ResourceId,
                    version.VersionId);
        }

        private static List<string> ChangedKeys(
            ImmutableSortedDictionary<string, string> previous,
            ImmutableSortedDictionary<string, string> current)
        {
            return [.. previous.Keys.Concat(current.Keys)
                .Distinct(StringComparer.Ordinal)
                .Where(
                    key =>
                        !previous.TryGetValue(key, out string? oldValue) ||
                        !current.TryGetValue(key, out string? newValue) ||
                        !string.Equals(oldValue, newValue, StringComparison.Ordinal))];
        }

        private static string? DeprecatedFingerprint(XRegistryProjectionEventGroup group)
        {
            return CanonicalDeprecatedFingerprint(group.Deprecation) ??
                (group.Deprecated ? "true" : null);
        }

        private static string? DeprecatedFingerprint(
            XRegistryProjectionEventResource resource)
        {
            return CanonicalDeprecatedFingerprint(resource.Deprecation) ??
                (resource.Deprecated ? "true" : null);
        }

        private static string? CanonicalDeprecatedFingerprint(
            XRegistryProjectionDeprecation? deprecation)
        {
            if (deprecation is null)
            {
                return null;
            }
            return string.Concat(
                deprecation.CanonicalValue,
                "\u001f",
                string.Join(
                    "\u001e",
                    deprecation.Details.Select(pair => $"{pair.Key}\u001d{pair.Value}")));
        }

        private static void AddCollectionChanged(List<string> changed, string attribute)
        {
            changed.Add(attribute);
            changed.Add(attribute + "count");
            changed.Add("epoch");
            changed.Add("modifiedat");
        }

        private static void AddVersionCollectionChanged(List<string> changed)
        {
            changed.Add("meta.epoch");
            changed.Add("meta.modifiedat");
            changed.Add("versions");
            changed.Add("versionscount");
        }

        private static void AddDefaultVersionAttributes(
            List<string> changed,
            XRegistryProjectionEventResource resource,
            string? versionId)
        {
            XRegistryProjectionEventVersion? version = resource.Versions
                .FirstOrDefault(
                    candidate =>
                        string.Equals(candidate.VersionId, versionId, StringComparison.Ordinal));
            if (version is not null)
            {
                changed.Add("versionid");
                changed.Add("xid");
                changed.Add("epoch");
                changed.Add("isdefault");
                if (version.CreatedAt != default)
                {
                    changed.Add("createdat");
                }
                if (version.ModifiedAt != default)
                {
                    changed.Add("modifiedat");
                }
                if (!version.Labels.IsEmpty)
                {
                    changed.Add("labels");
                }
                changed.AddRange(version.Attributes.Keys);
            }
        }

        private sealed class GroupEntry
        {
            public GroupEntry(GroupState node)
            {
                Node = node;
            }

            public GroupState Node { get; }

            /// <summary>
            /// Flat-mode resources (non-versioned strategy) keyed by (ResourceId, "").
            /// </summary>
            public Dictionary<ResourceEntryKey, ResourceEntry> Resources { get; } = [];

            /// <summary>
            /// Versioned-mode logical resources keyed by ResourceId.
            /// Each entry contains the logical Resource node, its Versions folder
            /// and the per-version entries underneath.
            /// </summary>
            public Dictionary<string, LogicalResourceEntry> LogicalResources { get; } =
                new(StringComparer.Ordinal);
        }

        private readonly record struct ResourceEntryKey(string ResourceId, string VersionId);

        private sealed class ResourceEntry
        {
            public ResourceEntry(
                ResourceState node,
                IXRegistryProjectedResourceFile? file,
                string groupId,
                string resourceId,
                string versionId,
                string xid)
            {
                Node = node;
                File = file;
                GroupId = groupId;
                ResourceId = resourceId;
                VersionId = versionId;
                Xid = xid;
            }

            public ResourceState Node { get; }
            public IXRegistryProjectedResourceFile? File { get; }
            public string GroupId { get; }
            public string ResourceId { get; }
            public string VersionId { get; }
            public string Xid { get; }

            /// <summary>
            /// The <see cref="IXRegistryProjectionResourceChangeToken.ChangeToken"/> last
            /// reconciled into <see cref="Node"/>, or <c>null</c> when it must be reconciled.
            /// </summary>
            public object? AppliedChangeToken { get; set; }
        }

        /// <summary>
        /// A file handle pinned by the logical Resource's file forwarding: the
        /// underlying forwarder/handle pair on the exact Version that was the
        /// resolved default at Open time, that Version's node (used for Session cleanup),
        /// and the session that opened it (so a different session's Close cannot
        /// remove this pin before the underlying manager gets a chance to reject
        /// it — see <see cref="SessionIdOf"/>).
        /// </summary>
        private readonly record struct PinnedFileHandle(
            IXRegistryProjectedResourceFileHandleForwarder Forwarder,
            ResourceState VersionNode,
            uint UnderlyingHandle,
            NodeId SessionId);

        /// <summary>
        /// A logical Resource node with its Versions folder and per-version entries.
        /// Used only when a versioned strategy is active.
        /// </summary>
        private sealed class LogicalResourceEntry
        {
            public LogicalResourceEntry(
                ResourceState logicalNode,
                ResourceVersionsState versionsFolder,
                string groupId,
                string resourceId)
            {
                LogicalNode = logicalNode;
                VersionsFolder = versionsFolder;
                GroupId = groupId;
                ResourceId = resourceId;
            }

            public ResourceState LogicalNode { get; }
            public ResourceVersionsState VersionsFolder { get; }
            public string GroupId { get; }
            public string ResourceId { get; }

            /// <summary>
            /// The change token shared by every Version last reconciled into this logical
            /// Resource subtree, or <c>null</c> when it must be reconciled.
            /// </summary>
            public object? AppliedChangeToken { get; set; }

            /// <summary>
            /// The exact Version entries under this logical Resource's Versions
            /// folder, keyed by VersionId. A <see cref="ConcurrentDictionary{TKey,TValue}"/>
            /// because the logical Resource's forwarded Open/Read/Write/Close/
            /// GetPosition/SetPosition handlers read this collection directly from
            /// OPC UA method-call dispatch threads, outside the engine's
            /// reconciliation gate, while reconciliation mutates it under that gate
            /// from a different thread/call. A plain <see cref="Dictionary{TKey,TValue}"/>
            /// is not safe for that concurrent read/write pattern.
            /// </summary>
            public ConcurrentDictionary<string, ResourceEntry> Versions { get; } =
                new(StringComparer.Ordinal);

            /// <summary>
            /// Tracks file handles opened via the logical Resource's <c>Open</c>
            /// method, keyed by an engine-allocated synthetic handle unique within
            /// this logical Resource. Each entry pins the exact Version file-manager
            /// (and its node, for Session cleanup) that was the resolved
            /// default at <c>Open</c> time. A synthetic handle is required because
            /// every Version's own file manager allocates its underlying handles
            /// independently starting from 1, so two different Versions opened
            /// through the logical Resource (e.g. across a default switch) can
            /// otherwise produce the same underlying handle number; keying this
            /// collection by that raw number alone would let a later Open silently
            /// overwrite an earlier pin for a different Version, misrouting or
            /// closing the wrong one. The entry is removed on <c>Close</c>.
            /// </summary>
            public ConcurrentDictionary<uint, PinnedFileHandle> PinnedHandles { get; } =
                new();

            private long m_nextPinnedHandle;

            /// <summary>
            /// Allocates a new engine-owned synthetic file handle, unique within this
            /// logical Resource, that never collides with any underlying Version's
            /// own handle numbering.
            /// </summary>
            public uint AllocatePinnedHandle()
            {
                return unchecked((uint)Interlocked.Increment(ref m_nextPinnedHandle));
            }
        }

        private readonly XRegistryProjectionContext m_context;
        private readonly IXRegistryProjectionStrategy m_strategy;
        private readonly IXRegistryVersionedProjectionStrategy? m_versionedStrategy;
        private readonly IXRegistryProjectionContextualDelete? m_contextualDelete;
        private readonly IXRegistryProjectionGenerationProvider? m_generationProvider;
        private readonly XRegistryServerOptions? m_eventOptions;
        private readonly string m_registryNodeIdPath;
        private readonly SemaphoreSlim m_gate = new(1, 1);
        private readonly Lock m_fileHandlesGate = new();
        private readonly Dictionary<string, GroupEntry> m_groups = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ResourceState> m_resourcesByXid = new(StringComparer.Ordinal);
        private readonly HashSet<ulong> m_reportedTransitions = [];
        private readonly Queue<ulong> m_reportedTransitionOrder = [];
        private BaseObjectState? m_registryNode;
        private XRegistryEventEmitter? m_eventEmitter;
        private XRegistryProjectionEventSnapshot? m_previousEventSnapshot;
        private long m_latestProjectionSequence = -1;
        private bool m_disposed;
    }
}
