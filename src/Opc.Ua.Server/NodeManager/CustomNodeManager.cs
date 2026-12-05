// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.NodeManager;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A sample implementation of the INodeManager interface.
    /// </summary>
    /// <remarks>
    /// This node manager is a base class used in multiple samples. It implements the INodeManager
    /// interface and allows sub-classes to override only the methods that they need. This example
    /// is not part of the SDK because most real implementations of a INodeManager will need to
    /// modify the behavior of the base class.
    /// </remarks>
#if NET5_0_OR_GREATER
    [Obsolete(SyncNodeManagerDeprecation.CustomNodeManager2,
        DiagnosticId = SyncNodeManagerDeprecation.DiagnosticId,
        UrlFormat = SyncNodeManagerDeprecation.UrlFormat)]
#else
    [Obsolete(SyncNodeManagerDeprecation.CustomNodeManager2)]
#endif
    public partial class CustomNodeManager2 :
        INodeManager3,
        INodeIdFactory,
        IDisposable,
        IAsyncDisposable,
        ILocalAddressSpaceSource,
        INodeManagerMonitoredItemSource,
        INodeManagerOverrideBrowseCapability
    {
        /// <inheritdoc/>
        bool INodeManagerOverrideBrowseCapability.SupportsOverrideBrowse(ArrayOf<NodeId> targets)
        {
            return OverrideNodeBrowser.Supports(targets);
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected CustomNodeManager2(
            IServerInternal server,
            params string[] namespaceUris)
            : this(server, null!, false, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected CustomNodeManager2(
            IServerInternal server,
            ILogger logger,
            params string[] namespaceUris)
            : this(server, null!, logger, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected CustomNodeManager2(
            IServerInternal server,
            ApplicationConfiguration configuration,
            params string[] namespaceUris)
            : this(server, configuration, false, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected CustomNodeManager2(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            params string[] namespaceUris)
            : this(server, configuration, false, logger, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected CustomNodeManager2(
            IServerInternal server,
            ApplicationConfiguration configuration,
            bool useSamplingGroups,
            params string[] namespaceUris)
            : this(
                  server,
                  configuration,
                  useSamplingGroups,
                  server.Telemetry.CreateLogger<CustomNodeManager2>(),
                  namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        protected CustomNodeManager2(
            IServerInternal server,
            ApplicationConfiguration? configuration,
            bool useSamplingGroups,
            ILogger logger,
            params string[] namespaceUris)
        {
            // set defaults.
            MaxQueueSize = 1000;
            MaxDurableQueueSize = 200000; //default value in deprecated Conformance Unit Subscription Durable StorageLevel High

            if (configuration?.ServerConfiguration != null)
            {
                MaxQueueSize = (uint)configuration.ServerConfiguration.MaxNotificationQueueSize;
                MaxDurableQueueSize = (uint)configuration.ServerConfiguration
                    .MaxDurableNotificationQueueSize;
                MinSupportedSamplingInterval = configuration.ServerConfiguration.MinSupportedSamplingInterval;
            }

            // save a reference to the UA server instance that owns the node manager.
            Server = server;
            m_logger = logger;

            // all operations require information about the system
            SystemContext = Server.DefaultSystemContext.Copy();

            // the node id factory assigns new node ids to new nodes.
            // the strategy used by a NodeManager depends on what kind of information it provides.
            SystemContext.NodeIdFactory = this;

            // add the uris to the server's namespace table and cache the indexes.
            ushort[] namespaceIndexes = [];
            if (namespaceUris != null)
            {
                namespaceIndexes = new ushort[namespaceUris.Length];

                for (int ii = 0; ii < namespaceUris.Length; ii++)
                {
                    namespaceIndexes[ii] = Server.NamespaceUris.GetIndexOrAppend(namespaceUris[ii]);
                }
            }

            // add the table of namespaces that are used by the NodeManager.
            m_namespaceUris = namespaceUris;
            m_namespaceIndexes = namespaceIndexes;

            // identity checks against MonitoredItem.NodeManager require every item created by
            // this NodeManager to share one async adapter instance.
            m_asyncNodeManager = this.ToAsyncNodeManager();

            // create a monitored item manager that owns sampling groups / monitoredNodes
            if (useSamplingGroups)
            {
                m_monitoredItemManager = new SamplingGroupMonitoredItemManager(
                    m_asyncNodeManager,
                    server,
                    configuration!);
            }
            else
            {
                m_monitoredItemManager = new MonitoredNodeMonitoredItemManager(m_asyncNodeManager, server);
            }

            PredefinedNodes = [];
        }

        /// <summary>
        /// Stops operation admission and starts releasing owned resources.
        /// </summary>
        /// <remarks>
        /// Admitted operations retain their resources until they return, including callbacks outside the node lock.
        /// Use <see cref="DisposeAsync"/> to await cleanup and observe failures without blocking a sampling worker.
        /// </remarks>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Stops admission and waits for admitted operations before releasing owned resources.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            try
            {
                Dispose();
            }
            finally
            {
                BeginDisposal();
            }
            await m_disposalCompleted.Task.ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Closes operation admission and initiates cleanup when disposing managed resources.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                BeginDisposal();
            }
        }

        private void BeginDisposal()
        {
            lock (m_operationLifetimeLock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                if (m_operationCount == 0)
                {
                    m_operationsDrained.TrySetResult(true);
                }
            }
            _ = DisposeOwnedResourcesAsync();
        }

        /// <summary>
        /// Checks that the user may run a history operation on a variable: the effective
        /// user access level of the variable must include the operation. An operation on
        /// an Annotations property is routed to the annotations of the parent variable,
        /// so the user access level, role permissions and access restrictions of that
        /// variable apply in addition to those of the property.
        /// </summary>
        private ServiceResult ValidateHistoryVariableAccess(
            ServerSystemContext context,
            BaseVariableState variable,
            byte requiredAccessLevel,
            PermissionType requiredPermission)
        {
            ServiceResult access = HistorianDispatcher.ValidateUserAccessLevel(
                context, variable, requiredAccessLevel);
            if (ServiceResult.IsBad(access))
            {
                return access;
            }

            if (!HistorianDispatcher.IsAnnotationsProperty(variable) ||
                HistorianDispatcher.GetAnnotationsParent(variable) is not { } parent)
            {
                return ServiceResult.Good;
            }

            access = HistorianDispatcher.ValidateUserAccessLevel(context, parent, requiredAccessLevel);
            if (ServiceResult.IsBad(access))
            {
                return access;
            }

            if (context.OperationContext is not { } operationContext)
            {
                return ServiceResult.Good;
            }

            var metadata = new NodeMetadata(parent, parent.NodeId)
            {
                IsPartOfTypeHierarchy = parent.IsPartOfTypeHierarchy
            };
            SetAccessAndRolePermissions(ReadValidationAttributes(context, parent), metadata);
            try
            {
                SetDefaultPermissions(context, parent, metadata);
            }
            catch (ServiceResultException error)
            {
                return error.Result;
            }
            ServiceResult result = MasterNodeManager.ValidateRolePermissions(
                Server, operationContext, metadata, requiredPermission);
            return ServiceResult.IsBad(result)
                ? result
                : MasterNodeManager.ValidateAccessRestrictions(operationContext, metadata, requiredPermission);
        }

        /// <summary>
        /// Applies the access checks of an Annotations property to the handles whose
        /// node was not known when the request was scanned. A handle that resolves to
        /// an Annotations property the user may not access is removed from the nodes
        /// to process, so that it never reaches a history hook or provider.
        /// </summary>
        /// <param name="context">The system context of the operation.</param>
        /// <param name="deferred">The handles without a node; may be null.</param>
        /// <param name="nodesToUpdate">The update details, or default for a history read.</param>
        /// <param name="errors">The operation results.</param>
        /// <param name="nodesToProcess">The handles passed on to the history hooks.</param>
        /// <param name="cache">The node cache of the operation.</param>
        private void ValidateDeferredAnnotationsAccess(
            ServerSystemContext context,
            List<NodeHandle>? deferred,
            ArrayOf<HistoryUpdateDetails> nodesToUpdate,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            if (deferred == null)
            {
                return;
            }

            bool isUpdate = !nodesToUpdate.IsNull;
            foreach (NodeHandle handle in deferred)
            {
                NodeState? source;
                try
                {
                    source = ValidateNode(context, handle, cache);
                }
                catch (ServiceResultException exception)
                {
                    // a handle that could not be resolved was not checked: it must
                    // not reach a history hook that may resolve it on a second try.
                    errors[handle.Index] = new ServiceResult(exception);
                    nodesToProcess.Remove(handle);
                    continue;
                }

                if (source == null)
                {
                    // same for a handle that resolves to no node: the error set
                    // when the request was scanned (BadNodeIdUnknown) stands.
                    nodesToProcess.Remove(handle);
                    continue;
                }

                if (source is not BaseVariableState variable ||
                    !HistorianDispatcher.IsAnnotationsProperty(variable))
                {
                    continue;
                }

                ServiceResult access = ValidateHistoryVariableAccess(
                    context,
                    variable,
                    isUpdate ? AccessLevels.HistoryWrite : AccessLevels.HistoryRead,
                    isUpdate
                        ? MasterNodeManager.DetermineHistoryAccessPermission(nodesToUpdate[handle.Index])
                        : PermissionType.ReadHistory);
                if (ServiceResult.IsBad(access))
                {
                    errors[handle.Index] = access;
                    nodesToProcess.Remove(handle);
                }
            }
        }

        /// <summary>
        /// Creates the NodeId for the specified node.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="node">The node.</param>
        /// <returns>The new NodeId.</returns>
        public virtual NodeId New(ISystemContext context, NodeState node)
        {
            return node.NodeId;
        }

        /// <inheritdoc/>
        ILocalAddressSpace ILocalAddressSpaceSource.CreateLocalAddressSpace()
        {
            return new PredefinedNodesAddressSpace(
                SystemContext,
                PredefinedNodes,
                AddPredefinedNodeForLocalAddressSpaceAsync,
                (nodeId, cancellationToken) => new ValueTask<bool>(DeleteNode(SystemContext, nodeId)));
        }

        /// <summary>
        /// Completes runtime node registration before awaiting recovery in this manager's stable slot.
        /// </summary>
        /// <param name="node">The node and children to register.</param>
        /// <param name="cancellationToken">Cancels registration or the recovery operation.</param>
        private async ValueTask AddPredefinedNodeForLocalAddressSpaceAsync(
            NodeState node,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            AddPredefinedNode(SystemContext, node);
            await RecoverRegisteredSubtreeAsync(SystemContext, node, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Recovers only targets in the completed registration, including its active child nodes.
        /// </summary>
        /// <param name="context">The registration context used to enumerate children.</param>
        /// <param name="node">The root of the completed registration.</param>
        /// <param name="cancellationToken">Cancels the recovery operation.</param>
        private async ValueTask RecoverRegisteredSubtreeAsync(
            ISystemContext context,
            NodeState node,
            CancellationToken cancellationToken)
        {
            if (NodeManagerGenerationRegistry.Of(Server).GetHost(m_asyncNodeManager, out _) is { } recovery)
            {
                var nodeIds = new HashSet<NodeId>(NodeIdComparer.Default);
                var pending = new Stack<NodeState>();
                pending.Push(node);
                while (pending.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    NodeState current = pending.Pop();
                    if (!nodeIds.Add(current.NodeId))
                    {
                        continue;
                    }
                    if (!PredefinedNodes.TryGetValue(current.NodeId, out NodeState? active))
                    {
                        throw new InvalidOperationException(
                            $"The registration did not index node '{current.NodeId}'.");
                    }
                    var children = new List<BaseInstanceState>();
                    active.GetChildren(context, children);
                    foreach (BaseInstanceState child in children)
                    {
                        pending.Push(child);
                    }
                }
                await recovery.ResolveUnresolvedSourcesAsync(
                    m_asyncNodeManager, nodeIds, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Acquires the lock on the node manager.
        /// </summary>
        public object Lock { get; } = new object();

        /// <summary>
        /// Gets the server that the node manager belongs to.
        /// </summary>
        public IServerInternal Server { get; }

        /// <summary>
        /// The default context to use.
        /// </summary>
        public ServerSystemContext SystemContext { get; }

        /// <summary>
        /// Gets the default index for the node manager's namespace.
        /// </summary>
        public ushort NamespaceIndex => m_namespaceIndexes[0];

        /// <summary>
        /// Gets the namespace indexes owned by the node manager.
        /// </summary>
        /// <value>The namespace indexes.</value>
        public IReadOnlyList<ushort> NamespaceIndexes => m_namespaceIndexes;

        /// <summary>
        /// Gets or sets the maximum size of a monitored item queue.
        /// </summary>
        /// <value>The maximum size of a monitored item queue.</value>
        public uint MaxQueueSize { get; set; }

        /// <summary>
        /// Gets or sets the maximum size of a durable monitored item queue.
        /// </summary>
        /// <value>The maximum size of a durable monitored item queue.</value>
        public uint MaxDurableQueueSize { get; set; }

        /// <summary>
        /// Gets or sets the minimum sampling interval supported by the server (in milliseconds).
        /// </summary>
        /// <value>The minimum supported sampling interval.</value>
        /// <remarks>
        /// Applied as a lower bound when the sampling interval of a monitored item is revised.
        /// Nodes that declare a MinimumSamplingInterval of
        /// <see cref="MinimumSamplingIntervals.Continuous"/> report by exception and are not
        /// bound by this value.
        /// </remarks>
        public double MinSupportedSamplingInterval { get; set; }

        /// <summary>
        /// The root for the alias assigned to the node manager.
        /// </summary>
        public string AliasRoot { get; set; } = null!;

        /// <summary>
        /// The predefined nodes managed by the node manager.
        /// </summary>
        protected PredefinedNodeDictionary PredefinedNodes { get; }

        /// <summary>
        /// The root notifiers for the node manager.
        /// </summary>
        protected List<NodeState> RootNotifiers { get; private set; } = null!;

        /// <summary>
        /// Gets the table of nodes being monitored.
        /// </summary>
        protected NodeIdDictionary<MonitoredNode2> MonitoredNodes
            => m_monitoredItemManager.MonitoredNodes;

        /// <summary>
        /// Gets the table of monitored items managed by the node manager.
        /// </summary>
        protected ConcurrentDictionary<uint, IMonitoredItem> MonitoredItems
            => m_monitoredItemManager.MonitoredItems;

        /// <inheritdoc/>
        Func<CancellationToken, ValueTask>? INodeManagerMonitoredItemSource.GetNotificationDrain(NodeId nodeId)
        {
            using (BeginNodeManagerOperation())
            {
                lock (Lock)
                {
                    return m_monitoredItemManager.GetNotificationDrain(nodeId);
                }
            }
        }

        /// <inheritdoc/>
        ValueTask<ServiceResult> INodeManagerMonitoredItemSource.ValidateSourceAsync(
            IMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ServiceResult result;
            using (BeginNodeManagerOperation())
            {
                result = ValidateMonitoredItemSource(monitoredItem);
            }
            return new ValueTask<ServiceResult>(result);
        }

        /// <inheritdoc/>
        async ValueTask<ServiceResult> INodeManagerMonitoredItemSource.ReleaseSourceAsync(
            IMonitoredItem monitoredItem,
            long sourceRevision,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ServiceResult result;
            using (BeginNodeManagerOperation())
            {
                NodeManagerGeneration generation = monitoredItem is IMonitoredItemGenerationBinding binding
                    ? MasterNodeManager.GetItemSourceGeneration(Server, this.ToAsyncNodeManager(), binding)
                    : MasterNodeManager.GetSourceGeneration(Server, this.ToAsyncNodeManager());
                await generation
                    .CompleteSourceReleasesAsync(monitoredItem, cancellationToken).ConfigureAwait(false);
                result = ReleaseMonitoredItemSource(monitoredItem, sourceRevision);
            }
            return result;
        }

        private ServiceResult ReleaseMonitoredItemSource(IMonitoredItem monitoredItem, long sourceRevision)
        {
            if (monitoredItem is not ISampledDataChangeMonitoredItem sampledMonitoredItem ||
                m_monitoredItemManager is not IMonitoredItemSourceManager lifecycle ||
                monitoredItem is not IMonitoredItemGenerationBinding binding)
            {
                return StatusCodes.BadNotSupported;
            }

            ServerSystemContext context = SystemContext.Copy(new OperationContext(monitoredItem));
            NodeManagerGeneration generation =
                MasterNodeManager.GetItemSourceGeneration(Server, this.ToAsyncNodeManager(), binding);
            MonitoredItemSourceSnapshot source;
            MonitoredNode2? monitoredNode;
            NodeState? eventSource;
            bool providerReleased;
            ServiceResult result;
            lock (Lock)
            {
                source = binding.CaptureSource();
                if (source.Revision != sourceRevision ||
                    source.Generation is not null && !source.Generation.Identifies(generation))
                {
                    return ServiceResult.Good;
                }
                bool isEvent =
                    (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) != 0;
                monitoredNode = isEvent ? source.Handle?.MonitoredNode : null;
                eventSource = isEvent ? source.Handle?.Node : null;
                bool changed;
                (result, changed) = lifecycle.ReleaseSource(
                    context,
                    sampledMonitoredItem,
                    sourceRevision,
                    RemoveNodeFromComponentCache);
                if (ServiceResult.IsBad(result) || !changed)
                {
                    return result;
                }
                providerReleased = monitoredNode is null || eventSource is null;
                if (!providerReleased)
                {
                    eventSource!.SetAreEventsMonitored(context, false, true);
                }
            }

            try
            {
                CompleteSourceRelease();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var compensationFailures = new List<Exception>();
                MonitoredNode2? restoredNode = null;
                bool restoredNative = false;
                lock (Lock)
                {
                    MonitoredItemSourceSnapshot current = binding.CaptureSource();
                    if (!providerReleased && source.Handle is not null &&
                        current.Revision == source.Revision && current.Generation is null &&
                        !binding.IsRemoved && !MonitoredItems.ContainsKey(monitoredItem.Id))
                    {
                        try
                        {
                            (ServiceResult restoreResult, bool restored) = lifecycle.AdoptSource(
                                context,
                                source.Handle,
                                sampledMonitoredItem,
                                AddNodeToComponentCache,
                                RemoveNodeFromComponentCache,
                                source.Revision);
                            if (ServiceResult.IsBad(restoreResult))
                            {
                                compensationFailures.Add(new ServiceResultException(restoreResult));
                            }
                            else if (restored)
                            {
                                restoredNative = true;
                                eventSource!.SetAreEventsMonitored(context, true, true);
                                restoredNode = source.Handle.MonitoredNode;
                            }
                        }
                        catch (Exception compensationException) when (
                            compensationException is not OutOfMemoryException)
                        {
                            compensationFailures.Add(compensationException);
                        }
                    }
                }
                if (restoredNode is not null)
                {
                    try
                    {
                        OnSubscribeToEvents(context, restoredNode, false);
                    }
                    catch (Exception compensationException) when (
                        compensationException is not OutOfMemoryException)
                    {
                        compensationFailures.Add(compensationException);
                    }
                }
                if (!restoredNative)
                {
                    generation.RetainSourceRelease(monitoredItem, source.Revision, _ =>
                    {
                        CompleteSourceRelease();
                        return default;
                    });
                }
                if (compensationFailures.Count > 0)
                {
                    compensationFailures.Insert(0, ex);
                    throw new AggregateException(
                        "Event monitored-item detachment and compensation both failed.",
                        compensationFailures);
                }
                throw;
            }
            return result;

            void CompleteSourceRelease()
            {
                lock (Lock)
                {
                    MonitoredItemSourceSnapshot current = binding.CaptureSource();
                    if (current.Generation?.Identifies(generation) == true &&
                        current.Revision != source.Revision &&
                        MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? nativeItem) &&
                        ReferenceEquals(nativeItem, monitoredItem))
                    {
                        return;
                    }
                }
                if (!providerReleased)
                {
                    OnSubscribeToEvents(context, monitoredNode!, true);
                    providerReleased = true;
                }
            }
        }

        /// <inheritdoc/>
        async ValueTask<ServiceResult> INodeManagerMonitoredItemSource.AdoptSourceAsync(
            IMonitoredItem monitoredItem,
            MonitoredItemAdoption adoption,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ServiceResult result;
            using (BeginNodeManagerOperation())
            {
                NodeManagerGeneration generation = monitoredItem is IMonitoredItemGenerationBinding binding
                    ? MasterNodeManager.GetItemSourceGeneration(Server, this.ToAsyncNodeManager(), binding)
                    : MasterNodeManager.GetSourceGeneration(Server, this.ToAsyncNodeManager());
                await generation
                    .CompleteSourceReleasesAsync(monitoredItem, cancellationToken).ConfigureAwait(false);
                result = AdoptMonitoredItemSource(monitoredItem, adoption);
            }
            return result;
        }

        private ServiceResult ValidateMonitoredItemSource(IMonitoredItem monitoredItem)
        {
            if (monitoredItem is not ISampledDataChangeMonitoredItem sampledMonitoredItem ||
                m_monitoredItemManager is not IMonitoredItemSourceManager)
            {
                return StatusCodes.BadNotSupported;
            }

            ServerSystemContext context = SystemContext.Copy(new OperationContext(monitoredItem));
            lock (Lock)
            {
                NodeHandle? handle = GetManagerHandle(context, monitoredItem.NodeId, null!);
                if (handle == null)
                {
                    return StatusCodes.BadNodeIdUnknown;
                }

                NodeState? source = ValidateNode(context, handle, null!);
                if (source == null)
                {
                    return StatusCodes.BadNodeIdUnknown;
                }

                bool isEvent =
                    (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) != 0;
                if (isEvent)
                {
                    return CanSubscribeToEvents(source)
                        ? ServiceResult.Good
                        : new ServiceResult(StatusCodes.BadNotSupported);
                }

                ServiceResult validationResult = ValidateMonitoredItemForAttach(
                    context,
                    handle,
                    sampledMonitoredItem);
                if (ServiceResult.IsBad(validationResult))
                {
                    return validationResult;
                }

                DateTime utcNow = ((Server as ITimeProviderProvider)?.TimeProvider ??
                    TimeProvider.System).GetUtcNow().UtcDateTime;
                var initialValue = new DataValue(
                    Variant.Null,
                    StatusCodes.BadWaitingForInitialData,
                    DateTimeUtc.MinValue,
                    utcNow);
                ServiceResult readResult = handle.Node.ReadAttribute(
                    context,
                    sampledMonitoredItem.AttributeId,
                    sampledMonitoredItem.IndexRange,
                    sampledMonitoredItem.DataEncoding,
                    ref initialValue);
                return IsFatalInitialReadError(readResult)
                    ? readResult
                    : ServiceResult.Good;
            }
        }

        private ServiceResult AdoptMonitoredItemSource(
            IMonitoredItem monitoredItem,
            MonitoredItemAdoption adoption)
        {
            if (monitoredItem is not ISampledDataChangeMonitoredItem sampledMonitoredItem ||
                m_monitoredItemManager is not IMonitoredItemSourceManager lifecycle ||
                monitoredItem is not IMonitoredItemGenerationBinding binding)
            {
                return StatusCodes.BadNotSupported;
            }

            long sourceRevision = adoption.SourceRevision;
            ServerSystemContext context = SystemContext.Copy(new OperationContext(monitoredItem));
            NodeState? eventSource = null;
            NodeHandle? eventHandle = null;
            MonitoredNode2? monitoredNode = null;
            NodeManagerGeneration? boundGeneration = null;
            long boundRevision = 0;
            ServiceResult result;
            lock (Lock)
            {
                NodeHandle? handle = GetManagerHandle(context, monitoredItem.NodeId, null!);
                if (handle == null)
                {
                    return StatusCodes.BadNodeIdUnknown;
                }

                NodeState? source = ValidateNode(context, handle, null!);
                if (source == null)
                {
                    return StatusCodes.BadNodeIdUnknown;
                }

                bool isEvent = (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) != 0;
                DataValue initialValue = default;
                ServiceResult readResult = ServiceResult.Good;
                if (isEvent)
                {
                    if (!CanSubscribeToEvents(source))
                    {
                        return StatusCodes.BadNotSupported;
                    }
                }
                else
                {
                    ServiceResult validationResult = ValidateMonitoredItemForAttach(
                        context,
                        handle,
                        sampledMonitoredItem);
                    if (ServiceResult.IsBad(validationResult))
                    {
                        return validationResult;
                    }

                    initialValue = new DataValue(
                        Variant.Null,
                        StatusCodes.BadWaitingForInitialData,
                        DateTimeUtc.MinValue,
                        ((Server as ITimeProviderProvider)?.TimeProvider ??
                            TimeProvider.System).GetUtcNow().UtcDateTime);
                    readResult = handle.Node.ReadAttribute(
                        context,
                        sampledMonitoredItem.AttributeId,
                        sampledMonitoredItem.IndexRange,
                        sampledMonitoredItem.DataEncoding,
                        ref initialValue);
                    if (IsFatalInitialReadError(readResult))
                    {
                        return readResult;
                    }
                }

                bool changed;
                (result, changed) = lifecycle.AdoptSource(
                    context,
                    handle,
                    sampledMonitoredItem,
                    AddNodeToComponentCache,
                    RemoveNodeFromComponentCache,
                    sourceRevision,
                    adoption);
                boundGeneration = adoption.Generation;
                adoption.Generation = null;
                if (ServiceResult.IsGood(result) && changed && !isEvent)
                {
                    if (sampledMonitoredItem is MonitoredItem concreteItem &&
                        context.OperationContext is OperationContext operationContext)
                    {
                        concreteItem.QueueValueIfCurrent(
                            operationContext, initialValue, readResult, ignoreFilters: true);
                    }
                    else
                    {
                        sampledMonitoredItem.QueueValue(initialValue, readResult, true);
                    }
                }
                else if (ServiceResult.IsGood(result) &&
                    changed &&
                    handle.MonitoredNode is not null)
                {
                    boundRevision = adoption.SourceRevision;
                    eventSource = source;
                    eventHandle = handle;
                    monitoredNode = handle.MonitoredNode;
                }
            }
            if (monitoredNode == null || eventSource == null)
            {
                return result;
            }

            bool providerInvoked = false;
            try
            {
                if (boundGeneration is null)
                {
                    throw new InvalidOperationException("The adopted source has no generation.");
                }
                lock (Lock)
                {
                    if (!OwnsNativeSource())
                    {
                        throw new ServiceResultException(StatusCodes.BadMonitoredItemIdInvalid);
                    }
                    eventSource.SetAreEventsMonitored(context, true, true);
                }
                providerInvoked = true;
                OnSubscribeToEvents(context, monitoredNode, false);
                lock (Lock)
                {
                    if (OwnsNativeSource())
                    {
                        return result;
                    }
                    throw new ServiceResultException(StatusCodes.BadMonitoredItemIdInvalid);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                var compensationFailures = new List<Exception>();
                bool removed = false;
                lock (Lock)
                {
                    if (OwnsNativeSource())
                    {
                        try
                        {
                            (ServiceResult releaseResult, bool released) = lifecycle.ReleaseSource(
                                context,
                                sampledMonitoredItem,
                                boundRevision,
                                RemoveNodeFromComponentCache);
                            if (ServiceResult.IsBad(releaseResult))
                            {
                                compensationFailures.Add(new ServiceResultException(releaseResult));
                            }
                            else if (released)
                            {
                                removed = true;
                                eventSource.SetAreEventsMonitored(context, false, true);
                            }
                        }
                        catch (Exception compensationException) when (
                            compensationException is not OutOfMemoryException)
                        {
                            compensationFailures.Add(compensationException);
                        }
                    }
                    else if (!MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? registered) ||
                        !ReferenceEquals(registered, monitoredItem))
                    {
                        removed = true;
                    }
                }
                if (removed && providerInvoked)
                {
                    try
                    {
                        OnSubscribeToEvents(context, monitoredNode, true);
                    }
                    catch (Exception compensationException) when (
                        compensationException is not OutOfMemoryException)
                    {
                        compensationFailures.Add(compensationException);
                        NodeManagerGeneration generation = boundGeneration!;
                        generation.RetainSourceRelease(monitoredItem, boundRevision, _ =>
                        {
                            lock (Lock)
                            {
                                MonitoredItemSourceSnapshot current = binding.CaptureSource();
                                if (current.Generation?.Identifies(generation) == true &&
                                    current.Revision != boundRevision &&
                                    MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? nativeItem) &&
                                    ReferenceEquals(nativeItem, monitoredItem))
                                {
                                    return default;
                                }
                            }
                            OnSubscribeToEvents(context, monitoredNode, true);
                            return default;
                        });
                    }
                }
                if (compensationFailures.Count > 0)
                {
                    compensationFailures.Insert(0, ex);
                    throw new AggregateException(
                        "Event monitored-item attachment and compensation both failed.",
                        compensationFailures);
                }
                throw;
            }

            bool OwnsNativeSource()
            {
                return binding.CaptureSource().Revision == boundRevision &&
                    ReferenceEquals(sampledMonitoredItem.ManagerHandle, eventHandle) &&
                    ReferenceEquals(sampledMonitoredItem.NodeManager, this.ToAsyncNodeManager()) &&
                    MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? current) &&
                    ReferenceEquals(current, monitoredItem);
            }
        }

        private ServiceResult ValidateMonitoredItemForAttach(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            if (!Attributes.IsValid(handle.Node.NodeClass, monitoredItem.AttributeId))
            {
                return StatusCodes.BadAttributeIdInvalid;
            }

            IStoredMonitoredItem storedItem = monitoredItem.ToStorableMonitoredItem();
            ExtensionObject filter = storedItem.OriginalFilter == null
                ? default
                : new ExtensionObject(storedItem.OriginalFilter);
            return ValidateMonitoringFilter(
                context,
                handle,
                monitoredItem.AttributeId,
                monitoredItem.SamplingInterval,
                monitoredItem.QueueSize,
                filter,
                out _,
                out _,
                out _);
        }

        private static bool CanSubscribeToEvents(NodeState source)
        {
            return source switch
            {
                BaseObjectState instance =>
                    (instance.EventNotifier & EventNotifiers.SubscribeToEvents) != 0,
                ViewState view =>
                    (view.EventNotifier & EventNotifiers.SubscribeToEvents) != 0,
                _ => false
            };
        }

        private static bool IsFatalInitialReadError(ServiceResult error)
        {
            return error.StatusCode == StatusCodes.BadAttributeIdInvalid ||
                error.StatusCode == StatusCodes.BadDataEncodingInvalid ||
                error.StatusCode == StatusCodes.BadDataEncodingUnsupported;
        }

        /// <summary>
        /// Whether root notifiers skip attachment to already existing event subscriptions.
        /// </summary>
        internal bool SuppressExistingEventSubscriptions { get; set; }

        /// <summary>
        /// Gets the external references collected during address-space deletion.
        /// </summary>
        /// <remarks>
        /// Returns a snapshot so callers never iterate the collection while a deletion appends to it.
        /// </remarks>
        internal List<LocalReference> GetRemovedExternalReferences()
        {
            lock (m_removedExternalReferencesLock)
            {
                return [.. m_removedExternalReferences];
            }
        }

        /// <summary>
        /// Clears the recorded external references pending removal.
        /// </summary>
        internal void ClearRemovedExternalReferences()
        {
            lock (m_removedExternalReferencesLock)
            {
                m_removedExternalReferences.Clear();
            }
        }

        /// <summary>
        /// Sets the namespaces supported by the NodeManager.
        /// </summary>
        /// <param name="namespaceUris">The namespace uris.</param>
        protected void SetNamespaces(params string[] namespaceUris)
        {
            // add the uris to the server's namespace table and cache the indexes.
            ushort[] namespaceIndexes = new ushort[namespaceUris.Length];

            for (int ii = 0; ii < namespaceUris.Length; ii++)
            {
                namespaceIndexes[ii] = Server.NamespaceUris.GetIndexOrAppend(namespaceUris[ii]);
            }

            // create the immutable table of namespaces that are used by the NodeManager.
            m_namespaceUris = namespaceUris;
            m_namespaceIndexes = namespaceIndexes;
        }

        /// <summary>
        /// Sets the namespace indexes supported by the NodeManager.
        /// </summary>
        protected void SetNamespaceIndexes(ushort[] namespaceIndexes)
        {
            string[] namespaceUris = new string[namespaceIndexes.Length];

            for (int ii = 0; ii < namespaceIndexes.Length; ii++)
            {
                namespaceUris[ii] = Server.NamespaceUris.GetString(namespaceIndexes[ii])!;
            }

            // create the immutable table of namespaces that are used by the NodeManager.
            m_namespaceUris = namespaceUris;
            m_namespaceIndexes = namespaceIndexes;
        }

        /// <summary>
        /// Returns true if the namespace for the node id is one of the namespaces managed by the node manager.
        /// </summary>
        /// <remarks>
        /// It is thread safe to call this method outside the node manager lock.
        /// </remarks>
        /// <param name="nodeId">The node id to check.</param>
        /// <returns>True if the namespace is one of the nodes.</returns>
        protected virtual bool IsNodeIdInNamespace(NodeId nodeId)
        {
            // nulls are never a valid node.
            if (nodeId.IsNull)
            {
                return false;
            }

            // quickly exclude nodes that not in the namespace.
            return m_namespaceIndexes.Contains(nodeId.NamespaceIndex);
        }

        /// <summary>
        /// Returns the node if the handle refers to a node managed by this manager.
        /// </summary>
        /// <remarks>
        /// It is thread safe to call this method outside the node manager lock.
        /// </remarks>
        /// <param name="managerHandle">The handle to check.</param>
        /// <returns>Non-null if the handle belongs to the node manager.</returns>
        protected virtual NodeHandle? IsHandleInNamespace(object? managerHandle)
        {
            if (managerHandle is not NodeHandle source)
            {
                return null;
            }

            if (!IsNodeIdInNamespace(source.NodeId))
            {
                return null;
            }

            return source;
        }

        /// <summary>
        /// Returns the state object for the specified node if it exists.
        /// </summary>
        public NodeState? Find(NodeId nodeId)
        {
            using NodeManagerOperation? operation = TryBeginNodeManagerOperation();
            if (!operation.HasValue)
            {
                return null;
            }
            if (PredefinedNodes.TryGetValue(nodeId, out NodeState? node))
            {
                return node;
            }

            return null;
        }

        /// <summary>
        /// Creates a new instance and assigns unique identifiers to all children.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="parentId">An optional parent identifier.</param>
        /// <param name="referenceTypeId">The reference type from the parent.</param>
        /// <param name="browseName">The browse name.</param>
        /// <param name="instance">The instance to create.</param>
        /// <returns>The new node id.</returns>
        /// <exception cref="ServiceResultException"></exception>
        [Obsolete("Use CreateNodeAsync for runtime creation with awaited monitored-item recovery.")]
        public NodeId CreateNode(
            ServerSystemContext context,
            NodeId parentId,
            NodeId referenceTypeId,
            QualifiedName browseName,
            BaseInstanceState instance)
        {
            return CreateNodeCore(context, parentId, referenceTypeId, browseName, instance);
        }

        /// <summary>
        /// Creates an instance and its children, then awaits recovery of their unresolved monitored items.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="parentId">An optional parent identifier.</param>
        /// <param name="referenceTypeId">The reference type from the parent.</param>
        /// <param name="browseName">The browse name.</param>
        /// <param name="instance">The instance to create.</param>
        /// <param name="cancellationToken">Cancels creation or monitored-item recovery.</param>
        /// <returns>The created node id.</returns>
        public async ValueTask<NodeId> CreateNodeAsync(
            ServerSystemContext context,
            NodeId parentId,
            NodeId referenceTypeId,
            QualifiedName browseName,
            BaseInstanceState instance,
            CancellationToken cancellationToken = default)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (instance is null)
            {
                throw new ArgumentNullException(nameof(instance));
            }
            cancellationToken.ThrowIfCancellationRequested();
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            NodeId result = CreateNodeCore(context, parentId, referenceTypeId, browseName, instance);
            await RecoverRegisteredSubtreeAsync(context, instance, cancellationToken).ConfigureAwait(false);
            return result;
        }

        /// <summary>
        /// Indexes a created instance and emits its model change without running asynchronous recovery.
        /// </summary>
        private NodeId CreateNodeCore(
            ServerSystemContext context,
            NodeId parentId,
            NodeId referenceTypeId,
            QualifiedName browseName,
            BaseInstanceState instance)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext contextToUse = SystemContext.Copy(context);

            NodeId resultId;
            lock (Lock)
            {
                instance.ReferenceTypeId = referenceTypeId;

                NodeState? parent = null;

                if (!parentId.IsNull)
                {
                    if (!PredefinedNodes.TryGetValue(parentId, out parent))
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadNodeIdUnknown,
                            "Cannot find parent with id: {0}",
                            parentId);
                    }

                    parent.AddChild(instance);
                }

                instance.Create(contextToUse, default, browseName, default, true);
                AddPredefinedNode(contextToUse, instance);

                resultId = instance.NodeId;
            }

            // Auto-emit GeneralModelChangeEvent for dynamic CreateNode usage.
            // This is best-effort: callers can opt out by overriding
            // EmitModelChange or setting ModelChangeEmissionEnabled to false.
            if (ModelChangeEmissionEnabled)
            {
                ModelChangeAggregator.RecordNodeAdded(resultId, instance.TypeDefinitionId);
                if (!parentId.IsNull)
                {
                    ModelChangeAggregator.RecordReferenceAdded(parentId);
                }
                EmitModelChange(contextToUse);
            }

            return resultId;
        }

        /// <summary>
        /// Deletes a node and all of its children.
        /// </summary>
        public bool DeleteNode(ServerSystemContext context, NodeId nodeId)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            var changes = new NodeDeletionModelChanges(
                SystemContext.Copy(context), nodeId, PredefinedNodes,
                ModelChangeEmissionEnabled, RequireNodeVersionForModelChange);
            bool result = false;
            Exception? failure = null;
            try
            {
                result = DeleteNodeCore(context, nodeId);
            }
            catch (Exception deletionFailure) when (deletionFailure is not OutOfMemoryException)
            {
                failure = deletionFailure;
            }
            changes.Complete(failure, deleteTargetReferences: true, committed =>
            {
                foreach (ModelChangeStructureDataType change in committed)
                {
                    ModelChangeAggregator.Add(change);
                }
                EmitModelChange(SystemContext.Copy(context));
            });
            return result;
        }

        private bool DeleteNodeCore(ServerSystemContext context, NodeId nodeId)
        {
            ServerSystemContext contextToUse = SystemContext.Copy(context);

            var referencesToRemove = new List<LocalReference>();

            if (!PredefinedNodes.TryGetValue(nodeId, out NodeState? node))
            {
                return false;
            }

            IReadOnlyList<IMonitoredItem> monitoredItems =
                GetMonitoredItemsForNodeSubtree(contextToUse, node);
            var detachedItems = new List<MonitoredItemSourceRelease>(monitoredItems.Count);
            try
            {
                foreach (IMonitoredItem monitoredItem in monitoredItems)
                {
                    long sourceRevision = ((IMonitoredItemGenerationBinding)monitoredItem).SourceRevision;
                    ServiceResult result = ReleaseMonitoredItemSource(
                        monitoredItem, sourceRevision);
                    if (ServiceResult.IsBad(result))
                    {
                        RestoreReleasedSources(detachedItems);
                        return false;
                    }
                    detachedItems.Add(new MonitoredItemSourceRelease(monitoredItem, sourceRevision));
                }

                RemovePredefinedNode(contextToUse, node!, referencesToRemove);
                RemoveRootNotifier(node!);

                if (referencesToRemove.Count > 0)
                {
#pragma warning disable CS0618 // RemoveReferences is obsolete; DeleteNode is itself sync legacy API tracked for removal.
                    Server.NodeManager.RemoveReferences(referencesToRemove);
#pragma warning restore CS0618
                }
            }
            catch (Exception failure)
            {
                RestoreSurvivingMonitoredItems(detachedItems, failure);
                throw;
            }

            foreach (MonitoredItemSourceRelease source in detachedItems)
            {
                ((IMonitoredItemGenerationBinding)source.Item)
                    .TryInvalidateSource(source.Revision, terminal: false);
            }

            return true;
        }

        private IReadOnlyList<IMonitoredItem> GetMonitoredItemsForNodeSubtree(
            ISystemContext context,
            NodeState node)
        {
            if (m_monitoredItemManager is not IMonitoredItemSourceManager)
            {
                if (!MonitoredItems.IsEmpty)
                {
                    throw new NotSupportedException(
                        "The configured monitored-item manager does not support node deletion.");
                }
                return [];
            }

            var nodeIds = new List<NodeId>();
            var nodes = new List<NodeState> { node };
            for (int ii = 0; ii < nodes.Count; ii++)
            {
                NodeState current = nodes[ii];
                nodeIds.Add(current.NodeId);
                var children = new List<BaseInstanceState>();
                current.GetChildren(context, children);
                nodes.AddRange(children);
            }
            return m_monitoredItemManager.CaptureMonitoredItems(nodeIds);
        }

        private void RestoreSurvivingMonitoredItems(
            List<MonitoredItemSourceRelease> monitoredItems,
            Exception deletionFailure)
        {
            var survivingItems = new List<MonitoredItemSourceRelease>(monitoredItems.Count);
            foreach (MonitoredItemSourceRelease source in monitoredItems)
            {
                if (PredefinedNodes.ContainsKey(source.Item.NodeId))
                {
                    survivingItems.Add(source);
                }
                else
                {
                    ((IMonitoredItemGenerationBinding)source.Item)
                        .TryInvalidateSource(source.Revision, terminal: false);
                }
            }
            try
            {
                RestoreReleasedSources(survivingItems);
            }
            catch (Exception restorationFailure) when (restorationFailure is not OutOfMemoryException)
            {
                throw new AggregateException(
                    "Node deletion and monitored-item restoration failed.", deletionFailure, restorationFailure);
            }
        }

        private void RestoreReleasedSources(
            List<MonitoredItemSourceRelease> monitoredItems)
        {
            List<Exception>? failures = null;
            for (int ii = monitoredItems.Count - 1; ii >= 0; ii--)
            {
                try
                {
                    MonitoredItemSourceRelease source = monitoredItems[ii];
                    if (((IMonitoredItemGenerationBinding)source.Item).SourceRevision != source.Revision)
                    {
                        continue;
                    }
                    ServiceResult result = AdoptMonitoredItemSource(
                        source.Item, new MonitoredItemAdoption(source.Revision));
                    if (ServiceResult.IsBad(result))
                    {
                        throw new ServiceResultException(result);
                    }
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    (failures ??= []).Add(failure);
                }
            }
            if (failures != null)
            {
                throw new AggregateException("Monitored-item restoration failed.", failures);
            }
        }

        /// <summary>
        /// Searches the node id in all node managers
        /// </summary>
        [Obsolete("Use IServerInteral.IMasterNodeManager.FindNodeInAddressSpaceAsync instead.")]
        public NodeState? FindNodeInAddressSpace(NodeId nodeId)
        {
            return Server.NodeManager.FindNodeInAddressSpaceAsync(nodeId).AsTask().GetAwaiter().GetResult();
        }

        /// <summary>
        /// Returns the namespaces used by the node manager.
        /// </summary>
        /// <remarks>
        /// All NodeIds exposed by the node manager must be qualified by a namespace URI. This property
        /// returns the URIs used by the node manager. In this example all NodeIds use a single URI.
        /// </remarks>
        /// <exception cref="ArgumentNullException"></exception>
        public virtual IEnumerable<string> NamespaceUris
        {
            get => m_namespaceUris!;
            protected set
            {
                if (value == null)
                {
                    throw new ArgumentNullException(nameof(value));
                }

                var namespaceUris = new List<string>(value);
                SetNamespaces([.. namespaceUris]);
            }
        }

        /// <summary>
        /// Does any initialization required before the address space can be used.
        /// </summary>
        /// <remarks>
        /// The externalReferences is an out parameter that allows the node manager to link to nodes
        /// in other node managers. For example, the 'Objects' node is managed by the CoreNodeManager and
        /// should have a reference to the root folder node(s) exposed by this node manager.
        /// </remarks>
        public virtual void CreateAddressSpace(
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            LoadPredefinedNodes(SystemContext, externalReferences);
        }

        /// <summary>
        /// Loads a node set from a file or resource and adds them to the set of predefined nodes.
        /// </summary>
        public virtual void LoadPredefinedNodes(
            ISystemContext context,
            Assembly assembly,
            string resourcePath,
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            // load the predefined nodes from an XML document.
            var predefinedNodes = new NodeStateCollection();
            predefinedNodes.LoadFromResource(context, resourcePath, assembly, true);

            // add the predefined nodes to the node manager.
            for (int ii = 0; ii < predefinedNodes.Count; ii++)
            {
                AddPredefinedNode(context, predefinedNodes[ii]);
            }

            // ensure the reverse references exist.
            AddReverseReferences(externalReferences);
        }

        /// <summary>
        /// Loads a node set from a file or resource and adds them to the set of predefined nodes.
        /// </summary>
        protected virtual NodeStateCollection? LoadPredefinedNodes(ISystemContext context)
        {
            return [];
        }

        /// <summary>
        /// Loads a node set from a file or resource and adds them to the set of predefined nodes.
        /// </summary>
        protected virtual void LoadPredefinedNodes(
            ISystemContext context,
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            // load the predefined nodes from an XML document.
            NodeStateCollection? predefinedNodes = LoadPredefinedNodes(context);

            // add the predefined nodes to the node manager.
            for (int ii = 0; ii < predefinedNodes!.Count; ii++)
            {
                AddPredefinedNode(context, predefinedNodes[ii]);
            }

            // ensure the reverse references exist.
            AddReverseReferences(externalReferences);
        }

        /// <summary>
        /// Replaces the generic node with a node specific to the model.
        /// </summary>
        protected virtual NodeState AddBehaviourToPredefinedNode(
            ISystemContext context,
            NodeState predefinedNode)
        {
            return predefinedNode;
        }

        /// <summary>
        /// Completes the create lifecycle and recursively indexes the node and
        /// its children.
        /// </summary>
        /// <remarks>
        /// Runtime edits that must recover unresolved monitored items use
        /// <see cref="ILocalAddressSpace.AddOrUpdateNodeAsync"/> on the local address-space adapter.
        /// This synchronous indexing helper does not run asynchronous recovery.
        /// </remarks>
        protected virtual void AddPredefinedNode(ISystemContext context, NodeState node)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            // assign a default value to any variable in namespace 0
            if (node is BaseVariableState nodeStateVar &&
                nodeStateVar.NodeId.NamespaceIndex == 0 &&
                nodeStateVar.Value.IsNull)
            {
                nodeStateVar.Value = TypeInfo.GetDefaultVariantValue(
                    nodeStateVar.DataType,
                    nodeStateVar.ValueRank,
                    Server.TypeTree);
            }

            NodeStateLifecycle.CompleteForRegistration(context, node, m_logger);
            NodeState activeNode = AddBehaviourToPredefinedNode(context, node);
            if (!ReferenceEquals(activeNode, node))
            {
                NodeStateLifecycle.CompleteForRegistration(context, activeNode, m_logger);
            }
            NodeState? displaced = Server.TryGetNodeManager() is MasterNodeManager master
                ? master.IndexManagedNode(m_asyncNodeManager, SystemContext.NamespaceUris, PredefinedNodes, activeNode)
                : PredefinedNodes.AddOrReplace(activeNode.NodeId, activeNode);

            // the NodeId may have been unknown, and an event verdict cached for an unknown event
            // type passed the role check: the node's permissions now apply.
            NodeState.InvalidateAddressSpaceVersion();

            // verdicts of data-change and sampled items are kept per instance, but an item that stays
            // bound to an instance replaced earlier checks its role permissions on whatever instance
            // the NodeId resolves to now: a replacement by another instance (rare, unlike
            // registering a new NodeId) therefore retires every cached verdict.
            if (displaced != null)
            {
                displaced.InvalidatePermissionVerdicts();
                NodeState.InvalidateRolePermissionsCache();
            }

            if (activeNode is BaseTypeState type)
            {
                AddTypesToTypeTree(type);
            }
            lock (Lock)
            {
                // update the root notifiers.
                if (RootNotifiers != null)
                {
                    for (int ii = 0; ii < RootNotifiers.Count; ii++)
                    {
                        if (RootNotifiers[ii].NodeId == activeNode.NodeId)
                        {
                            RootNotifiers[ii] = activeNode;

                            // need to prevent recursion with the server object.
                            if (activeNode.NodeId != ObjectIds.Server)
                            {
                                activeNode.OnReportEvent = OnReportEvent;

                                if (!activeNode.ReferenceExists(
                                    ReferenceTypeIds.HasNotifier,
                                    true,
                                    ObjectIds.Server))
                                {
                                    activeNode.AddReference(
                                        ReferenceTypeIds.HasNotifier,
                                        true,
                                        ObjectIds.Server);
                                }
                            }

                            break;
                        }
                    }
                }
            }

            var children = new List<BaseInstanceState>();
            activeNode.GetChildren(context, children);

            for (int ii = 0; ii < children.Count; ii++)
            {
                // Propagate type hierarchy flag from parent to children
                if (activeNode.IsPartOfTypeHierarchy)
                {
                    children[ii].IsPartOfTypeHierarchy = true;
                }

                AddPredefinedNode(context, children[ii]);
            }
        }

        /// <summary>
        /// Recursively indexes the node and its children.
        /// </summary>
        protected virtual void RemovePredefinedNode(
            ISystemContext context,
            NodeState node,
            List<LocalReference> referencesToRemove)
        {
            TypeTable typeTree = Server.TypeTree;
            long registrationVersion = node is BaseTypeState ? typeTree.GetRegistrationVersion(node.NodeId) : 0;
            ChangePreparer.StagingServer? stagingServer =
                node is BaseTypeState ? ChangePreparer.GetServer(m_asyncNodeManager) : null;
            bool wasServing = stagingServer is null ||
                (!stagingServer.IsStaging && !stagingServer.IsDetached);
            if (!PredefinedNodes.TryRemove(node.NodeId, node))
            {
                return;
            }
            node.UpdateChangeMasks(NodeStateChangeMasks.Deleted);
            node.ClearChangeMasks(context, false);
            OnNodeRemoved(node);

            // remove from the parent.
            if (node is BaseInstanceState instance && instance.Parent != null)
            {
                instance.Parent.RemoveChild(instance);
            }

            // remove children.
            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);

            for (int ii = 0; ii < children.Count; ii++)
            {
                node.RemoveChild(children[ii]);
            }

            for (int ii = 0; ii < children.Count; ii++)
            {
                RemovePredefinedNode(context, children[ii], referencesToRemove);
            }

            // remove from type table.

            if (node is BaseTypeState type && registrationVersion != 0 &&
                !IsTypeOwnedByAnotherNodeManager(type.NodeId))
            {
                MasterNodeManager.RemoveTypeRegistration(
                    Server, typeTree, type.NodeId, registrationVersion, stagingServer, wasServing);
            }

            // remove inverse references.
            var references = new List<IReference>();
            node.GetReferences(context, references);

            for (int ii = 0; ii < references.Count; ii++)
            {
                IReference reference = references[ii];

                if (reference.TargetId.IsAbsolute)
                {
                    continue;
                }

                var referenceToRemove = new LocalReference(
                    (NodeId)reference.TargetId,
                    reference.ReferenceTypeId,
                    !reference.IsInverse,
                    node.NodeId);

                referencesToRemove.Add(referenceToRemove);
            }
        }

        /// <summary>
        /// Called after a node has been deleted.
        /// </summary>
        protected virtual void OnNodeRemoved(NodeState node)
        {
            // overridden by the sub-class.
        }

        private bool IsTypeOwnedByAnotherNodeManager(NodeId typeId)
        {
            foreach (IAsyncNodeManager nodeManager in Server.NodeManager.AsyncNodeManagers)
            {
                if (ReferenceEquals(nodeManager.SyncNodeManager, this))
                {
                    continue;
                }
                if (nodeManager.SyncNodeManager.GetManagerHandle(typeId) is not null)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Ensures that all reverse references exist.
        /// </summary>
        /// <param name="externalReferences">A list of references to add to external targets.</param>
        protected virtual void AddReverseReferences(
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            foreach (NodeState source in PredefinedNodes.Values)
            {
                var references = new List<IReference>();
                source.GetReferences(SystemContext, references);

                for (int ii = 0; ii < references.Count; ii++)
                {
                    IReference reference = references[ii];

                    // nothing to do with external nodes.
                    if (reference.TargetId.IsNull || reference.TargetId.IsAbsolute)
                    {
                        continue;
                    }

                    // no need to add HasSubtype references since these are handled via the type table.
                    if (reference.ReferenceTypeId == ReferenceTypeIds.HasSubtype)
                    {
                        continue;
                    }

                    var targetId = (NodeId)reference.TargetId;

                    // check for data type encoding references.
                    if (reference.IsInverse &&
                        reference.ReferenceTypeId == ReferenceTypeIds.HasEncoding)
                    {
                        Server.TypeTree.AddEncoding(targetId, source.NodeId);
                    }

                    // add inverse reference to internal targets.
                    if (PredefinedNodes.TryGetValue(targetId, out NodeState? target))
                    {
                        if (!target.ReferenceExists(
                            reference.ReferenceTypeId,
                            !reference.IsInverse,
                            source.NodeId))
                        {
                            target.AddReference(
                                reference.ReferenceTypeId,
                                !reference.IsInverse,
                                source.NodeId);
                        }

                        continue;
                    }

                    // check for inverse references to external notifiers.
                    if (reference.IsInverse &&
                        reference.ReferenceTypeId == ReferenceTypeIds.HasNotifier)
                    {
                        AddRootNotifier(source);
                    }

                    // nothing more to do for references to nodes managed by this manager.
                    if (IsNodeIdInNamespace(targetId))
                    {
                        continue;
                    }

                    // add external reference.
                    AddExternalReference(
                        targetId,
                        reference.ReferenceTypeId,
                        !reference.IsInverse,
                        source.NodeId,
                        externalReferences);
                }
            }
        }

        /// <summary>
        /// Adds an external reference to the dictionary if it is not
        /// already present. The if-missing semantics keep the dictionary
        /// clean when the collection pass runs more than once for the
        /// same manager.
        /// </summary>
        protected void AddExternalReference(
            NodeId sourceId,
            NodeId referenceTypeId,
            bool isInverse,
            NodeId targetId,
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            // get list of references to external nodes.
            if (!externalReferences.TryGetValue(sourceId, out IList<IReference>? referencesToAdd))
            {
                externalReferences[sourceId] = referencesToAdd = [];
            }

            for (int ii = 0; ii < referencesToAdd.Count; ii++)
            {
                IReference existingReference = referencesToAdd[ii];
                if (existingReference.ReferenceTypeId == referenceTypeId &&
                    existingReference.IsInverse == isInverse &&
                    !existingReference.TargetId.IsAbsolute &&
                    (NodeId)existingReference.TargetId == targetId)
                {
                    return;
                }
            }

            // add reserve reference from external node.
            var referenceToAdd = new ReferenceNode
            {
                ReferenceTypeId = referenceTypeId,
                IsInverse = isInverse,
                TargetId = targetId
            };

            referencesToAdd.Add(referenceToAdd);
        }

        /// <summary>
        /// Recursively adds the types to the type tree.
        /// </summary>
        protected void AddTypesToTypeTree(BaseTypeState type)
        {
            if (!type.SuperTypeId.IsNull && !Server.TypeTree.IsKnown(type.SuperTypeId))
            {
                AddTypesToTypeTree(type.SuperTypeId);
            }

            if (type.NodeClass != NodeClass.ReferenceType)
            {
                Server.TypeTree.AddSubtype(type.NodeId, type.SuperTypeId);
            }
            else
            {
                Server.TypeTree.AddReferenceSubtype(type.NodeId, type.SuperTypeId, type.BrowseName);
            }
        }

        /// <summary>
        /// Recursively adds the types to the type tree.
        /// </summary>
        protected void AddTypesToTypeTree(NodeId typeId)
        {
            if (!PredefinedNodes.TryGetValue(typeId, out NodeState? node))
            {
                return;
            }

            if (node is not BaseTypeState type)
            {
                return;
            }

            AddTypesToTypeTree(type);
        }

        /// <summary>
        /// Finds the specified and checks if it is of the expected type.
        /// </summary>
        /// <returns>Returns null if not found or not of the correct type.</returns>
        [Obsolete("Use FindPredefinedNode<T> instead.")]
        public NodeState? FindPredefinedNode(NodeId nodeId, Type expectedType)
        {
            using NodeManagerOperation? operation = TryBeginNodeManagerOperation();
            if (!operation.HasValue || nodeId.IsNull)
            {
                return null;
            }

            if (!PredefinedNodes.TryGetValue(nodeId, out NodeState? node))
            {
                return null;
            }

            if (expectedType != null && !expectedType.IsInstanceOfType(node))
            {
                return null;
            }

            return node;
        }

        /// <summary>
        /// Finds the specified and checks if it is of the expected type.
        /// </summary>
        /// <typeparam name="T"></typeparam>
        /// <returns>Returns null if not found or not of the correct type.</returns>
        public T? FindPredefinedNode<T>(NodeId nodeId) where T : NodeState
        {
            using NodeManagerOperation? operation = TryBeginNodeManagerOperation();
            if (!operation.HasValue || nodeId.IsNull)
            {
                return null;
            }

            if (!PredefinedNodes.TryGetValue(nodeId, out NodeState? node))
            {
                return null;
            }

            if (typeof(T) != null && !typeof(T).IsInstanceOfType(node))
            {
                return null;
            }

            return node is T typedNode ? typedNode : null;
        }

        /// <summary>
        /// Searches for a method in the ObjectType hierarchy of an instance node.
        /// Per OPC UA spec Part 4 section 5.12.2.2, the ObjectType of the Object or a super type
        /// of that ObjectType may be the source of a HasComponent reference to the method.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="typeDefinitionId">The TypeDefinitionId of the object instance.</param>
        /// <param name="methodId">The NodeId of the method to find.</param>
        /// <returns>The found method state, or null if not found.</returns>
        private MethodState? FindMethodInTypeHierarchy(ISystemContext context, NodeId typeDefinitionId, NodeId methodId)
        {
            // A limit to prevent infinite loops in case of a circular type hierarchy in malformed address spaces.
            const int maxHierarchyDepth = 100;
            int depth = 0;
            NodeId typeId = typeDefinitionId;

            while (!typeId.IsNull && depth++ < maxHierarchyDepth)
            {
                NodeState? typeNode = FindPredefinedNode<NodeState>(typeId);
                if (typeNode != null)
                {
                    MethodState? method = typeNode.FindMethod(context, methodId);
                    if (method != null)
                    {
                        return method;
                    }

                    // check for loose coupling via the type node.
                    if (typeNode.ReferenceExists(ReferenceTypeIds.HasComponent, false, methodId))
                    {
                        method = FindPredefinedNode<MethodState>(methodId);
                        if (method != null)
                        {
                            return method;
                        }
                    }
                }

                typeId = Server.TypeTree.FindSuperType(typeId);
            }

            return null;
        }

        /// <summary>
        /// Resolves a Method declaration found in the ObjectType hierarchy to the
        /// Method of the Object with the same BrowseName.
        /// Per OPC UA spec Part 4 section 5.12.2.2 the RolePermissions are always
        /// verified with the Method that is the target of a HasComponent from the
        /// Object, independent of the methodId of the call.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="source">The Object the method is called on.</param>
        /// <param name="declaration">The Method declaration of the ObjectType.</param>
        /// <returns>The Method of the Object, or the declaration if the Object has none.</returns>
        private MethodState FindObjectMethodForDeclaration(
            ISystemContext context,
            NodeState source,
            MethodState declaration)
        {
            if (source.FindChildWithQualifiedName(context, declaration.BrowseName) is MethodState child)
            {
                return child;
            }

            // check for loose coupling via a HasComponent reference of the Object.
            var references = new List<IReference>();
            source.GetReferences(context, references, ReferenceTypeIds.HasComponent, false);
            foreach (IReference reference in references)
            {
                if (reference.TargetId.IsNull || reference.TargetId.IsAbsolute)
                {
                    continue;
                }

                MethodState? method = FindPredefinedNode<MethodState>(
                    ExpandedNodeId.ToNodeId(reference.TargetId, Server.NamespaceUris));
                if (method != null && method.BrowseName == declaration.BrowseName)
                {
                    return method;
                }
            }

            return declaration;
        }

        /// <summary>
        /// Frees any resources allocated for the address space.
        /// </summary>
        /// <remarks>
        /// Iterates the predefined nodes and invokes <see cref="NodeState.Delete"/> on each
        /// root node so the <see cref="NodeState.OnBeforeDelete"/> and
        /// <see cref="NodeState.OnAfterDelete"/> callbacks fire and
        /// <see cref="NodeStateChangeMasks.Deleted"/> is reported to subscribers. Nodes that
        /// are children of another predefined node are skipped because they are deleted
        /// recursively by their parent (avoiding duplicate callbacks).
        /// </remarks>
        public virtual void DeleteAddressSpace()
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            NodeState[] notifiers = RootNotifiers?.ToArray() ?? [];
            NodeState[] nodes = [.. PredefinedNodes.Values];
            ISystemContext context = SystemContext;
            foreach (NodeState node in nodes)
            {
                if (node is BaseInstanceState instance &&
                    instance.Parent != null &&
                    !instance.Parent.NodeId.IsNull &&
                    PredefinedNodes.ContainsKey(instance.Parent.NodeId))
                {
                    continue;
                }

                node.Delete(context);
                RemoveRootNotifier(node);
            }

            foreach (NodeState node in nodes)
            {
                TypeTable typeTree = Server.TypeTree;
                long registrationVersion = node is BaseTypeState ? typeTree.GetRegistrationVersion(node.NodeId) : 0;
                ChangePreparer.StagingServer? stagingServer =
                    node is BaseTypeState ? ChangePreparer.GetServer(m_asyncNodeManager) : null;
                bool wasServing = stagingServer is null ||
                    (!stagingServer.IsStaging && !stagingServer.IsDetached);
                if (!PredefinedNodes.TryRemove(node.NodeId, node))
                {
                    continue;
                }

                OnNodeRemoved(node);
                if (node is BaseTypeState type && registrationVersion != 0 &&
                    !IsTypeOwnedByAnotherNodeManager(type.NodeId))
                {
                    MasterNodeManager.RemoveTypeRegistration(
                        Server, typeTree, type.NodeId, registrationVersion, stagingServer, wasServing);
                }

                var references = new List<IReference>();
                node.GetReferences(context, references);
                lock (m_removedExternalReferencesLock)
                {
                    foreach (IReference reference in references)
                    {
                        if (!reference.TargetId.IsAbsolute)
                        {
                            m_removedExternalReferences.Add(new LocalReference(
                                (NodeId)reference.TargetId,
                                reference.ReferenceTypeId,
                                !reference.IsInverse,
                                node.NodeId));
                        }
                    }
                }
            }

            foreach (NodeState notifier in notifiers)
            {
                RemoveRootNotifier(notifier);
            }
        }

        /// <summary>
        /// Returns a unique handle for the node.
        /// </summary>
        /// <remarks>
        /// This must efficiently determine whether the node belongs to the node manager. If it does belong to
        /// NodeManager it should return a handle that does not require the NodeId to be validated again when
        /// the handle is passed into other methods such as 'Read' or 'Write'.
        /// </remarks>
        public virtual object? GetManagerHandle(NodeId nodeId)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            return GetManagerHandle(SystemContext, nodeId, null!);
        }

        /// <summary>
        /// Returns a unique handle for the node.
        /// </summary>
        /// <remarks>
        /// It is thread safe to call this method outside the node manager lock.
        /// </remarks>
        protected virtual NodeHandle? GetManagerHandle(
            ServerSystemContext context,
            NodeId nodeId,
            IDictionary<NodeId, NodeState> cache)
        {
            if (!IsNodeIdInNamespace(nodeId))
            {
                return null;
            }

            if (PredefinedNodes.TryGetValue(nodeId, out NodeState? node))
            {
                return new NodeHandle
                {
                    NodeId = nodeId,
                    Node = node,
                    Validated = true
                };
            }
            return null;
        }

        /// <summary>
        /// This method is used to add bi-directional references to nodes from other node managers.
        /// </summary>
        /// <remarks>
        /// The additional references are optional, however, the NodeManager should support them.
        /// </remarks>
        public virtual void AddReferences(IDictionary<NodeId, IList<IReference>> references)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            lock (Lock)
            {
                foreach (KeyValuePair<NodeId, IList<IReference>> current in references)
                {
                    // get the handle.
                    NodeHandle? source = GetManagerHandle(SystemContext, current.Key, null!);

                    // only support external references to nodes that are stored in memory.
                    if (source?.Node == null || !source.Validated)
                    {
                        continue;
                    }

                    // add reference to external target.
                    foreach (IReference reference in current.Value)
                    {
                        if (!source.Node.ReferenceExists(
                                reference.ReferenceTypeId,
                                reference.IsInverse,
                                reference.TargetId))
                        {
                            source.Node.AddReference(
                                reference.ReferenceTypeId,
                                reference.IsInverse,
                                reference.TargetId);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// This method is used to delete bi-directional references to nodes from other node managers.
        /// </summary>
        public virtual ServiceResult DeleteReference(
            object sourceHandle,
            NodeId referenceTypeId,
            bool isInverse,
            ExpandedNodeId targetId,
            bool deleteBidirectional)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            // get the handle.
            NodeHandle? source = IsHandleInNamespace(sourceHandle);

            if (source == null)
            {
                return StatusCodes.BadNodeIdUnknown;
            }

            // only support external references to nodes that are stored in memory.
            if (!source.Validated || source.Node == null)
            {
                return StatusCodes.BadNotSupported;
            }

            lock (Lock)
            {
                // only support references to Source Areas.
                source.Node.RemoveReference(referenceTypeId, isInverse, targetId);

                if (deleteBidirectional)
                {
                    // check if the target is also managed by this node manager.
                    if (!targetId.IsAbsolute)
                    {
                        NodeHandle? target = GetManagerHandle(SystemContext, (NodeId)targetId, null!);

                        if (target != null && target.Validated && target.Node != null)
                        {
                            target.Node.RemoveReference(referenceTypeId, !isInverse, source.NodeId);
                        }
                    }
                }

                return ServiceResult.Good;
            }
        }

        /// <summary>
        /// Returns the basic metadata for the node. Returns null if the node does not exist.
        /// </summary>
        /// <remarks>
        /// This method validates any placeholder handle.
        /// </remarks>
        public virtual NodeMetadata? GetNodeMetadata(
            OperationContext context,
            object targetHandle,
            BrowseResultMask resultMask)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);

            // check for valid handle.
            NodeHandle? handle = IsHandleInNamespace(targetHandle);

            if (handle == null)
            {
                return null;
            }

            lock (Lock)
            {
                // validate node.
                NodeState? target = ValidateNode(systemContext, handle, null!);

                if (target == null)
                {
                    return null;
                }

                NamespaceDefaultPermissions? permissionDefaults =
                    AsyncCustomNodeManager.RequiresDynamicPermissionReads(target)
                        ? NamespaceDefaultPermissionReader.Read(Server, systemContext, target.NodeId.NamespaceIndex)
                        : null;

                // read the attributes.
                ArrayOf<Variant> values = AsyncCustomNodeManager.ReadPermissionAwareAttributes(
                    target,
                    systemContext,
                    permissionDefaults,
                    Attributes.WriteMask,
                    Attributes.UserWriteMask,
                    Attributes.DataType,
                    Attributes.ValueRank,
                    Attributes.ArrayDimensions,
                    Attributes.AccessLevel,
                    Attributes.UserAccessLevel,
                    Attributes.EventNotifier,
                    Attributes.Executable,
                    Attributes.UserExecutable,
                    Attributes.AccessRestrictions,
                    Attributes.RolePermissions,
                    Attributes.UserRolePermissions);

                // construct the meta-data object.
                var metadata = new NodeMetadata(target, target.NodeId)
                {
                    NodeClass = target.NodeClass,
                    BrowseName = target.BrowseName,
                    DisplayName = target.DisplayName
                };

                if (values[0].TryGetValue(out uint writeMask) &&
                    values[1].TryGetValue(out uint userWriteMask))
                {
                    metadata.WriteMask = (AttributeWriteMask)(writeMask & userWriteMask);
                }
                if (values[2].TryGetValue(out NodeId dataType))
                {
                    metadata.DataType = dataType;
                }
                if (values[3].TryGetValue(out int valueRank))
                {
                    metadata.ValueRank = valueRank;
                }
                if (values[4].TryGetValue(out ArrayOf<uint> arrayDimensions))
                {
                    metadata.ArrayDimensions = arrayDimensions;
                }
                if (values[5].TryGetValue(out byte accessLevel) &&
                    values[6].TryGetValue(out byte userAccessLevel))
                {
                    metadata.AccessLevel = (byte)(accessLevel & userAccessLevel);
                }

                if (values[7].TryGetValue(out byte eventNotifier))
                {
                    metadata.EventNotifier = eventNotifier;
                }

                if (values[8].TryGetValue(out bool executable) &&
                    values[9].TryGetValue(out bool userExecutable))
                {
                    metadata.Executable = executable && userExecutable;
                }

                if (values[10].TryGetValue(out ushort accessRestriction))
                {
                    metadata.AccessRestrictions = (AccessRestrictionType)accessRestriction;
                }

                if (values[11].TryGetStructure(
                    out ArrayOf<RolePermissionType> rolePermissions))
                {
                    metadata.RolePermissions = rolePermissions;
                }

                if (values[12].TryGetStructure(
                    out ArrayOf<RolePermissionType> userRolePermissions))
                {
                    metadata.UserRolePermissions = userRolePermissions;
                }

                SetDefaultPermissions(systemContext, target, metadata, permissionDefaults);

                // get instance references.
                if (target is BaseInstanceState instance)
                {
                    metadata.TypeDefinition = instance.TypeDefinitionId;
                    metadata.ModellingRule = instance.ModellingRuleId;
                }

                // fill in the common attributes.
                return metadata;
            }
        }

        /// <summary>
        /// Sets the AccessRestrictions, RolePermissions and UserRolePermissions values in the metadata
        /// </summary>
        private static void SetAccessAndRolePermissions(ArrayOf<Variant> values, NodeMetadata metadata)
        {
            if (values[0].TryGetValue(out ushort accessRestrictions))
            {
                metadata.AccessRestrictions = (AccessRestrictionType)accessRestrictions;
            }

            if (values[1].TryGetStructure(
                out ArrayOf<RolePermissionType> rolePermissions))
            {
                metadata.RolePermissions = rolePermissions;
            }

            if (values[2].TryGetStructure(
                out ArrayOf<RolePermissionType> userRolePermissions))
            {
                metadata.UserRolePermissions = userRolePermissions;
            }
        }

        /// <summary>
        /// Reads and caches the Attributes used by the AccessRestrictions and RolePermission validation process
        /// </summary>
        /// <param name="uniqueNodesServiceAttributes">The cache used to save the attributes</param>
        /// <param name="systemContext">The context</param>
        /// <param name="target">The target for which the attributes are read and cached</param>
        /// <param name="key">The key representing the NodeId for which the cache is kept</param>
        /// <param name="defaults">The namespace permissions captured for this operation.</param>
        /// <returns>The values of the attributes</returns>
        private static ArrayOf<Variant> ReadAndCacheValidationAttributes(
            Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributes,
            ServerSystemContext systemContext,
            NodeState target,
            NodeId key,
            NamespaceDefaultPermissions? defaults = null)
        {
            long grantVersion = AsyncCustomNodeManager.SecurityAdminGrantVersion;
            bool dynamicBefore = AsyncCustomNodeManager.RequiresDynamicPermissionReads(target);
            ArrayOf<Variant> values = ReadValidationAttributes(systemContext, target, defaults);
            if (AsyncCustomNodeManager.CanCachePermissionReads(target, dynamicBefore, grantVersion))
            {
                uniqueNodesServiceAttributes[key] = values.ToArray()!;
            }
            else
            {
                uniqueNodesServiceAttributes.Remove(key);
            }

            return values;
        }

        /// <summary>
        /// Reads the Attributes used by the AccessRestrictions and RolePermission validation process
        /// </summary>
        /// <param name="systemContext">The context</param>
        /// <param name="target">The target for which the attributes are read and cached</param>
        /// <param name="defaults">The namespace permissions captured for this operation.</param>
        /// <returns>The values of the attributes</returns>
        private static ArrayOf<Variant> ReadValidationAttributes(
            ServerSystemContext systemContext,
            NodeState target,
            NamespaceDefaultPermissions? defaults = null)
        {
            // This is the list of attributes to be populated by GetNodeMetadata from CustomNodeManagers.
            // The are originating from services in the context of AccessRestrictions and RolePermission validation.
            // For such calls the other attributes are ignored since reading them might trigger unnecessary callbacks
            return AsyncCustomNodeManager.ReadPermissionAwareAttributes(
                target,
                systemContext,
                defaults,
                Attributes.AccessRestrictions,
                Attributes.RolePermissions,
                Attributes.UserRolePermissions);
        }

        /// <summary>
        /// Browses the references from a node managed by the node manager.
        /// </summary>
        /// <remarks>
        /// The continuation point is created for every browse operation and contains the browse parameters.
        /// The node manager can store its state information in the Data and Index properties.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="continuationPoint"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        public virtual void Browse(
            OperationContext context,
            ref ContinuationPoint continuationPoint,
            IList<ReferenceDescription> references)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            if (continuationPoint == null)
            {
                throw new ArgumentNullException(nameof(continuationPoint));
            }

            if (references == null)
            {
                throw new ArgumentNullException(nameof(references));
            }

            ServerSystemContext systemContext = SystemContext.Copy(context);

            // check for valid view.
            ValidateViewDescription(systemContext, continuationPoint.View!);

            INodeBrowser? browser = null;

            // check for valid handle.
            NodeHandle handle =
                IsHandleInNamespace(continuationPoint.NodeToBrowse)
                ?? throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);
            lock (Lock)
            {
                // validate node.
                NodeState source =
                    ValidateNode(systemContext, handle, null!)
                    ?? throw new ServiceResultException(StatusCodes.BadNodeIdUnknown);

                // check if node is in the view.
                if (!IsNodeInView(systemContext, continuationPoint, source))
                {
                    throw new ServiceResultException(StatusCodes.BadNodeNotInView);
                }

                if (context.RoutingSnapshot is { } referenceSnapshot)
                {
                    continuationPoint.ValidateOverrideReferences(referenceSnapshot, source, systemContext);
                }

                // check for previous continuation point.
                browser = continuationPoint.Data as INodeBrowser;

                // fetch list of references.
                if (browser == null)
                {
                    // create a new browser.
                    continuationPoint.Data = browser = OverrideNodeBrowser.Wrap(source.CreateBrowser(
                        systemContext,
                        continuationPoint.View,
                        continuationPoint.ReferenceTypeId,
                        continuationPoint.IncludeSubtypes,
                        continuationPoint.BrowseDirection,
                        default,
                        null,
                        false), context.RoutingSnapshot);
                }
            }
            // A NodeBrowser is single-consumer, and this one is reachable from a continuation
            // point that concurrent BrowseNext calls may share, so the caller serializes it.
            // The async manager does the same through BrowserContext.Semaphore.
            lock (browser)
            {
                // apply filters to references.
                var cache = new Dictionary<NodeId, NodeState>();

                for (IReference? reference = browser.Next();
                    reference != null;
                    reference = browser.Next())
                {
                    if (context.RoutingSnapshot is { } snapshot && continuationPoint.OverrideOwners is not null)
                    {
                        continuationPoint.ValidateOverrideTarget(snapshot, reference.TargetId);
                    }
                    // validate Browse permission
                    ServiceResult serviceResult = ValidateRolePermissions(
                        context,
                        ExpandedNodeId.ToNodeId(reference.TargetId, Server.NamespaceUris),
                        PermissionType.Browse);
                    if (ServiceResult.IsBad(serviceResult))
                    {
                        // ignore reference
                        continue;
                    }
                    // create the type definition reference.
                    ReferenceDescription? description = GetReferenceDescription(
                        systemContext,
                        cache,
                        reference,
                        continuationPoint);

                    if (description == null)
                    {
                        continue;
                    }

                    // check if limit reached.
                    if (continuationPoint.MaxResultsToReturn != 0 &&
                        references.Count >= continuationPoint.MaxResultsToReturn)
                    {
                        browser.Push(reference);
                        return;
                    }

                    references.Add(description);
                }

                // release the continuation point if all done.
                continuationPoint.Dispose();
                continuationPoint = null!;
            }
        }

        /// <summary>
        /// Validates the view description passed to a browse request (throws on error).
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected virtual void ValidateViewDescription(
            ServerSystemContext context,
            ViewDescription view)
        {
            if (ViewDescription.IsDefault(view))
            {
                return;
            }

            ViewDescriptionValidator.ValidateParameters(view);

            // A View may organize nodes of other node managers. The service dispatcher
            // has already checked that the View exists somewhere in the server, so a
            // View this node manager does not own is not an error here (Part 4 §5.9.2).
            // This node manager only returns current references, so a View version or
            // timestamp is rejected whichever node manager owns the View.
            if (view.Timestamp != DateTime.MinValue)
            {
                throw new ServiceResultException(StatusCodes.BadViewTimestampInvalid);
            }

            if (view.ViewVersion != 0)
            {
                throw new ServiceResultException(StatusCodes.BadViewVersionInvalid);
            }
        }

        /// <summary>
        /// Checks if the node is in the view.
        /// </summary>
        protected virtual bool IsNodeInView(
            ServerSystemContext context,
            ContinuationPoint continuationPoint,
            NodeState node)
        {
            if (continuationPoint == null || ViewDescription.IsDefault(continuationPoint.View))
            {
                return true;
            }

            return IsNodeInView(context, continuationPoint!.View!.ViewId, node);
        }

        /// <summary>
        /// Checks if the node is in the view.
        /// </summary>
        protected virtual bool IsNodeInView(
            ServerSystemContext context,
            NodeId viewId,
            NodeState node)
        {
            // The base node manager does not filter by View membership; override to
            // restrict a View. A View owned by another node manager (a View may organize
            // nodes of several) must not fail here either.
            return true;
        }

        /// <summary>
        /// Checks if the reference is in the view.
        /// </summary>
        protected virtual bool IsReferenceInView(
            ServerSystemContext context,
            ContinuationPoint continuationPoint,
            IReference reference)
        {
            return true;
        }

        /// <summary>
        /// Returns the references for the node that meets the criteria specified.
        /// </summary>
        protected virtual ReferenceDescription? GetReferenceDescription(
            ServerSystemContext context,
            Dictionary<NodeId, NodeState> cache,
            IReference reference,
            ContinuationPoint continuationPoint)
        {
            _ = SystemContext.Copy(context);

            // create the type definition reference.
            var description = new ReferenceDescription { NodeId = reference.TargetId };
            description.SetReferenceType(
                continuationPoint.ResultMask,
                reference.ReferenceTypeId,
                !reference.IsInverse);

            // check if reference is in the view.
            if (!IsReferenceInView(context, continuationPoint, reference))
            {
                return null;
            }

            // do not cache target parameters for remote nodes.
            if (reference.TargetId.IsAbsolute)
            {
                // only return remote references if no node class filter is specified.
                if (continuationPoint.NodeClassMask != 0)
                {
                    return null;
                }

                return description;
            }

            if (context.OperationContext?.RoutingSnapshot?.NodeOverrides
                .ContainsKey((NodeId)reference.TargetId) == true)
            {
                description.Unfiltered = true;
                return description;
            }

            NodeState? target = null;

            // check for local reference.

            if (reference is NodeStateReference referenceInfo)
            {
                target = referenceInfo.Target;
            }

            // check for internal reference.
            if (target == null)
            {
                NodeHandle? handle = GetManagerHandle(context, (NodeId)reference.TargetId, null!);

                if (handle != null)
                {
                    target = ValidateNode(context, handle, null!);
                }
            }

            // the target may be a reference to a node in another node manager. In these cases
            // the target attributes must be fetched by the caller. The Unfiltered flag tells the
            // caller to do that.
            if (target == null)
            {
                description.Unfiltered = true;
                return description;
            }

            // apply node class filter.
            if (continuationPoint.NodeClassMask != 0 &&
                ((continuationPoint.NodeClassMask & (uint)target.NodeClass) == 0))
            {
                return null;
            }

            // check if target is in the view.
            if (!IsNodeInView(context, continuationPoint, target))
            {
                return null;
            }

            // look up the type definition.
            NodeId typeDefinition = default;

            if (target is BaseInstanceState instance)
            {
                typeDefinition = instance.TypeDefinitionId;
            }

            // set target attributes.
            description.SetTargetAttributes(
                continuationPoint.ResultMask,
                target.NodeClass,
                target.BrowseName,
                target.DisplayName,
                typeDefinition);

            return description;
        }

        /// <summary>
        /// Returns the target of the specified browse path fragment(s).
        /// </summary>
        /// <remarks>
        /// If reference exists but the node manager does not know the browse name it must
        /// return the NodeId as an unresolvedTargetIds. The caller will try to check the
        /// browse name.
        /// </remarks>
        public virtual void TranslateBrowsePath(
            OperationContext context,
            object sourceHandle,
            RelativePathElement relativePath,
            IList<ExpandedNodeId> targetIds,
            IList<NodeId> unresolvedTargetIds)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();

            // check for valid handle.
            NodeHandle? handle = IsHandleInNamespace(sourceHandle);

            if (handle == null)
            {
                return;
            }

            lock (Lock)
            {
                // validate node.
                NodeState? source = ValidateNode(systemContext, handle, operationCache);

                if (source == null)
                {
                    return;
                }

                // get list of references that relative path.
                INodeBrowser browser = OverrideNodeBrowser.Wrap(source.CreateBrowser(
                    systemContext,
                    null,
                    relativePath.ReferenceTypeId,
                    relativePath.IncludeSubtypes,
                    relativePath.IsInverse ? BrowseDirection.Inverse : BrowseDirection.Forward,
                    context.RoutingSnapshot?.NodeOverrides.Count > 0 ? default : relativePath.TargetName,
                    null,
                    false), context.RoutingSnapshot);

                // check the browse names.
                try
                {
                    for (IReference? reference = browser.Next();
                        reference != null;
                        reference = browser.Next())
                    {
                        // ignore unknown external references.
                        if (reference.TargetId.IsAbsolute)
                        {
                            continue;
                        }

                        if (context.RoutingSnapshot?.NodeOverrides.ContainsKey((NodeId)reference.TargetId) == true)
                        {
                            unresolvedTargetIds.Add((NodeId)reference.TargetId);
                            continue;
                        }

                        NodeState? target = null;

                        // check for local reference.

                        if (reference is NodeStateReference referenceInfo)
                        {
                            target = referenceInfo.Target;
                        }

                        if (target == null)
                        {
                            var targetId = (NodeId)reference.TargetId;

                            // the target may be a reference to a node in another node manager.
                            if (!IsNodeIdInNamespace(targetId))
                            {
                                unresolvedTargetIds.Add((NodeId)reference.TargetId);
                                continue;
                            }

                            // look up the target manually.
                            NodeHandle? targetHandle = GetManagerHandle(
                                systemContext,
                                targetId,
                                operationCache);

                            if (targetHandle == null)
                            {
                                continue;
                            }

                            // validate target.
                            target = ValidateNode(systemContext, targetHandle, operationCache);

                            if (target == null)
                            {
                                continue;
                            }
                        }

                        // check browse name.
                        if (target.BrowseName == relativePath.TargetName &&
                            !targetIds.Contains(reference.TargetId))
                        {
                            targetIds.Add(reference.TargetId);
                        }
                    }
                }
                finally
                {
                    browser.Dispose();
                }
            }
        }

        /// <summary>
        /// Reads the value for the specified attribute.
        /// </summary>
        public virtual void Read(
            OperationContext context,
            double maxAge,
            ArrayOf<ReadValueId> nodesToRead,
            NodeOperationState[] states,
            IList<DataValue> values,
            IList<ServiceResult> errors)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var nodesToValidate = new List<NodeHandle>();

            lock (Lock)
            {
                for (int ii = 0; ii < nodesToRead.Count; ii++)
                {
                    ReadValueId nodeToRead = nodesToRead[ii];

                    // skip items that have already been processed.
                    if (states[ii].Processed)
                    {
                        continue;
                    }

                    // check for valid handle.
                    NodeHandle? handle = GetManagerHandle(
                        systemContext,
                        nodeToRead.NodeId,
                        operationCache);

                    if (handle == null)
                    {
                        continue;
                    }

                    // owned by this node manager.
                    states[ii].Processed = true;

                    // create an initial value (default ctor already sets
                    // WrappedValue = Variant.Null, ServerTimestamp /
                    // SourceTimestamp = DateTimeUtc.MinValue, StatusCode = Good).
                    DataValue value = values[ii] = new DataValue();

                    // check if the node is a area in memory.
                    if (handle.Node == null)
                    {
                        errors[ii] = StatusCodes.BadNodeIdUnknown;

                        // must validate node in a separate operation
                        handle.Index = ii;
                        nodesToValidate.Add(handle);

                        continue;
                    }

                    // Capture the read time before dispatching to the node so a
                    // value produced live during this read (its SourceTimestamp
                    // is at or after this instant) can be told apart from a
                    // stored/static value.
                    DateTimeUtc readTime = DateTimeUtc.Now;

                    // read the attribute value.
                    errors[ii] = handle.Node.ReadAttribute(
                        systemContext,
                        nodeToRead.AttributeId,
                        states[ii].ParsedIndexRange,
                        nodeToRead.DataEncoding,
                        ref value);

                    // Set timestamps after ReadAttribute. ServerTimestamp
                    // reflects when the Server verified the value. A value whose
                    // SourceTimestamp was produced as part of this read (e.g.
                    // ServerStatus children) keeps ServerTimestamp aligned with
                    // SourceTimestamp (issue #2771); a stored/static value is
                    // verified now, so ServerTimestamp is stamped with the
                    // current read time to keep it within the requested MaxAge.
                    if (nodeToRead.AttributeId == Attributes.Value)
                    {
                        if (value.SourceTimestamp == DateTimeUtc.MinValue)
                        {
                            value = value.WithSourceTimestamp(readTime);
                        }
                        value = value.WithServerTimestamp(
                            value.SourceTimestamp >= readTime ? value.SourceTimestamp : readTime);
                    }
                    else if (value.ServerTimestamp == DateTimeUtc.MinValue)
                    {
                        // For non-value attributes, only ServerTimestamp is relevant.
                        value = value.WithServerTimestamp(readTime);
                    }

                    // Commit any With-chain rebindings back into the
                    // results array.
                    values[ii] = value;
#if DEBUG
                    if (nodeToRead.AttributeId == Attributes.Value)
                    {
                        m_logger.Read(nodeToRead.NodeId, value.WrappedValue, nodeToRead.IndexRange);
                    }
#endif
                }

                // check for nothing to do.
                if (nodesToValidate.Count == 0)
                {
                    return;
                }
            }

            // validates the nodes (reads values from the underlying data source if required).
            Read(systemContext, nodesToRead, states, values, errors, nodesToValidate, operationCache);
        }

        /// <summary>
        /// Finds a node in the dynamic cache.
        /// </summary>
        /// <param name="context">The current context.</param>
        /// <param name="handle">The node handle.</param>
        /// <param name="cache">The cache to search.</param>
        /// <returns>The node if found. Null otherwise.</returns>
        protected virtual NodeState? FindNodeInCache(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache)
        {
            // not valid if no root.
            if (handle == null)
            {
                return null;
            }

            // check if previously validated.
            if (handle.Validated)
            {
                return handle.Node;
            }

            // construct id for root node.
            NodeId rootId = handle.RootId;

            if (cache != null)
            {
                // lookup component in local cache for request.
                if (cache.TryGetValue(handle.NodeId, out NodeState? target))
                {
                    return target;
                }

                // lookup root in local cache for request.
                if (!string.IsNullOrEmpty(handle.ComponentPath) &&
                    cache.TryGetValue(rootId, out target))
                {
                    target = target.FindChildBySymbolicName(context, handle.ComponentPath);

                    // component exists.
                    if (target != null)
                    {
                        return target;
                    }
                }
            }

            // lookup component in shared cache.
            return LookupNodeInComponentCache(context, handle);
        }

        /// <summary>
        /// Marks the handle as validated and saves the node in the dynamic cache.
        /// </summary>
        protected virtual NodeState ValidationComplete(
            ServerSystemContext context,
            NodeHandle handle,
            NodeState node,
            IDictionary<NodeId, NodeState> cache)
        {
            handle.Node = node;
            handle.Validated = true;

            if (cache != null && handle != null)
            {
                cache[handle.NodeId] = node;
            }

            return node;
        }

        /// <summary>
        /// Verifies that the specified node exists.
        /// </summary>
        protected virtual NodeState? ValidateNode(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache)
        {
            // lookup in cache.
            NodeState? target = FindNodeInCache(context, handle, cache);

            if (target != null)
            {
                handle.Node = target;
                handle.Validated = true;
                return handle.Node;
            }

            // return default.
            return handle.Node;
        }

        /// <summary>
        /// Validates the nodes and reads the values from the underlying source.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="nodesToRead">The nodes to read.</param>
        /// <param name="states">The processing state of the nodes to read.</param>
        /// <param name="values">The values.</param>
        /// <param name="errors">The errors.</param>
        /// <param name="nodesToValidate">The nodes to validate.</param>
        /// <param name="cache">The cache.</param>
        protected virtual void Read(
            ServerSystemContext context,
            ArrayOf<ReadValueId> nodesToRead,
            NodeOperationState[] states,
            IList<DataValue> values,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToValidate,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToValidate.Count; ii++)
            {
                NodeHandle handle = nodesToValidate[ii];

                lock (Lock)
                {
                    // validate node.
                    NodeState? source = ValidateNode(context, handle, cache);

                    if (source == null)
                    {
                        continue;
                    }

                    ReadValueId nodeToRead = nodesToRead[handle.Index];
                    DataValue value = values[handle.Index];

                    // update the attribute value.
                    errors[handle.Index] = source.ReadAttribute(
                        context,
                        nodeToRead.AttributeId,
                        states[handle.Index].ParsedIndexRange,
                        nodeToRead.DataEncoding,
                        ref value);
                    values[handle.Index] = value;
                }
            }
        }

        /// <summary>
        /// Writes the value for the specified attributes.
        /// </summary>
        public virtual void Write(
            OperationContext context,
            ArrayOf<WriteValue> nodesToWrite,
            NodeOperationState[] states,
            IList<ServiceResult> errors)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var nodesToValidate = new List<NodeHandle>();
            var nodesToNotify = new List<NodeState>();
            List<PendingWriteAudit>? auditsToReport = null;
            List<PendingSemanticChange>? semanticChanges = null;

            lock (Lock)
            {
                for (int ii = 0; ii < nodesToWrite.Count; ii++)
                {
                    WriteValue nodeToWrite = nodesToWrite[ii];

                    // skip items that have already been processed.
                    if (states[ii].Processed)
                    {
                        continue;
                    }

                    // check for valid handle.
                    NodeHandle? handle = GetManagerHandle(
                        systemContext,
                        nodeToWrite.NodeId,
                        operationCache);

                    if (handle == null)
                    {
                        continue;
                    }

                    // owned by this node manager.
                    states[ii].Processed = true;

                    // index range is not supported.
                    if (nodeToWrite.AttributeId != Attributes.Value &&
                        !string.IsNullOrEmpty(nodeToWrite.IndexRange))
                    {
                        errors[ii] = StatusCodes.BadWriteNotSupported;
                        continue;
                    }

                    // check if the node is a area in memory.
                    if (handle.Node == null)
                    {
                        errors[ii] = StatusCodes.BadNodeIdUnknown;

                        // must validate node in a separate operation.
                        handle.Index = ii;
                        nodesToValidate.Add(handle);

                        continue;
                    }

                    // check if the node is AnalogItem and the values are outside the InstrumentRange.
                    if (nodeToWrite.AttributeId == Attributes.Value &&
                        handle.Node is AnalogItemState analogItemState &&
                        analogItemState.InstrumentRange != null)
                    {
                        try
                        {
                            Variant doubleVariant = nodeToWrite.Value.WrappedValue
                               .ConvertTo(BuiltInType.Double);
                            if (doubleVariant.TypeInfo.IsArray)
                            {
                                bool isOutOfRange = false;
                                foreach (double newValue in doubleVariant.GetDoubleArray())
                                {
                                    if (newValue > analogItemState.InstrumentRange.Value.High ||
                                        newValue < analogItemState.InstrumentRange.Value.Low)
                                    {
                                        isOutOfRange = true;
                                        break;
                                    }
                                }
                                if (isOutOfRange)
                                {
                                    errors[ii] = StatusCodes.BadOutOfRange;
                                    continue;
                                }
                            }
                            // a null value has nothing to check (GetDouble would yield 0.0).
                            else if (!doubleVariant.IsNull)
                            {
                                double newValue = doubleVariant.GetDouble();

                                if (newValue > analogItemState.InstrumentRange.Value.High ||
                                    newValue < analogItemState.InstrumentRange.Value.Low)
                                {
                                    errors[ii] = StatusCodes.BadOutOfRange;
                                    continue;
                                }
                            }
                        }
                        catch
                        {
                            //skip the InstrumentRange check if the transformation isn't possible.
                        }
                    }

                    // an OptionSet write is validated and merged with the stored bits (Part 3 8.40).
                    DataValue valueToWrite = nodeToWrite.Value;
                    if (nodeToWrite.AttributeId == Attributes.Value &&
                        handle.Node is BaseVariableState variableToWrite)
                    {
                        ServiceResult? optionSetResult = OptionSetWriteMerge.Apply(
                            systemContext,
                            variableToWrite,
                            states[ii].ParsedIndexRange,
                            ref valueToWrite);

                        if (optionSetResult != null)
                        {
                            errors[ii] = optionSetResult;
                            continue;
                        }
                    }

#if DEBUG
                    m_logger.Write(nodeToWrite.NodeId, nodeToWrite.Value.WrappedValue, nodeToWrite.IndexRange);
#endif
                    var propertyState = handle.Node as PropertyState;
                    Variant previousPropertyValue = propertyState?.Value ?? default;

                    DataValue oldValue = default;

                    if (Server?.Auditing == true)
                    {
                        // read the old value for the purpose of auditing
                        handle.Node.ReadAttribute(
                            systemContext,
                            nodeToWrite.AttributeId,
                            states[ii].ParsedIndexRange,
                            default,
                            ref oldValue);
                    }

                    // write the attribute value.
                    errors[ii] = handle.Node.WriteAttribute(
                        systemContext,
                        nodeToWrite.AttributeId,
                        states[ii].ParsedIndexRange,
                        valueToWrite);

                    // the write value audit event is reported after the lock is released;
                    // its action time is the time of the write, not of the report.
                    if (Server?.Auditing == true)
                    {
                        (auditsToReport ??= []).Add(new PendingWriteAudit(
                            nodeToWrite,
                            oldValue.WrappedValue,
                            errors[ii]?.StatusCode ?? StatusCodes.Good,
                            DateTime.UtcNow));
                    }

                    if (!ServiceResult.IsGood(errors[ii]))
                    {
                        continue;
                    }

                    if (propertyState != null && nodeToWrite.AttributeId == Attributes.Value)
                    {
                        // compare the stored value after the write: the written DataValue
                        // (possibly an IndexRange slice) is not comparable with the old value.
                        // The monitored items of the owner are marked under the lock, so no
                        // later value of the owner is published without the SemanticsChanged
                        // bit; only the SemanticChangeEvent is reported after the lock is released.
                        NodeState? changedNode = MarkSemanticChange(
                            systemContext,
                            propertyState,
                            propertyState.Value,
                            previousPropertyValue,
                            force: false);
                        if (changedNode != null)
                        {
                            (semanticChanges ??= []).Add(new PendingSemanticChange(changedNode, propertyState));
                        }
                    }

                    //not needed for sampling groups
                    if (m_monitoredItemManager is MonitoredNodeMonitoredItemManager)
                    {
                        nodesToNotify.Add(handle.Node);
                    }
                }
            }

            // Events and notifications are reported after releasing the node-manager lock:
            // the event consumers of a monitored node may need the lock (permission checks
            // through GetNodeMetadata) while the reporting thread waits for room in their
            // bounded channel, which would deadlock with the lock held.
            if (auditsToReport != null)
            {
                foreach (PendingWriteAudit audit in auditsToReport)
                {
                    Server.ReportAuditWriteUpdateEvent(
                        systemContext,
                        audit.NodeToWrite,
                        audit.OldValue,
                        audit.StatusCode,
                        audit.ActionTimeStamp,
                        m_logger);
                }
            }

            if (semanticChanges != null)
            {
                foreach (PendingSemanticChange change in semanticChanges)
                {
                    RaiseSemanticChangeEvent(systemContext, change.Node, change.Property);
                }
            }

            foreach (NodeState node in nodesToNotify)
            {
                // Publish notifications after releasing the node-manager lock.
                node.ClearChangeMasks(systemContext, true);
            }

            // check for nothing to do.
            if (nodesToValidate.Count == 0)
            {
                return;
            }

            // validates the nodes and writes the value to the underlying system.
            Write(systemContext, nodesToWrite, states, errors, nodesToValidate, operationCache);
        }

        /// <summary>
        /// A write audit event that is reported once the node-manager lock is released.
        /// </summary>
        private readonly struct PendingWriteAudit
        {
            public PendingWriteAudit(WriteValue nodeToWrite, Variant oldValue, StatusCode statusCode, DateTime actionTimeStamp)
            {
                NodeToWrite = nodeToWrite;
                OldValue = oldValue;
                StatusCode = statusCode;
                ActionTimeStamp = actionTimeStamp;
            }

            public WriteValue NodeToWrite { get; }
            public Variant OldValue { get; }
            public StatusCode StatusCode { get; }
            public DateTime ActionTimeStamp { get; }
        }

        /// <summary>
        /// A semantic change whose monitored items were marked under the node-manager lock
        /// and whose SemanticChangeEvent is raised once the lock is released.
        /// </summary>
        private readonly struct PendingSemanticChange
        {
            public PendingSemanticChange(NodeState node, PropertyState property)
            {
                Node = node;
                Property = property;
            }

            public NodeState Node { get; }
            public PropertyState Property { get; }
        }

        /// <summary>
        /// Reports that server or application code changed the value of a Property, so that
        /// a change of a Property with semantic meaning is handled like a change made through
        /// the Write service (Part 3 5.6.2): a SemanticChangeEvent is raised and the
        /// SemanticsChanged bit is set on the next value notification of the monitored items
        /// of the Property's owner.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Assigning a Property value directly (for example <c>analogItem.EURange.Value = ...</c>)
        /// does not raise a SemanticChangeEvent by itself. Call this method after such an
        /// assignment, passing the value the Property had before.
        /// </para>
        /// <para>
        /// A change is reported only if the value differs from
        /// <paramref name="previousValue"/> and the Property has semantic meaning: its
        /// AccessLevelEx has the SemanticChange bit set, or it is one of the Properties that
        /// Part 8 defines as semantic for the owning DataItem (EURange, EngineeringUnits,
        /// InstrumentRange, Title, AxisDefinition, X/Y/ZAxisDefinition, TrueState, FalseState,
        /// EnumStrings). Use <see cref="ReportSemanticChange(ISystemContext, PropertyState)"/>
        /// to report a change unconditionally.
        /// </para>
        /// </remarks>
        /// <param name="context">The context of the change; the node manager's context if <c>null</c>.</param>
        /// <param name="property">The Property whose value was changed.</param>
        /// <param name="previousValue">The value of the Property before the change.</param>
        /// <returns><c>true</c> if a semantic change was reported.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="property"/> is <c>null</c>.</exception>
        public bool ReportPropertyValueChanged(
            ISystemContext? context,
            PropertyState property,
            Variant previousValue)
        {
            if (property == null)
            {
                throw new ArgumentNullException(nameof(property));
            }

            return CheckIfSemanticsHaveChanged(
                context ?? SystemContext,
                property,
                property.Value,
                previousValue,
                force: false);
        }

        /// <summary>
        /// Reports unconditionally that the semantics of the owner of
        /// <paramref name="property"/> changed (Part 3 5.6.2): a SemanticChangeEvent is raised
        /// for the owner and the SemanticsChanged bit is set on the next value notification of
        /// the monitored items of the owner's Value.
        /// </summary>
        /// <param name="context">The context of the change; the node manager's context if <c>null</c>.</param>
        /// <param name="property">The Property whose change altered the semantics of its owner.</param>
        /// <exception cref="ArgumentNullException"><paramref name="property"/> is <c>null</c>.</exception>
        public void ReportSemanticChange(ISystemContext? context, PropertyState property)
        {
            if (property == null)
            {
                throw new ArgumentNullException(nameof(property));
            }

            CheckIfSemanticsHaveChanged(
                context ?? SystemContext,
                property,
                default,
                default,
                force: true);
        }

        private bool CheckIfSemanticsHaveChanged(
            ISystemContext systemContext,
            PropertyState property,
            Variant newPropertyValue,
            Variant previousPropertyValue,
            bool force = false)
        {
            NodeState? changedNode = MarkSemanticChange(
                systemContext,
                property,
                newPropertyValue,
                previousPropertyValue,
                force);

            if (changedNode != null)
            {
                RaiseSemanticChangeEvent(systemContext, changedNode, property);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Queues the semantic resample (SemanticsChanged bit) on the monitored items of the
        /// owner of a changed Property and returns the node to raise the SemanticChangeEvent
        /// for, or <c>null</c> if the change has no semantic meaning.
        /// </summary>
        private NodeState? MarkSemanticChange(
            ISystemContext systemContext,
            PropertyState property,
            Variant newPropertyValue,
            Variant previousPropertyValue,
            bool force)
        {
            // check if the changed property is one that can trigger semantic changes
            string? propertyName = property.BrowseName.Name;
            bool hasSemanticChangeFlag = force || AsyncCustomNodeManager.HasSemanticChangeFlag(property);

            if (!hasSemanticChangeFlag &&
                propertyName is not BrowseNames.EURange
                    and not BrowseNames.InstrumentRange
                    and not BrowseNames.EngineeringUnits
                    and not BrowseNames.Title
                    and not BrowseNames.AxisDefinition
                    and not BrowseNames.FalseState
                    and not BrowseNames.TrueState
                    and not BrowseNames.EnumStrings
                    and not BrowseNames.XAxisDefinition
                    and not BrowseNames.YAxisDefinition
                    and not BrowseNames.ZAxisDefinition)
            {
                return null;
            }

            // ceck if property value changed
            if (!force && Utils.IsEqual(newPropertyValue, previousPropertyValue))
            {
                return null;
            }

            // the SemanticChangeEvent is raised once per change, whether or not the
            // owning node is monitored (Part 3 5.6.2).
            NodeState? changedNode = property.Parent;
            if (changedNode != null &&
                !hasSemanticChangeFlag &&
                !AsyncCustomNodeManager.IsSemanticChangeProperty(changedNode, propertyName))
            {
                return null;
            }

            foreach (KeyValuePair<uint, IMonitoredItem> kvp in MonitoredItems)
            {
                if (kvp.Value is not ISampledDataChangeMonitoredItem monitoredItem ||
                    monitoredItem.AttributeId != Attributes.Value)
                {
                    continue;
                }

                // Try to get the node from the handle
                if (monitoredItem.ManagerHandle is not NodeHandle handle || handle.Node == null)
                {
                    continue;
                }

                NodeState node = handle.Node;
                BaseInstanceState? propertyState = node.FindChild(
                    systemContext,
                    property.BrowseName);

                if (propertyState != null &&
                    propertyState.NodeId == property.NodeId &&
                    (hasSemanticChangeFlag || AsyncCustomNodeManager.IsSemanticChangeProperty(node, propertyName)))
                {
                    m_monitoredItemManager.TryQueueSemanticResample(node, monitoredItem);

                    changedNode ??= node;
                }
            }

            return changedNode;
        }

        /// <summary>
        /// Raises a semantic change event to notify clients that the structure or meaning of a node has changed.
        /// </summary>
        protected void RaiseSemanticChangeEvent(ISystemContext systemContext, NodeState node, PropertyState property)
        {
            var e = new SemanticChangeEventState(null);

            var message = new TranslationInfo(
                "SemanticChangeEvent",
                "en-US",
                "SemanticChangeEvent.");

            e.Initialize(systemContext, null, EventSeverity.Min, new LocalizedText(message));

            e.SetChildValue(
                systemContext,
                BrowseNames.SourceNode,
                ObjectIds.Server,
                false);
            e.SetChildValue(systemContext, BrowseNames.SourceName, "Server", false);

            e.CreateOrReplaceChanges(systemContext, null);

            e!.Changes!.Value = new[]
                            {
                                new SemanticChangeStructureDataType
                                {
                                    Affected = node.NodeId,
                                    AffectedType = (node as BaseInstanceState)?.TypeDefinitionId ?? NodeId.Null
                                }
                            }.ToArrayOf();

            Server.ReportEvent(e);
        }

        /// <summary>
        /// Raises a GeneralModelChangeEvent to notify clients that nodes or references
        /// have been added or removed in the address space. Per Part 5 §6.4.32,
        /// changes should be aggregated and reported in batches.
        /// </summary>
        /// <remarks>
        /// Per Part 5 §9.32.2 only nodes that carry a <c>NodeVersion</c>
        /// property may trigger a <c>ModelChangeEvent</c>. When
        /// <see cref="RequireNodeVersionForModelChange"/> is <c>true</c>
        /// (the default), entries whose Affected node is owned by this
        /// node manager and lacks a <c>NodeVersion</c> are dropped. The
        /// affected nodes that survive the filter have their NodeVersion
        /// bumped.
        /// </remarks>
        /// <param name="systemContext">The system context.</param>
        /// <param name="changes">The aggregated set of model changes.</param>
        protected void RaiseGeneralModelChangeEvent(
            ISystemContext systemContext,
            ArrayOf<ModelChangeStructureDataType> changes)
        {
            if (changes.Count == 0)
            {
                return;
            }

            if (RequireNodeVersionForModelChange)
            {
                changes = FilterChangesByNodeVersion(systemContext, changes);
                if (changes.Count == 0)
                {
                    return;
                }
            }

            var e = new GeneralModelChangeEventState(null);

            var message = new TranslationInfo(
                "GeneralModelChangeEvent",
                "en-US",
                "Address space model changed.");

            e.Initialize(systemContext, null, EventSeverity.Low, new LocalizedText(message));

            e.SetChildValue(
                systemContext,
                BrowseNames.SourceNode,
                ObjectIds.Server,
                false);
            e.SetChildValue(systemContext, BrowseNames.SourceName, "Server", false);

            e.CreateOrReplaceChanges(systemContext, null);
            e!.Changes!.Value = changes;

            Server.ReportEvent(e);
        }

        /// <summary>
        /// Raises a <c>BaseModelChangeEvent</c> for the supplied source
        /// node — used when something about the address space changed
        /// but the framework cannot describe the change as a list of
        /// <c>ModelChangeStructureDataType</c> entries (Part 5 §9.32.5).
        /// </summary>
        /// <remarks>
        /// The default source is <see cref="ObjectIds.Server"/> per
        /// Part 5 §9.32.3, which models the whole address space as the
        /// default View.
        /// </remarks>
        protected void RaiseBaseModelChangeEvent(
            ISystemContext systemContext,
            NodeId sourceNode = default)
        {
            NodeId effectiveSource = sourceNode.IsNull ? ObjectIds.Server : sourceNode;

            var e = new BaseModelChangeEventState(null);

            var message = new TranslationInfo(
                "BaseModelChangeEvent",
                "en-US",
                "Address space model changed.");

            e.Initialize(systemContext, null, EventSeverity.Low, new LocalizedText(message));

            e.SetChildValue(systemContext, BrowseNames.SourceNode, effectiveSource, false);
            e.SetChildValue(systemContext, BrowseNames.SourceName, "Server", false);

            Server.ReportEvent(e);
        }

        /// <summary>
        /// Returns a new <see cref="ArrayOf{T}"/> containing only those
        /// <see cref="ModelChangeStructureDataType"/> entries whose
        /// Affected node carries a <c>NodeVersion</c> property — when
        /// the node is owned by this node manager. Affected nodes that
        /// belong to a different node manager (or that cannot be
        /// resolved) pass through unchanged. Bumps the NodeVersion of
        /// every entry that is kept.
        /// </summary>
        private ArrayOf<ModelChangeStructureDataType> FilterChangesByNodeVersion(
            ISystemContext systemContext,
            ArrayOf<ModelChangeStructureDataType> changes)
        {
            var kept = new List<ModelChangeStructureDataType>(changes.Count);
            for (int ii = 0; ii < changes.Count; ii++)
            {
                ModelChangeStructureDataType entry = changes[ii];
                NodeId affected = entry.Affected;

                if (affected.IsNull)
                {
                    continue;
                }

                if (!PredefinedNodes.TryGetValue(affected, out NodeState? affectedNode))
                {
                    kept.Add(entry);
                    continue;
                }

                if (!affectedNode.HasNodeVersion())
                {
                    continue;
                }

                affectedNode.BumpNodeVersion(systemContext);
                kept.Add(entry);
            }

            return new ArrayOf<ModelChangeStructureDataType>(kept.ToArray());
        }

        /// <summary>
        /// The model change aggregator used by <see cref="CreateNode"/> /
        /// <see cref="DeleteNode"/> to batch address-space changes per
        /// publish cycle. Custom node managers can also call
        /// <c>ModelChangeAggregator.Record*</c> directly when mutating
        /// the address space outside the standard hooks, then call
        /// <see cref="EmitModelChange"/> to publish.
        /// </summary>
        protected ModelChangeAggregator ModelChangeAggregator { get; }
            = new ModelChangeAggregator();

        /// <summary>
        /// Gets or sets whether the framework automatically emits
        /// <c>GeneralModelChangeEventType</c> from <see cref="CreateNode"/>
        /// / <see cref="DeleteNode"/>. Default: <c>true</c>. Set to
        /// <c>false</c> if the derived node manager prefers manual control
        /// over event emission (e.g. to batch many operations and emit
        /// once at the end).
        /// </summary>
        public bool ModelChangeEmissionEnabled { get; set; } = true;

        /// <summary>
        /// Gets or sets whether <see cref="RaiseGeneralModelChangeEvent"/>
        /// and the auto-emit paths require the affected node to carry a
        /// <c>NodeVersion</c> property (per Part 5 §9.32.2). When
        /// <c>true</c> (the default) nodes without a NodeVersion neither
        /// appear in the emitted <c>Changes[]</c> array nor cause a
        /// <c>GeneralModelChangeEvent</c> to be raised on their own.
        /// Set to <c>false</c> to opt back into the legacy
        /// unconditional behaviour.
        /// </summary>
        public bool RequireNodeVersionForModelChange { get; set; } = true;

        /// <summary>
        /// Marks <paramref name="node"/> as eligible to trigger
        /// <c>ModelChangeEvents</c> by attaching a <c>NodeVersion</c>
        /// property in this manager's primary namespace if none is
        /// present, and wiring an <c>OnWriteValue</c> handler that
        /// posts a <c>BaseModelChangeEvent</c> whenever the property is
        /// written by an external client (Part 5 §9.32.2). Idempotent.
        /// </summary>
        /// <param name="node">The node to enable tracking on.</param>
        /// <param name="namespaceIndex">
        /// Optional namespace index for the new NodeVersion property.
        /// Defaults to this manager's <see cref="NamespaceIndex"/>.
        /// </param>
        /// <returns>The existing or newly attached NodeVersion property.</returns>
        public PropertyState<string> EnableModelChangeTrackingFor(NodeState node, ushort? namespaceIndex = null)
        {
            return node.EnableModelChangeTracking(
                namespaceIndex ?? NamespaceIndex,
                (ctx, owner) => RaiseBaseModelChangeEvent(ctx, owner.NodeId));
        }

        /// <summary>
        /// Drains the <see cref="ModelChangeAggregator"/> and emits a
        /// single <c>GeneralModelChangeEvent</c> with the accumulated
        /// changes. No-op when no changes are pending.
        /// </summary>
        protected void EmitModelChange(ISystemContext systemContext)
        {
            if (!ModelChangeAggregator.HasPending)
            {
                return;
            }
            ArrayOf<ModelChangeStructureDataType> changes = ModelChangeAggregator.Drain();
            RaiseGeneralModelChangeEvent(systemContext, changes);
        }

        /// <summary>
        /// Validates the nodes and writes the value to the underlying system.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="nodesToWrite">The nodes to write.</param>
        /// <param name="states">The processing state of the nodes to write.</param>
        /// <param name="errors">The errors.</param>
        /// <param name="nodesToValidate">The nodes to validate.</param>
        /// <param name="cache">The cache.</param>
        protected virtual void Write(
            ServerSystemContext context,
            ArrayOf<WriteValue> nodesToWrite,
            NodeOperationState[] states,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToValidate,
            IDictionary<NodeId, NodeState> cache)
        {
            // validates the nodes (reads values from the underlying data source if required).
            for (int ii = 0; ii < nodesToValidate.Count; ii++)
            {
                NodeHandle handle = nodesToValidate[ii];
                NodeState? sourceToNotify = null;
                PendingWriteAudit? audit = null;

                lock (Lock)
                {
                    // validate node.
                    NodeState? source = ValidateNode(context, handle, cache);
                    WriteValue nodeToWrite = nodesToWrite[handle.Index];

                    if (source == null)
                    {
                        // Part 4 §6.5.8: the item is already marked processed with
                        // BadNodeIdUnknown, so the dispatcher cannot audit it; do it here.
                        if (Server?.Auditing == true)
                        {
                            audit = new PendingWriteAudit(
                                nodeToWrite,
                                Variant.Null,
                                errors[handle.Index]?.StatusCode ?? StatusCodes.BadNodeIdUnknown,
                                DateTime.UtcNow);
                        }
                    }
                    else
                    {
                        DataValue oldValue = default;
                        if (Server?.Auditing == true)
                        {
                            // read the old value for the purpose of auditing
                            source.ReadAttribute(
                                context,
                                nodeToWrite.AttributeId,
                                states[handle.Index].ParsedIndexRange,
                                default,
                                ref oldValue);
                        }

                        // write the attribute value.
                        errors[handle.Index] = source.WriteAttribute(
                            context,
                            nodeToWrite.AttributeId,
                            states[handle.Index].ParsedIndexRange,
                            nodeToWrite.Value);

                        // Part 4 §6.5.8: writes through this path are audited like the others.
                        if (Server?.Auditing == true)
                        {
                            audit = new PendingWriteAudit(
                                nodeToWrite,
                                oldValue.WrappedValue,
                                errors[handle.Index]?.StatusCode ?? StatusCodes.Good,
                                DateTime.UtcNow);
                        }

                        sourceToNotify = source;
                    }
                }

                // Publish notifications and the audit event after releasing the node-manager lock.
                if (audit is PendingWriteAudit pending)
                {
                    Server.ReportAuditWriteUpdateEvent(
                        context,
                        pending.NodeToWrite,
                        pending.OldValue,
                        pending.StatusCode,
                        pending.ActionTimeStamp,
                        m_logger);
                }
                sourceToNotify?.ClearChangeMasks(context, false);
            }
        }

        /// <summary>
        /// Reads the history for the specified nodes.
        /// </summary>
        public virtual void HistoryRead(
            OperationContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ArrayOf<HistoryReadValueId> nodesToRead,
            IList<HistoryReadResult> results,
            IList<ServiceResult> errors)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var nodesToProcess = new List<NodeHandle>();
            List<NodeHandle>? deferred = null;

            lock (Lock)
            {
                for (int ii = 0; ii < nodesToRead.Count; ii++)
                {
                    HistoryReadValueId nodeToRead = nodesToRead[ii];

                    // skip items that have already been processed.
                    if (nodeToRead.Processed)
                    {
                        continue;
                    }

                    // check for valid handle.
                    NodeHandle? handle = GetManagerHandle(
                        systemContext,
                        nodeToRead.NodeId,
                        operationCache);

                    if (handle == null)
                    {
                        continue;
                    }

                    // owned by this node manager.
                    nodeToRead.Processed = true;

                    // create an initial result.
                    HistoryReadResult result = results[ii] = new HistoryReadResult();

                    result.HistoryData = default;
                    result.ContinuationPoint = default;
                    result.StatusCode = StatusCodes.Good;

                    // check if the node is a area in memory.
                    if (handle.Node == null)
                    {
                        errors[ii] = StatusCodes.BadNodeIdUnknown;

                        // must validate node in a separate operation
                        handle.Index = ii;
                        nodesToProcess.Add(handle);
                        (deferred ??= []).Add(handle);

                        continue;
                    }

                    errors[ii] = StatusCodes.BadHistoryOperationUnsupported;

                    // check for data history variable.

                    if (handle.Node is BaseVariableState variable &&
                        (variable.AccessLevel & AccessLevels.HistoryRead) != 0)
                    {
                        // enforce the effective user access level for the current
                        // session: a node may advertise HistoryRead in AccessLevel
                        // but deny it to the current user via UserAccessLevel.
                        ServiceResult access = ValidateHistoryVariableAccess(
                            systemContext,
                            variable,
                            AccessLevels.HistoryRead,
                            PermissionType.ReadHistory);
                        if (ServiceResult.IsBad(access))
                        {
                            errors[ii] = access;
                            continue;
                        }

                        handle.Index = ii;
                        nodesToProcess.Add(handle);
                        continue;
                    }

                    // check for event history object.

                    if (handle.Node is BaseObjectState notifier &&
                        (notifier.EventNotifier & EventNotifiers.HistoryRead) != 0)
                    {
                        handle.Index = ii;
                        nodesToProcess.Add(handle);
                    }
                }

                // check for nothing to do.
                if (nodesToProcess.Count == 0)
                {
                    return;
                }
            }

            // the access checks above need the node: apply them to the handles
            // that are resolved only now.
            ValidateDeferredAnnotationsAccess(
                systemContext,
                deferred,
                default,
                errors,
                nodesToProcess,
                operationCache);
            if (nodesToProcess.Count == 0)
            {
                return;
            }

            // validates the nodes (reads values from the underlying data source if required).
            HistoryRead(
                systemContext,
                details,
                timestampsToReturn,
                releaseContinuationPoints,
                nodesToRead,
                results,
                errors,
                nodesToProcess,
                operationCache);
        }

        /// <summary>
        /// Returns the historian provider for a node. Default returns
        /// <c>null</c> which causes the dispatcher to fall back to the
        /// server-wide <see cref="IHistorianProviderRegistry"/>.
        /// </summary>
        protected virtual IHistorianProvider? GetHistorianProvider(NodeState node)
        {
            return null;
        }

        private IHistorianProvider? ResolveHistorianProvider(NodeState node)
        {
            return HistorianDispatcher.ResolveProvider(Server, node, GetHistorianProvider(node));
        }

        /// <summary>
        /// Resolves a data historian only for a variable node.
        /// </summary>
        private bool TryResolveDataHistorianProvider(
            NodeState node,
            [NotNullWhen(true)] out IHistorianProvider? provider)
        {
            provider = node is BaseVariableState ? ResolveHistorianProvider(node) : null;
            return provider != null;
        }

        /// <summary>
        /// Releases the continuation points.
        /// </summary>
        protected virtual void HistoryReleaseContinuationPoints(
            ServerSystemContext context,
            ArrayOf<HistoryReadValueId> nodesToRead,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                errors[handle.Index] = HistorianDispatcher.ReleaseContinuationPoint(
                    context, nodesToRead[handle.Index]);
            }
        }

        /// <summary>
        /// Reads raw history data.
        /// </summary>
        protected virtual void HistoryReadRawModified(
            ServerSystemContext context,
            ReadRawModifiedDetails details,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<HistoryReadValueId> nodesToRead,
            IList<HistoryReadResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                if (HistorianDispatcher.IsAnnotationsProperty(source))
                {
                    BaseVariableState? parent = HistorianDispatcher.GetAnnotationsParent(source);
                    if (parent == null)
                    {
                        errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                        continue;
                    }
                    IHistorianProvider? annotationProvider = ResolveHistorianProvider(parent);
                    if (annotationProvider == null)
                    {
                        errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                        continue;
                    }
                    errors[handle.Index] = HistorianDispatcher.DispatchAnnotationReadAsync(
                        context, annotationProvider, parent, nodesToRead[handle.Index],
                        details, timestampsToReturn, results[handle.Index], CancellationToken.None)
                        .AsTask().GetAwaiter().GetResult();
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                    continue;
                }

                errors[handle.Index] = HistorianDispatcher.DispatchRawReadAsync(
                    context, provider, source, nodesToRead[handle.Index],
                    details, timestampsToReturn, results[handle.Index], CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Reads processed history data.
        /// </summary>
        protected virtual void HistoryReadProcessed(
            ServerSystemContext context,
            ReadProcessedDetails details,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<HistoryReadValueId> nodesToRead,
            IList<HistoryReadResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                    continue;
                }

                NodeId aggregateId = !details.AggregateType.IsNull && details.AggregateType.Count > 0
                    ? (handle.Index < details.AggregateType.Count
                        ? details.AggregateType[handle.Index]
                        : details.AggregateType[0])
                    : NodeId.Null;

                errors[handle.Index] = HistorianDispatcher.DispatchProcessedReadAsync(
                    context, provider, source, nodesToRead[handle.Index],
                    details, aggregateId, timestampsToReturn, results[handle.Index],
                    CancellationToken.None).AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Reads history data at specified times.
        /// </summary>
        protected virtual void HistoryReadAtTime(
            ServerSystemContext context,
            ReadAtTimeDetails details,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<HistoryReadValueId> nodesToRead,
            IList<HistoryReadResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                    continue;
                }

                errors[handle.Index] = HistorianDispatcher.DispatchAtTimeReadAsync(
                    context, provider, source, nodesToRead[handle.Index],
                    details, timestampsToReturn, results[handle.Index], CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Reads history events.
        /// </summary>
        protected virtual void HistoryReadEvents(
            ServerSystemContext context,
            ReadEventDetails details,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<HistoryReadValueId> nodesToRead,
            IList<HistoryReadResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                IHistorianProvider? provider = ResolveHistorianProvider(source);
                if (provider == null)
                {
                    errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                    continue;
                }

                errors[handle.Index] = HistorianDispatcher.DispatchEventReadAsync(
                    context, provider, source, nodesToRead[handle.Index],
                    details, timestampsToReturn, results[handle.Index], CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Validates the nodes and reads the values from the underlying source.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected virtual void HistoryRead(
            ServerSystemContext context,
            HistoryReadDetails details,
            TimestampsToReturn timestampsToReturn,
            bool releaseContinuationPoints,
            ArrayOf<HistoryReadValueId> nodesToRead,
            IList<HistoryReadResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            // check if continuation points are being released.
            if (releaseContinuationPoints)
            {
                HistoryReleaseContinuationPoints(
                    context,
                    nodesToRead,
                    errors,
                    nodesToProcess,
                    cache);

                return;
            }

            bool timestampsInvalid = details is ReadEventDetails
                ? timestampsToReturn is not TimestampsToReturn.Source and
                    not TimestampsToReturn.Server and
                    not TimestampsToReturn.Both and
                    not TimestampsToReturn.Neither
                : timestampsToReturn is < TimestampsToReturn.Source or
                    >= TimestampsToReturn.Neither;
            if (timestampsInvalid)
            {
                throw new ServiceResultException(StatusCodes.BadTimestampsToReturnInvalid);
            }

            // handle raw data request.

            if (details is ReadRawModifiedDetails readRawModifiedDetails)
            {
                // at least one must be provided.
                if (readRawModifiedDetails.StartTime == DateTime.MinValue &&
                    readRawModifiedDetails.EndTime == DateTime.MinValue)
                {
                    // Fewer than two of {startTime, endTime, numValuesPerNode} were
                    // specified: the details are invalid (OPC UA Part 11 6.5.3.2),
                    // which is reported with Bad_HistoryOperationInvalid.
                    throw new ServiceResultException(StatusCodes.BadHistoryOperationInvalid);
                }

                // if one is null the num values must be provided.
                if (readRawModifiedDetails.StartTime == DateTime.MinValue ||
                    readRawModifiedDetails.EndTime == DateTime.MinValue)
                {
                    if (readRawModifiedDetails.NumValuesPerNode == 0)
                    {
                        throw new ServiceResultException(StatusCodes.BadHistoryOperationInvalid);
                    }
                }

                HistoryReadRawModified(
                    context,
                    readRawModifiedDetails,
                    timestampsToReturn,
                    nodesToRead,
                    results,
                    errors,
                    nodesToProcess,
                    cache);

                return;
            }

            // handle processed data request.

            if (details is ReadProcessedDetails readProcessedDetails)
            {
                // check the list of aggregates.
                if (readProcessedDetails.AggregateType.Count != nodesToRead.Count)
                {
                    throw new ServiceResultException(StatusCodes.BadAggregateListMismatch);
                }

                // check start/end time.
                if (readProcessedDetails.StartTime == DateTime.MinValue ||
                    readProcessedDetails.EndTime == DateTime.MinValue)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidTimestampArgument);
                }

                HistoryReadProcessed(
                    context,
                    readProcessedDetails,
                    timestampsToReturn,
                    nodesToRead,
                    results,
                    errors,
                    nodesToProcess,
                    cache);

                return;
            }

            // handle raw data at time request.

            if (details is ReadAtTimeDetails readAtTimeDetails)
            {
                HistoryReadAtTime(
                    context,
                    readAtTimeDetails,
                    timestampsToReturn,
                    nodesToRead,
                    results,
                    errors,
                    nodesToProcess,
                    cache);

                return;
            }

            // handle read events request.

            if (details is ReadEventDetails readEventDetails)
            {
                // check start/end time and max values.
                if (readEventDetails.NumValuesPerNode == 0)
                {
                    if (readEventDetails.StartTime == DateTime.MinValue ||
                        readEventDetails.EndTime == DateTime.MinValue)
                    {
                        throw new ServiceResultException(StatusCodes.BadInvalidTimestampArgument);
                    }
                }
                else if (readEventDetails.StartTime == DateTime.MinValue &&
                    readEventDetails.EndTime == DateTime.MinValue)
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidTimestampArgument);
                }

                // validate the event filter.
                EventFilter.Result result = readEventDetails.Filter.Validate(
                    new FilterContext(Server.NamespaceUris, Server.TypeTree, context, Server.Telemetry));

                if (ServiceResult.IsBad(result.Status))
                {
                    throw new ServiceResultException(result.Status);
                }

                // HistoryRead has no per-clause filter result, so keep rejecting a filter
                // with any invalid select clause.
                if (result.HasSelectClauseErrors)
                {
                    throw new ServiceResultException(StatusCodes.BadEventFilterInvalid);
                }

                // read the event history.
                HistoryReadEvents(
                    context,
                    readEventDetails,
                    timestampsToReturn,
                    nodesToRead,
                    results,
                    errors,
                    nodesToProcess,
                    cache);
            }
        }

        /// <summary>
        /// Updates the history for the specified nodes.
        /// </summary>
        public virtual void HistoryUpdate(
            OperationContext context,
            Type detailsType,
            ArrayOf<HistoryUpdateDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var nodesToProcess = new List<NodeHandle>();
            List<NodeHandle>? deferred = null;

            lock (Lock)
            {
                for (int ii = 0; ii < nodesToUpdate.Count; ii++)
                {
                    HistoryUpdateDetails nodeToUpdate = nodesToUpdate[ii];

                    // skip items that have already been processed.
                    if (nodeToUpdate.Processed)
                    {
                        continue;
                    }
                    if (nodeToUpdate.GetType() != detailsType)
                    {
                        continue;
                    }

                    // check for valid handle.
                    NodeHandle? handle = GetManagerHandle(
                        systemContext,
                        nodeToUpdate.NodeId,
                        operationCache);

                    if (handle == null)
                    {
                        continue;
                    }

                    // owned by this node manager.
                    nodeToUpdate.Processed = true;

                    // create an initial result.
                    HistoryUpdateResult result = results[ii] = new HistoryUpdateResult();
                    result.StatusCode = StatusCodes.Good;

                    // check if the node is a area in memory.
                    if (handle.Node == null)
                    {
                        errors[ii] = StatusCodes.BadNodeIdUnknown;

                        // must validate node in a separate operation
                        handle.Index = ii;
                        nodesToProcess.Add(handle);
                        (deferred ??= []).Add(handle);
                        continue;
                    }

                    errors[ii] = StatusCodes.BadHistoryOperationUnsupported;

                    // check for data history variable.

                    if (handle.Node is BaseVariableState variable &&
                        (variable.AccessLevel & AccessLevels.HistoryWrite) != 0)
                    {
                        ServiceResult access = ValidateHistoryVariableAccess(
                            systemContext,
                            variable,
                            AccessLevels.HistoryWrite,
                            MasterNodeManager.DetermineHistoryAccessPermission(nodeToUpdate));
                        if (ServiceResult.IsBad(access))
                        {
                            errors[ii] = access;
                            continue;
                        }

                        handle.Index = ii;
                        nodesToProcess.Add(handle);
                        continue;
                    }

                    // check for event history object.

                    if (handle.Node is BaseObjectState notifier &&
                        (notifier.EventNotifier & EventNotifiers.HistoryWrite) != 0)
                    {
                        handle.Index = ii;
                        nodesToProcess.Add(handle);
                    }
                }

                // check for nothing to do.
                if (nodesToProcess.Count == 0)
                {
                    return;
                }
            }

            // the access checks above need the node: apply them to the handles
            // that are resolved only now.
            ValidateDeferredAnnotationsAccess(
                systemContext,
                deferred,
                nodesToUpdate,
                errors,
                nodesToProcess,
                operationCache);
            if (nodesToProcess.Count == 0)
            {
                return;
            }

            // validates the nodes and updates.
            HistoryUpdate(
                systemContext,
                detailsType,
                nodesToUpdate,
                results,
                errors,
                nodesToProcess,
                operationCache);
        }

        /// <summary>
        /// Validates the nodes and updates the history.
        /// </summary>
        protected virtual void HistoryUpdate(
            ServerSystemContext context,
            Type detailsType,
            ArrayOf<HistoryUpdateDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            // handle update data request.
            if (detailsType == typeof(UpdateDataDetails))
            {
                var details = new UpdateDataDetails[nodesToUpdate.Count];

                for (int ii = 0; ii < details.Length; ii++)
                {
                    details[ii] = nodesToUpdate[ii] as UpdateDataDetails ??
                        new UpdateDataDetails();
                }

                HistoryUpdateData(context, details, results, errors, nodesToProcess, cache);

                return;
            }

            // handle update structure data request.
            if (detailsType == typeof(UpdateStructureDataDetails))
            {
                var details = new UpdateStructureDataDetails[nodesToUpdate.Count];

                for (int ii = 0; ii < details.Length; ii++)
                {
                    details[ii] = nodesToUpdate[ii] as
                        UpdateStructureDataDetails ??
                        new UpdateStructureDataDetails();
                }

                HistoryUpdateStructureData(
                    context,
                    details,
                    results,
                    errors,
                    nodesToProcess,
                    cache);

                return;
            }

            // handle update events request.
            if (detailsType == typeof(UpdateEventDetails))
            {
                var details = new UpdateEventDetails[nodesToUpdate.Count];

                for (int ii = 0; ii < details.Length; ii++)
                {
                    details[ii] = nodesToUpdate[ii] as UpdateEventDetails ??
                        new UpdateEventDetails();
                }

                HistoryUpdateEvents(context, details, results, errors, nodesToProcess, cache);

                return;
            }

            // handle delete raw data request.
            if (detailsType == typeof(DeleteRawModifiedDetails))
            {
                var details = new DeleteRawModifiedDetails[nodesToUpdate.Count];

                for (int ii = 0; ii < details.Length; ii++)
                {
                    details[ii] = nodesToUpdate[ii] as
                        DeleteRawModifiedDetails ??
                        new DeleteRawModifiedDetails();
                }

                HistoryDeleteRawModified(context, details, results, errors, nodesToProcess, cache);

                return;
            }

            // handle delete at time request.
            if (detailsType == typeof(DeleteAtTimeDetails))
            {
                var details = new DeleteAtTimeDetails[nodesToUpdate.Count];

                for (int ii = 0; ii < details.Length; ii++)
                {
                    details[ii] = nodesToUpdate[ii] as DeleteAtTimeDetails ??
                        new DeleteAtTimeDetails();
                }

                HistoryDeleteAtTime(context, details, results, errors, nodesToProcess, cache);

                return;
            }

            // handle delete at time request.
            if (detailsType == typeof(DeleteEventDetails))
            {
                var details = new DeleteEventDetails[nodesToUpdate.Count];

                for (int ii = 0; ii < details.Length; ii++)
                {
                    details[ii] = nodesToUpdate[ii] as DeleteEventDetails ??
                        new DeleteEventDetails();
                }

                HistoryDeleteEvents(context, details, results, errors, nodesToProcess, cache);
            }
        }

        /// <summary>
        /// Updates the data history for one or more nodes.
        /// </summary>
        protected virtual void HistoryUpdateData(
            ServerSystemContext context,
            ArrayOf<UpdateDataDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                    continue;
                }

                errors[handle.Index] = HistorianDispatcher.DispatchUpdateDataAsync(
                    context, provider, source, nodesToUpdate[handle.Index],
                    results[handle.Index], CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Updates StructuredHistoryData or Annotations for one or more
        /// historical nodes.
        /// </summary>
        protected virtual void HistoryUpdateStructureData(
            ServerSystemContext context,
            ArrayOf<UpdateStructureDataDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                ValueTask<ServiceResult> dispatch;
                if (HistorianDispatcher.IsAnnotationsProperty(source))
                {
                    BaseVariableState? parent =
                        HistorianDispatcher.GetAnnotationsParent(source);
                    if (parent == null)
                    {
                        errors[handle.Index] =
                            StatusCodes.BadHistoryOperationUnsupported;
                        continue;
                    }
                    IHistorianProvider? annotationProvider =
                        ResolveHistorianProvider(parent);
                    if (annotationProvider == null)
                    {
                        errors[handle.Index] =
                            StatusCodes.BadHistoryOperationUnsupported;
                        continue;
                    }
                    dispatch =
                        HistorianDispatcher.DispatchAnnotationUpdateAsync(
                            context,
                            annotationProvider,
                            parent,
                            nodesToUpdate[handle.Index],
                            results[handle.Index],
                            CancellationToken.None);
                }
                else
                {
                    if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                    {
                        errors[handle.Index] =
                            StatusCodes.BadHistoryOperationUnsupported;
                        continue;
                    }
                    dispatch =
                        HistorianDispatcher.DispatchStructuredDataUpdateAsync(
                            context,
                            provider,
                            source,
                            nodesToUpdate[handle.Index],
                            results[handle.Index],
                            CancellationToken.None);
                }

                errors[handle.Index] = dispatch
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Updates the event history for one or more nodes.
        /// </summary>
        protected virtual void HistoryUpdateEvents(
            ServerSystemContext context,
            ArrayOf<UpdateEventDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                IHistorianProvider? provider = ResolveHistorianProvider(source);
                if (provider == null)
                {
                    errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                    continue;
                }

                errors[handle.Index] = HistorianDispatcher.DispatchUpdateEventAsync(
                    context, provider, source, nodesToUpdate[handle.Index],
                    results[handle.Index], CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Deletes the data history for one or more nodes.
        /// </summary>
        protected virtual void HistoryDeleteRawModified(
            ServerSystemContext context,
            ArrayOf<DeleteRawModifiedDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                    continue;
                }

                errors[handle.Index] = HistorianDispatcher.DispatchDeleteRawAsync(
                    context, provider, source, nodesToUpdate[handle.Index],
                    results[handle.Index], CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Deletes the data history at specified timestamps for one or more nodes.
        /// </summary>
        protected virtual void HistoryDeleteAtTime(
            ServerSystemContext context,
            ArrayOf<DeleteAtTimeDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                if (!TryResolveDataHistorianProvider(source, out IHistorianProvider? provider))
                {
                    errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                    continue;
                }

                errors[handle.Index] = HistorianDispatcher.DispatchDeleteAtTimeAsync(
                    context, provider, source, nodesToUpdate[handle.Index],
                    results[handle.Index], CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Deletes the event history for one or more nodes.
        /// </summary>
        protected virtual void HistoryDeleteEvents(
            ServerSystemContext context,
            ArrayOf<DeleteEventDetails> nodesToUpdate,
            IList<HistoryUpdateResult> results,
            IList<ServiceResult> errors,
            List<NodeHandle> nodesToProcess,
            IDictionary<NodeId, NodeState> cache)
        {
            for (int ii = 0; ii < nodesToProcess.Count; ii++)
            {
                NodeHandle handle = nodesToProcess[ii];

                NodeState? source = ValidateNode(context, handle, cache);
                if (source == null)
                {
                    continue;
                }

                IHistorianProvider? provider = ResolveHistorianProvider(source);
                if (provider == null)
                {
                    errors[handle.Index] = StatusCodes.BadHistoryOperationUnsupported;
                    continue;
                }

                errors[handle.Index] = HistorianDispatcher.DispatchDeleteEventsAsync(
                    context, provider, source, nodesToUpdate[handle.Index],
                    results[handle.Index], CancellationToken.None)
                    .AsTask().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Calls a method on the specified nodes.
        /// </summary>
        public virtual void Call(
            OperationContext context,
            ArrayOf<CallMethodRequest> methodsToCall,
            IList<CallMethodResult> results,
            IList<ServiceResult> errors)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            CallSynchronousBatch(context, methodsToCall, results, errors);
        }

        /// <summary>
        /// Resolves the effective method for a call request.
        /// </summary>
        public virtual MethodState FindMethodState(
            OperationContext context,
            CallMethodRequest methodToCall)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            if (methodToCall == null || methodToCall.ObjectId.IsNull || methodToCall.MethodId.IsNull)
            {
                return null!;
            }

            ServerSystemContext systemContext = SystemContext.Copy(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();

            NodeHandle? handle = GetManagerHandle(
                systemContext,
                methodToCall.ObjectId,
                operationCache);

            if (handle == null)
            {
                return null!;
            }

            lock (Lock)
            {
                NodeState? source = ValidateNode(systemContext, handle, operationCache);

                if (source == null)
                {
                    return null!;
                }

                MethodState? method = source.FindMethod(systemContext, methodToCall.MethodId);

                if (method != null)
                {
                    return method;
                }

                if (source.ReferenceExists(
                    ReferenceTypeIds.HasComponent,
                    false,
                    methodToCall.MethodId))
                {
                    method = FindPredefinedNode<MethodState>(methodToCall.MethodId);
                }

                if (method == null && source is BaseInstanceState instanceState)
                {
                    method = FindMethodInTypeHierarchy(systemContext, instanceState.TypeDefinitionId, methodToCall.MethodId);
                    if (method != null)
                    {
                        method = FindObjectMethodForDeclaration(systemContext, source, method);
                    }
                }

                return method!;
            }
        }

        /// <summary>
        /// Calls a method on the specified nodes.
        /// </summary>
        protected virtual async ValueTask CallInternalAsync(
            OperationContext context,
            ArrayOf<CallMethodRequest> methodsToCall,
            IList<CallMethodResult> results,
            IList<ServiceResult> errors,
            bool sync,
            CancellationToken cancellationToken = default)
        {
            if (sync)
            {
                CallSynchronousBatch(context, methodsToCall, results, errors);
                return;
            }
            ServerSystemContext systemContext = SystemContext.Copy(context);
            foreach ((int index, CallMethodRequest request, MethodState method) in
                GetMethodCalls(context, systemContext, methodsToCall, errors))
            {
                CallMethodResult result = results[index] = new CallMethodResult();
                errors[index] = await CallAsync(
                    systemContext, request, method, result, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Calls a method on an object.
        /// </summary>
        protected virtual async ValueTask<ServiceResult> CallInternalAsync(
            ISystemContext context,
            CallMethodRequest methodToCall,
            MethodState method,
            CallMethodResult result,
            bool sync,
            CancellationToken cancellationToken = default)
        {
            if (sync)
            {
                return CallSynchronousMethod(context, methodToCall, method, result);
            }
            var argumentErrors = new List<ServiceResult>();
            var outputArguments = new List<Variant>();
            ServiceResult callResult = await method.CallAsync(
                context,
                methodToCall.ObjectId,
                methodToCall.InputArguments,
                argumentErrors,
                outputArguments,
                cancellationToken).ConfigureAwait(false);
            return CompleteMethodCall(context, result, callResult, argumentErrors, outputArguments);
        }

        /// <summary>
        /// Asynchronously calls a method on an object.
        /// </summary>
        protected virtual ValueTask<ServiceResult> CallAsync(
            ISystemContext context,
            CallMethodRequest methodToCall,
            MethodState method,
            CallMethodResult result,
            CancellationToken cancellationToken = default)
        {
            return CallInternalAsync(
                context,
                methodToCall,
                method,
                result,
                sync: false,
                cancellationToken);
        }

        /// <summary>
        /// Calls a method on an object.
        /// </summary>
        protected virtual ServiceResult Call(
            ISystemContext context,
            CallMethodRequest methodToCall,
            MethodState method,
            CallMethodResult result)
        {
            return CallSynchronousMethod(context, methodToCall, method, result);
        }

        /// <summary>
        /// Subscribes or unsubscribes to events produced by the specified source.
        /// </summary>
        /// <remarks>
        /// This method is called when a event subscription is created or deletes. The node manager
        /// must  start/stop reporting events for the specified object and all objects below it in
        /// the notifier hierarchy.
        /// </remarks>
        public virtual ServiceResult SubscribeToEvents(
            OperationContext context,
            object sourceId,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);

            // check for valid handle.
            NodeHandle? handle = IsHandleInNamespace(sourceId);

            if (handle == null)
            {
                return StatusCodes.BadNodeIdInvalid;
            }

            lock (Lock)
            {
                // check for valid node.
                NodeState? source = ValidateNode(systemContext, handle, null!);

                if (source == null)
                {
                    return StatusCodes.BadNodeIdUnknown;
                }

                // subscribe to events.
                return SubscribeToEvents(systemContext, source, monitoredItem, unsubscribe);
            }
        }

        /// <summary>
        /// Subscribes or unsubscribes to events produced by all event sources.
        /// </summary>
        /// <remarks>
        /// This method is called when a event subscription is created or deleted. The node
        /// manager must start/stop reporting events for all objects that it manages.
        /// </remarks>
        public virtual ServiceResult SubscribeToAllEvents(
            OperationContext context,
            uint subscriptionId,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);

            lock (Lock)
            {
                // A client has subscribed to the Server object which means all events produced
                // by this manager must be reported. This is done by incrementing the monitoring
                // reference count for all root notifiers.
                if (RootNotifiers != null)
                {
                    for (int ii = 0; ii < RootNotifiers.Count; ii++)
                    {
                        SubscribeToEvents(
                            systemContext,
                            RootNotifiers[ii],
                            monitoredItem,
                            unsubscribe);
                    }
                }

                return ServiceResult.Good;
            }
        }

        /// <summary>
        /// Adds a root notifier.
        /// </summary>
        /// <param name="notifier">The notifier.</param>
        /// <remarks>
        /// A root notifier is a notifier owned by the NodeManager that is not the target of a
        /// HasNotifier reference. These nodes need to be linked directly to the Server object.
        /// </remarks>
        protected virtual void AddRootNotifier(NodeState notifier)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            lock (Lock)
            {
                RootNotifiers ??= [];

                bool mustAdd = true;

                for (int ii = 0; ii < RootNotifiers.Count; ii++)
                {
                    if (ReferenceEquals(notifier, RootNotifiers[ii]))
                    {
                        return;
                    }

                    if (RootNotifiers[ii].NodeId == notifier.NodeId)
                    {
                        RootNotifiers[ii] = notifier;
                        mustAdd = false;
                        break;
                    }
                }

                if (mustAdd)
                {
                    RootNotifiers.Add(notifier);
                }

                // need to prevent recursion with the server object.
                if (notifier.NodeId != ObjectIds.Server)
                {
                    notifier.OnReportEvent = OnReportEvent;

                    if (!notifier.ReferenceExists(
                        ReferenceTypeIds.HasNotifier,
                        true,
                        ObjectIds.Server))
                    {
                        notifier.AddReference(ReferenceTypeIds.HasNotifier, true, ObjectIds.Server);
                    }
                }

                // subscribe to existing events.
                if (!SuppressExistingEventSubscriptions &&
                    Server.TryGetEventManager() is { } eventManager)
                {
                    IList<IEventMonitoredItem> monitoredItems = eventManager
                        .GetMonitoredItems();

                    for (int ii = 0; ii < monitoredItems.Count; ii++)
                    {
                        if (monitoredItems[ii].MonitoringAllEvents)
                        {
                            SubscribeToEvents(
                                SystemContext,
                                notifier,
                                monitoredItems[ii],
                                false);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Removes a root notifier previously added with AddRootNotifier.
        /// </summary>
        /// <param name="notifier">The notifier.</param>
        protected virtual void RemoveRootNotifier(NodeState notifier)
        {
            lock (Lock)
            {
                if (RootNotifiers != null)
                {
                    for (int ii = 0; ii < RootNotifiers.Count; ii++)
                    {
                        if (ReferenceEquals(notifier, RootNotifiers[ii]))
                        {
                            // detach the Server object (all events) subscriptions which were
                            // linked to this root notifier, otherwise they are stranded in the
                            // monitored nodes once the notifier is no longer a root notifier.
                            if (m_monitoredItemManager.MonitoredNodes.TryGetValue(
                                notifier.NodeId, out MonitoredNode2? monitored))
                            {
                                foreach (IEventMonitoredItem item in monitored.GetEventItems())
                                {
                                    if (!item.MonitoringAllEvents)
                                    {
                                        continue;
                                    }
                                    (MonitoredNode2? removed, ServiceResult result) = m_monitoredItemManager
                                        .SubscribeToEvents(SystemContext, notifier, item, unsubscribe: true);
                                    if (ServiceResult.IsBad(result))
                                    {
                                        throw new ServiceResultException(result);
                                    }
                                    notifier.SetAreEventsMonitored(SystemContext, false, true);
                                    if (removed != null)
                                    {
                                        OnSubscribeToEvents(SystemContext, removed, true);
                                    }
                                }
                            }

                            notifier.OnReportEvent = null;
                            notifier.RemoveReference(
                                ReferenceTypeIds.HasNotifier,
                                true,
                                ObjectIds.Server);

                            ServerObjectState? serverObject = Server.TryGetServerObject();
                            if (serverObject != null &&
                                serverObject.ReferenceExists(
                                    ReferenceTypeIds.HasNotifier,
                                    false,
                                    notifier.NodeId))
                            {
                                serverObject.RemoveReference(
                                    ReferenceTypeIds.HasNotifier,
                                    false,
                                    notifier.NodeId);
                            }
                            RootNotifiers.RemoveAt(ii);
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Reports an event for a root notifier.
        /// </summary>
        protected virtual void OnReportEvent(
            ISystemContext context,
            NodeState node,
            IFilterTarget e)
        {
            Server.ReportEvent(context, e);
        }

        /// <summary>
        /// Subscribes to events.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="source">The source.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="unsubscribe">if set to <c>true</c> [unsubscribe].</param>
        /// <returns>Any error code.</returns>
        protected virtual ServiceResult SubscribeToEvents(
            ServerSystemContext context,
            NodeState source,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            bool wasSubscribed = m_monitoredItemManager.MonitoredNodes.TryGetValue(
                source.NodeId,
                out MonitoredNode2? existingMonitoredNode) &&
                existingMonitoredNode.ContainsEventItem(
                    monitoredItem.Id);
            (MonitoredNode2? monitoredNode, ServiceResult serviceResult) = m_monitoredItemManager!
                .SubscribeToEvents(
                    context,
                    source,
                    monitoredItem,
                    unsubscribe);

            // This call recursively updates a reference count all nodes in the notifier
            // hierarchy below the area. Sources with a reference count of 0 do not have
            // any active subscriptions so they do not need to report events.
            if (ServiceResult.IsGood(serviceResult) &&
                wasSubscribed == unsubscribe)
            {
                source.SetAreEventsMonitored(context, !unsubscribe, true);
            }

            // signal update.
            OnSubscribeToEvents(context, monitoredNode!, unsubscribe);

            // all done.
            return serviceResult;
        }

        /// <summary>
        /// Called after subscribing/unsubscribing to events.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="monitoredNode">The monitored node.</param>
        /// <param name="unsubscribe">if set to <c>true</c> unsubscribing.</param>
        /// <remarks>
        /// Reconcile provider state with the monitored node's current membership and make unsubscribe idempotent.
        /// A release can race a pending subscribe callback; cleanup can unsubscribe again after
        /// that callback completes.
        /// </remarks>
        protected virtual void OnSubscribeToEvents(
            ServerSystemContext context,
            MonitoredNode2 monitoredNode,
            bool unsubscribe)
        {
            // defined by the sub-class
        }

        /// <summary>
        /// Tells the node manager to refresh any conditions associated with the specified monitored items.
        /// </summary>
        /// <remarks>
        /// This method is called when the condition refresh method is called for a subscription.
        /// The node manager must create a refresh event for each condition monitored by the subscription.
        /// </remarks>
        public virtual ServiceResult ConditionRefresh(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);

            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                // the IEventMonitoredItem should always be MonitoredItems since they are created by the MasterNodeManager.
                IEventMonitoredItem monitoredItem = monitoredItems[ii];

                if (monitoredItem == null)
                {
                    continue;
                }

                var events = new List<IFilterTarget>();
                var nodesToRefresh = new List<NodeState>();

                lock (Lock)
                {
                    // check for server subscription.
                    if (monitoredItem.NodeId == ObjectIds.Server)
                    {
                        if (RootNotifiers != null)
                        {
                            nodesToRefresh.AddRange(RootNotifiers);
                        }
                    }
                    else
                    {
                        // check if monitored Item is managed by this node manager
                        if (!MonitoredItems.ContainsKey(monitoredItem.Id))
                        {
                            continue;
                        }

                        // get the refresh events.
                        if (monitoredItem.ManagerHandle is NodeHandle handle)
                        {
                            nodesToRefresh.Add(handle.Node);
                        }
                    }
                }

                // block and wait for the refresh.
                for (int jj = 0; jj < nodesToRefresh.Count; jj++)
                {
                    nodesToRefresh[jj].ConditionRefresh(systemContext, events, true);
                }

                // queue the events.
                for (int jj = 0; jj < events.Count; jj++)
                {
                    // verify if the event can be received by the current monitored item
                    ServiceResult result = ValidateEventRolePermissions(monitoredItem, events[jj]);
                    if (ServiceResult.IsBad(result))
                    {
                        continue;
                    }
                    if (monitoredItem is MonitoredItem concreteItem)
                    {
                        concreteItem.QueueEventIfCurrent(
                            context.Session, context.NotificationAuthorization, events[jj], null, null);
                    }
                    else
                    {
                        monitoredItem.QueueEvent(events[jj]);
                    }
                }
            }

            // all done.
            return ServiceResult.Good;
        }

        /// <summary>
        /// Restore a set of monitored items after a restart.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="itemsToRestore"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException"></exception>
        public virtual void RestoreMonitoredItems(
            IList<IStoredMonitoredItem> itemsToRestore,
            IList<IMonitoredItem> monitoredItems,
            IUserIdentity savedOwnerIdentity)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            if (itemsToRestore == null)
            {
                throw new ArgumentNullException(nameof(itemsToRestore));
            }

            if (monitoredItems == null)
            {
                throw new ArgumentNullException(nameof(monitoredItems));
            }

            if (Server.IsRunning)
            {
                throw new InvalidOperationException(
                    "Subscription restore can only occur on startup");
            }

            ServerSystemContext systemContext = SystemContext.Copy();
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var nodesToValidate = new List<NodeHandle>();

            for (int ii = 0; ii < itemsToRestore.Count; ii++)
            {
                IStoredMonitoredItem itemToCreate = itemsToRestore[ii];

                // skip items that have already been processed.
                if (itemToCreate.IsRestored)
                {
                    continue;
                }

                // check for valid handle.
                NodeHandle? handle = GetManagerHandle(
                    systemContext,
                    itemToCreate.NodeId,
                    operationCache);

                if (handle == null)
                {
                    continue;
                }

                // owned by this node manager.
                itemToCreate.IsRestored = true;

                handle.Index = ii;
                nodesToValidate.Add(handle);
            }

            // check for nothing to do.
            if (nodesToValidate.Count == 0)
            {
                return;
            }

            // validates the nodes (reads values from the underlying data source if required).
            for (int ii = 0; ii < nodesToValidate.Count; ii++)
            {
                NodeHandle handle = nodesToValidate[ii];

                bool success = false;
                IMonitoredItem? monitoredItem = null;

                try
                {
                    lock (Lock)
                    {
                        // validate node.
                        NodeState? source = ValidateNode(systemContext, handle, operationCache);

                        if (source == null)
                        {
                            continue;
                        }

                        IStoredMonitoredItem itemToCreate = itemsToRestore[handle.Index];

                        // create monitored item.
                        success = RestoreMonitoredItem(
                            systemContext,
                            handle,
                            itemToCreate,
                            savedOwnerIdentity,
                            out monitoredItem);
                    }

                    if (!success)
                    {
                        continue;
                    }

                    // save the monitored item.
                    monitoredItems[handle.Index] = monitoredItem!;
                    monitoredItem = null; // ownership transferred
                }
                finally
                {
                    (monitoredItem as IDisposable)?.Dispose();
                }
            }

            lock (Lock)
            {
                m_monitoredItemManager.ApplyChanges();
            }

            // do any post processing.
            OnCreateMonitoredItemsComplete(systemContext, monitoredItems);
        }

        /// <summary>
        /// Restore a single monitored Item after a restart
        /// </summary>
        /// <returns>true if sucesfully restored</returns>
        protected virtual bool RestoreMonitoredItem(
            ServerSystemContext context,
            NodeHandle handle,
            IStoredMonitoredItem storedMonitoredItem,
            IUserIdentity savedOwnerIdentity,
            out IMonitoredItem? monitoredItem)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            monitoredItem = null;

            // validate attribute.
            if (!Attributes.IsValid(handle.Node.NodeClass, storedMonitoredItem.AttributeId))
            {
                return false;
            }

            // put an upper limit on queue size.
            storedMonitoredItem.QueueSize = SubscriptionManager.CalculateRevisedQueueSize(
                storedMonitoredItem.IsDurable,
                storedMonitoredItem.QueueSize,
                MaxQueueSize,
                MaxDurableQueueSize);

            bool success = m_monitoredItemManager.RestoreMonitoredItem(
                Server,
                m_asyncNodeManager,
                context,
                handle,
                storedMonitoredItem,
                savedOwnerIdentity,
                AddNodeToComponentCache,
                out ISampledDataChangeMonitoredItem restoredItem);

            monitoredItem = restoredItem;

            if (success)
            {
                bool created = false;
                try
                {
                    OnMonitoredItemCreated(context, handle, restoredItem);
                    created = true;
                }
                finally
                {
                    if (!created)
                    {
                        // release the item so that a retry of the restore can recreate it.
                        StatusCode statusCode = m_monitoredItemManager.DeleteMonitoredItem(
                            context, restoredItem, handle);
                        if (StatusCode.IsGood(statusCode) &&
                            m_monitoredItemManager is MonitoredNodeMonitoredItemManager)
                        {
                            RemoveNodeFromComponentCache(context, handle);
                        }
                        restoredItem.Dispose();
                        monitoredItem = null;
                    }
                }
            }

            return success;
        }

        /// <summary>
        /// Creates a new set of monitored items for a set of variables.
        /// </summary>
        /// <remarks>
        /// This method only handles data change subscriptions. Event subscriptions are created by the SDK.
        /// </remarks>
        public virtual void CreateMonitoredItems(
            OperationContext context,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterErrors,
            IList<IMonitoredItem> monitoredItems,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            IDictionary<NodeId, NodeState> operationCache = new Dictionary<NodeId, NodeState>();
            var nodesToValidate = new List<NodeHandle>();
            var createdItems = new List<IMonitoredItem>();

            for (int ii = 0; ii < itemsToCreate.Count; ii++)
            {
                MonitoredItemCreateRequest itemToCreate = itemsToCreate[ii];

                // skip items that have already been processed.
                if (itemToCreate.Processed)
                {
                    continue;
                }

                ReadValueId itemToMonitor = itemToCreate.ItemToMonitor;

                // check for valid handle.
                NodeHandle? handle = GetManagerHandle(
                    systemContext,
                    itemToMonitor.NodeId,
                    operationCache);

                if (handle == null)
                {
                    continue;
                }

                // owned by this node manager.
                itemToCreate.Processed = true;

                // must validate node in a separate operation.
                errors[ii] = StatusCodes.BadNodeIdUnknown;

                handle.Index = ii;
                nodesToValidate.Add(handle);
            }

            // check for nothing to do.
            if (nodesToValidate.Count == 0)
            {
                return;
            }

            // validates the nodes (reads values from the underlying data source if required).
            for (int ii = 0; ii < nodesToValidate.Count; ii++)
            {
                NodeHandle handle = nodesToValidate[ii];

                MonitoringFilterResult? filterResult = null;
                IMonitoredItem? monitoredItem = null;

                try
                {
                    lock (Lock)
                    {
                        // validate node.
                        NodeState? source = ValidateNode(systemContext, handle, operationCache);

                        if (source == null)
                        {
                            continue;
                        }

                        MonitoredItemCreateRequest itemToCreate = itemsToCreate[handle.Index];

                        // create monitored item.
                        errors[handle.Index] = CreateMonitoredItem(
                            systemContext,
                            handle,
                            subscriptionId,
                            publishingInterval,
                            context.DiagnosticsMask,
                            timestampsToReturn,
                            itemToCreate,
                            createDurable,
                            monitoredItemIdFactory,
                            out filterResult,
                            out monitoredItem);
                    }

                    // save any filter error details.
                    filterErrors[handle.Index] = filterResult;

                    if (ServiceResult.IsBad(errors[handle.Index]))
                    {
                        continue;
                    }

                    // save the monitored item.
                    monitoredItems[handle.Index] = monitoredItem!;
                    createdItems.Add(monitoredItem!);
                    monitoredItem = null; // ownership transferred
                }
                finally
                {
                    (monitoredItem as IDisposable)?.Dispose();
                }
            }

            lock (Lock)
            {
                m_monitoredItemManager.ApplyChanges();
            }

            // do any post processing.
            OnCreateMonitoredItemsComplete(systemContext, createdItems);
        }

        /// <summary>
        /// Called when a batch of monitored items has been created.
        /// </summary>
        protected virtual void OnCreateMonitoredItemsComplete(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            // defined by the sub-class
        }

        /// <summary>
        /// Creates a new set of monitored items for a set of variables.
        /// </summary>
        /// <remarks>
        /// This method only handles data change subscriptions. Event subscriptions are created by the SDK.
        /// </remarks>
        protected virtual ServiceResult CreateMonitoredItem(
            ServerSystemContext context,
            NodeHandle handle,
            uint subscriptionId,
            double publishingInterval,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemCreateRequest itemToCreate,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemId,
            out MonitoringFilterResult filterResult,
            out IMonitoredItem? monitoredItem)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            filterResult = null!;
            monitoredItem = null;

            // validate parameters.
            MonitoringParameters parameters = itemToCreate.RequestedParameters;

            // validate attribute.
            if (!Attributes.IsValid(handle.Node.NodeClass, itemToCreate.ItemToMonitor.AttributeId))
            {
                return StatusCodes.BadAttributeIdInvalid;
            }

            // determine the sampling interval.
            double samplingInterval = SubscriptionManager.CalculateRevisedSamplingInterval(
                itemToCreate.RequestedParameters.SamplingInterval,
                publishingInterval,
                handle.Node,
                itemToCreate.ItemToMonitor.AttributeId,
                MinSupportedSamplingInterval);

            // put an upper limit on queue size.
            uint revisedQueueSize = SubscriptionManager.CalculateRevisedQueueSize(
                createDurable,
                itemToCreate.RequestedParameters.QueueSize,
                MaxQueueSize,
                MaxDurableQueueSize);

            // validate the monitoring filter against the sampling interval the item gets,
            // so the revised processing interval is at least twice it (Part 4 7.22.4).
            ServiceResult error = ValidateMonitoringFilter(
                context,
                handle,
                itemToCreate.ItemToMonitor.AttributeId,
                GetGroupSamplingInterval(samplingInterval),
                revisedQueueSize,
                parameters.Filter,
                out MonitoringFilter filterToUse,
                out Range euRange,
                out filterResult);

            if (ServiceResult.IsBad(error))
            {
                return error;
            }

            bool componentCacheReferenceAdded =
                m_monitoredItemManager is MonitoredNodeMonitoredItemManager;
            ISampledDataChangeMonitoredItem dataChangeMonitoredItem =
                m_monitoredItemManager.CreateMonitoredItem(
                    Server,
                    m_asyncNodeManager,
                    context,
                    handle,
                    subscriptionId,
                    publishingInterval,
                    diagnosticsMasks,
                    timestampsToReturn,
                    itemToCreate,
                    euRange,
                    filterToUse,
                    samplingInterval,
                    revisedQueueSize,
                    createDurable,
                    monitoredItemId,
                    AddNodeToComponentCache);

            monitoredItem = dataChangeMonitoredItem;
            bool created = false;
            try
            {
                error = ReadInitialValue(context, handle, dataChangeMonitoredItem);
                if (ServiceResult.IsBad(error))
                {
                    if (error.StatusCode == StatusCodes.BadAttributeIdInvalid ||
                        error.StatusCode == StatusCodes.BadDataEncodingInvalid ||
                        error.StatusCode == StatusCodes.BadDataEncodingUnsupported)
                    {
                        return error;
                    }
                    error = StatusCodes.Good;
                }

                OnMonitoredItemCreated(context, handle, dataChangeMonitoredItem);
                created = true;

                return error;
            }
            finally
            {
                if (!created)
                {
                    StatusCode statusCode = m_monitoredItemManager.DeleteMonitoredItem(
                        context, dataChangeMonitoredItem, handle);
                    if (StatusCode.IsGood(statusCode) && componentCacheReferenceAdded)
                    {
                        RemoveNodeFromComponentCache(context, handle);
                    }
                    dataChangeMonitoredItem.Dispose();
                    monitoredItem = null;
                }
            }
        }

        /// <summary>
        /// Reads the initial value for a monitored item.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The item handle.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        protected virtual ServiceResult ReadInitialValue(
            ISystemContext context,
            NodeHandle handle,
            IDataChangeMonitoredItem2 monitoredItem)
        {
            var initialValue = new DataValue(
                Variant.Null,
                StatusCodes.BadWaitingForInitialData,
                DateTime.MinValue,
                DateTime.UtcNow);

            ServiceResult error = handle.Node.ReadAttribute(
                context,
                monitoredItem.AttributeId,
                monitoredItem.IndexRange,
                monitoredItem.DataEncoding,
                ref initialValue);

            if (monitoredItem is MonitoredItem concreteItem &&
                context is ServerSystemContext { OperationContext: OperationContext operationContext })
            {
                concreteItem.QueueValueIfCurrent(operationContext, initialValue, error, ignoreFilters: true);
            }
            else
            {
                monitoredItem.QueueValue(initialValue, error, true);
            }

            return error;
        }

        /// <summary>
        /// Called after creating a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        protected virtual void OnMonitoredItemCreated(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            // overridden by the sub-class.
        }

        /// <summary>
        /// Validates Role permissions for the specified NodeId
        /// </summary>
        public virtual ServiceResult ValidateRolePermissions(
            OperationContext operationContext,
            NodeId nodeId,
            PermissionType requestedPermission)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            if (requestedPermission == PermissionType.None)
            {
                // no permission is required hence the validation passes.
                return StatusCodes.Good;
            }

            object? nodeHandle = Server.NodeManager
                .GetManagerHandle(nodeId, out INodeManager? nodeManager);

            if (nodeHandle == null || nodeManager == null)
            {
                // ignore unknown nodes.
                return StatusCodes.Good;
            }

            NodeMetadata? nodeMetadata = nodeManager.GetNodeMetadata(
                operationContext,
                nodeHandle,
                BrowseResultMask.All);

            return MasterNodeManager.ValidateRolePermissions(
                Server,
                operationContext,
                nodeMetadata!,
                requestedPermission);
        }

        /// <summary>
        /// Validates the retained monitored source without consulting replacement-generation routing.
        /// </summary>
        internal ServiceResult ValidateMonitoredRead(
            ServerSystemContext context,
            NodeState source,
            uint attributeId)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            var metadata = new NodeMetadata(source, source.NodeId)
            {
                IsPartOfTypeHierarchy = source.IsPartOfTypeHierarchy
            };
            try
            {
                NamespaceDefaultPermissions? defaults = AsyncCustomNodeManager.RequiresDynamicPermissionReads(source)
                    ? NamespaceDefaultPermissionReader.Read(Server, context, source.NodeId.NamespaceIndex)
                    : null;
                SetAccessAndRolePermissions(ReadValidationAttributes(context, source, defaults), metadata);
                SetDefaultPermissions(context, source, metadata, defaults);
            }
            catch (ServiceResultException error)
            {
                return error.Result;
            }
            PermissionType permission = MonitoredReadAuthorization.PermissionFor(attributeId);
            ServiceResult result = MasterNodeManager.ValidateRolePermissions(
                Server, context.OperationContext!, metadata, permission);
            return ServiceResult.IsBad(result)
                ? result
                : MasterNodeManager.ValidateAccessRestrictions(context.OperationContext!, metadata, permission);
        }

        /// <summary>
        /// Validates if the specified event monitored item has enough permissions to receive the specified event
        /// </summary>
        public ServiceResult ValidateEventRolePermissions(
            IEventMonitoredItem monitoredItem,
            IFilterTarget filterTarget)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            NodeId eventTypeId = default;
            NodeId sourceNodeId = default;
            var baseEventState = filterTarget as BaseEventState;

            if (baseEventState == null && filterTarget is InstanceStateSnapshot snapshot)
            {
                // try to get the event instance from snapshot object
                baseEventState = snapshot.Handle as BaseEventState;
            }

            if (baseEventState != null)
            {
                eventTypeId = baseEventState.EventType?.Value ?? default;
                sourceNodeId = baseEventState.SourceNode?.Value ?? default;
            }

            using var operationContext = new OperationContext(monitoredItem);

            return ValidateEventReceivePermissions(operationContext, eventTypeId, sourceNodeId);
        }

        /// <summary>
        /// Validates <see cref="PermissionType.ReceiveEvents"/> on both the
        /// event type node and the source node of an event. Spec reference
        /// Part 3 §8.55 (PermissionType bit 11). Exposed so callers that
        /// have already extracted the two NodeIds (for example a
        /// per-monitored-item cache) can avoid the extra event-state
        /// inspection that
        /// <see cref="ValidateEventRolePermissions(IEventMonitoredItem, IFilterTarget)"/>
        /// performs.
        /// </summary>
        public ServiceResult ValidateEventReceivePermissions(
            OperationContext operationContext,
            NodeId eventTypeId,
            NodeId sourceNodeId)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            // validate the event type id permissions as specified
            ServiceResult result = ValidateRolePermissions(
                operationContext,
                eventTypeId,
                PermissionType.ReceiveEvents);

            if (ServiceResult.IsBad(result))
            {
                return result;
            }

            // validate the source node id permissions as specified
            return ValidateRolePermissions(
                operationContext,
                sourceNodeId,
                PermissionType.ReceiveEvents);
        }

        /// <summary>
        /// Returns the sampling interval a data item with the revised sampling interval gets
        /// once a sampling group rounds it to a supported rate.
        /// </summary>
        private double GetGroupSamplingInterval(double samplingInterval)
        {
            return m_monitoredItemManager is SamplingGroupMonitoredItemManager samplingGroups
                ? samplingGroups.GetGroupSamplingInterval(samplingInterval)
                : samplingInterval;
        }

        /// <summary>
        /// Validates the monitoring filter specified by the client.
        /// </summary>
        protected virtual StatusCode ValidateMonitoringFilter(
            ServerSystemContext context,
            NodeHandle handle,
            uint attributeId,
            double samplingInterval,
            uint queueSize,
            ExtensionObject filter,
            out MonitoringFilter filterToUse,
            out Range range,
            out MonitoringFilterResult result)
        {
            range = null!;
            filterToUse = null!;
            result = null!;

            // nothing to do if the filter is not specified.
            if (filter.IsNull)
            {
                return StatusCodes.Good;
            }

            // extension objects wrap any data structure. must check that the client provided the correct structure.

            if (ExtensionObject.ToEncodeable(filter) is not DataChangeFilter deadbandFilter)
            {
                if (ExtensionObject.ToEncodeable(filter) is not AggregateFilter aggregateFilter ||
                    attributeId != Attributes.Value)
                {
                    return StatusCodes.BadFilterNotAllowed;
                }

                if (!Server.AggregateManager.IsSupported(aggregateFilter.AggregateType))
                {
                    return StatusCodes.BadAggregateNotSupported;
                }

                var revisedFilter = new ServerAggregateFilter
                {
                    AggregateType = aggregateFilter.AggregateType,
                    StartTime = aggregateFilter.StartTime,
                    ProcessingInterval = aggregateFilter.ProcessingInterval,
                    AggregateConfiguration = aggregateFilter.AggregateConfiguration,
                    Stepped = false
                };

                StatusCode error = ReviseAggregateFilter(
                    context,
                    handle,
                    samplingInterval,
                    queueSize,
                    revisedFilter);

                if (StatusCode.IsBad(error))
                {
                    return error;
                }

                var aggregateFilterResult = new AggregateFilterResult
                {
                    RevisedProcessingInterval = revisedFilter.ProcessingInterval,
                    RevisedStartTime = revisedFilter.StartTime,
                    RevisedAggregateConfiguration = revisedFilter.AggregateConfiguration
                };

                filterToUse = revisedFilter;
                result = aggregateFilterResult;
                return StatusCodes.Good;
            }

            // deadband filters only allowed for variable values.
            if (attributeId != Attributes.Value)
            {
                return StatusCodes.BadFilterNotAllowed;
            }

            if (handle.Node is not BaseVariableState variable)
            {
                return StatusCodes.BadFilterNotAllowed;
            }

            // check for status filter.
            if (deadbandFilter.DeadbandType == (uint)DeadbandType.None)
            {
                filterToUse = deadbandFilter;
                return StatusCodes.Good;
            }

            // deadband filters can only be used for numeric values.
            if (!Server.TypeTree.IsTypeOf(variable.DataType, DataTypeIds.Number))
            {
                return StatusCodes.BadFilterNotAllowed;
            }

            // nothing more to do for absolute filters.
            if (deadbandFilter.DeadbandType == (uint)DeadbandType.Absolute)
            {
                filterToUse = deadbandFilter;
                return StatusCodes.Good;
            }

            // need to look up the EU range if a percent filter is requested.
            if (deadbandFilter.DeadbandType == (uint)DeadbandType.Percent)
            {
                if (handle.Node.FindChild(
                    context,
                    QualifiedName.From(BrowseNames.EURange)) is not PropertyState property)
                {
                    return StatusCodes.BadDeadbandFilterInvalid;
                }

                if (!property.Value.TryGetStructure(out range!))
                {
                    return StatusCodes.BadDeadbandFilterInvalid;
                }

                filterToUse = deadbandFilter;

                return StatusCodes.Good;
            }

            // no other type of filter supported.
            return StatusCodes.BadFilterNotAllowed;
        }

        /// <summary>
        /// Revises an aggregate filter (may require knowledge of the variable being used).
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle.</param>
        /// <param name="samplingInterval">The sampling interval for the monitored item.</param>
        /// <param name="queueSize">The queue size for the monitored item.</param>
        /// <param name="filterToUse">The filter to revise.</param>
        /// <returns>Good if the </returns>
        protected virtual StatusCode ReviseAggregateFilter(
            ServerSystemContext context,
            NodeHandle handle,
            double samplingInterval,
            uint queueSize,
            ServerAggregateFilter filterToUse)
        {
            filterToUse.ReviseProcessingInterval(
                samplingInterval,
                Server.AggregateManager.MinimumProcessingInterval);

            DateTimeUtc currentTime = ((Server as ITimeProviderProvider)?.TimeProvider ??
                TimeProvider.System).GetUtcNow().UtcDateTime;
            filterToUse.ReviseStartTime(currentTime, queueSize);

            if (filterToUse.AggregateConfiguration.UseServerCapabilitiesDefaults)
            {
                filterToUse.AggregateConfiguration = Server.AggregateManager
                    .GetDefaultConfiguration(default);
            }

            return StatusCodes.Good;
        }

        /// <summary>
        /// Modifies the parameters for a set of monitored items.
        /// </summary>
        public virtual void ModifyMonitoredItems(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            IList<IMonitoredItem> monitoredItems,
            ArrayOf<MonitoredItemModifyRequest> itemsToModify,
            IList<ServiceResult> errors,
            IList<MonitoringFilterResult> filterErrors)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            var nodesInNamespace = new List<(int, NodeHandle)>(monitoredItems.Count);

            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                MonitoredItemModifyRequest itemToModify = itemsToModify[ii];

                // skip items that have already been processed.
                if (itemToModify.Processed || monitoredItems[ii] == null)
                {
                    continue;
                }

                // check handle.
                NodeHandle? handle = IsHandleInNamespace(monitoredItems[ii].ManagerHandle);

                if (handle == null)
                {
                    continue;
                }

                nodesInNamespace.Add((ii, handle));
            }

            if (nodesInNamespace.Count == 0)
            {
                return;
            }

            var modifiedItems = new List<IMonitoredItem>();

            lock (Lock)
            {
                foreach ((int, NodeHandle) nodeInNamespace in nodesInNamespace)
                {
                    int ii = nodeInNamespace.Item1;
                    NodeHandle handle = nodeInNamespace.Item2;
                    MonitoredItemModifyRequest itemToModify = itemsToModify[ii];

                    // owned by this node manager.
                    itemToModify.Processed = true;

                    // modify the monitored item.
                    errors[ii] = ModifyMonitoredItem(
                        systemContext,
                        context.DiagnosticsMask,
                        timestampsToReturn,
                        monitoredItems[ii],
                        itemToModify,
                        handle,
                        out MonitoringFilterResult? filterResult)!;

                    // save any filter error details.
                    filterErrors[ii] = filterResult!;

                    // save the modified item.
                    if (ServiceResult.IsGood(errors[ii]))
                    {
                        modifiedItems.Add(monitoredItems[ii]);
                    }
                }
            }

            lock (Lock)
            {
                m_monitoredItemManager.ApplyChanges();
            }

            // do any post processing.
            OnModifyMonitoredItemsComplete(systemContext, modifiedItems);
        }

        /// <summary>
        /// Called when a batch of monitored items has been modified.
        /// </summary>
        protected virtual void OnModifyMonitoredItemsComplete(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            // defined by the sub-class
        }

        /// <summary>
        /// Modifies the parameters for a monitored item.
        /// </summary>
        protected virtual ServiceResult? ModifyMonitoredItem(
            ServerSystemContext context,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            IMonitoredItem monitoredItem,
            MonitoredItemModifyRequest itemToModify,
            NodeHandle handle,
            out MonitoringFilterResult? filterResult)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            // check for valid monitored item.
            var datachangeItem = monitoredItem as ISampledDataChangeMonitoredItem;

            // validate parameters.
            MonitoringParameters parameters = itemToModify.RequestedParameters;

            // a negative sampling interval selects the publishing interval of the
            // subscription (Part 4 7.21), not the previous sampling interval.
            double defaultSamplingInterval = datachangeItem!.SamplingInterval;
            if (monitoredItem.SubscriptionCallback is ISubscription subscription)
            {
                defaultSamplingInterval = subscription.PublishingInterval;
            }

            // check if the variable needs to be sampled.
            double samplingInterval = SubscriptionManager.CalculateRevisedSamplingInterval(
                itemToModify.RequestedParameters.SamplingInterval,
                defaultSamplingInterval,
                handle.Node,
                datachangeItem.AttributeId,
                MinSupportedSamplingInterval);

            // put an upper limit on queue size.
            uint revisedQueueSize = SubscriptionManager.CalculateRevisedQueueSize(
                monitoredItem.IsDurable,
                itemToModify.RequestedParameters.QueueSize,
                MaxQueueSize,
                MaxDurableQueueSize);

            // validate the monitoring filter against the sampling interval the item gets,
            // so the revised processing interval is at least twice it (Part 4 7.22.4).
            ServiceResult? error = ValidateMonitoringFilter(
                context,
                handle,
                datachangeItem.AttributeId,
                GetGroupSamplingInterval(samplingInterval),
                revisedQueueSize,
                parameters.Filter,
                out MonitoringFilter filterToUse,
                out Range euRange,
                out filterResult);

            if (ServiceResult.IsBad(error))
            {
                return error;
            }

            // modify the monitored item parameters.
            error = m_monitoredItemManager!.ModifyMonitoredItem(
                context,
                diagnosticsMasks,
                timestampsToReturn,
                filterToUse,
                euRange,
                samplingInterval,
                revisedQueueSize,
                datachangeItem,
                itemToModify);

            // report change.
            if (ServiceResult.IsGood(error))
            {
                OnMonitoredItemModified(context, handle, datachangeItem);
            }

            return error;
        }

        /// <summary>
        /// Called after modifying a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        protected virtual void OnMonitoredItemModified(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            // overridden by the sub-class.
        }

        /// <summary>
        /// Deletes a set of monitored items.
        /// </summary>
        public virtual void DeleteMonitoredItems(
            OperationContext context,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            var nodesInNamespace = new List<(int, NodeHandle)>(monitoredItems.Count);

            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                // skip items that have already been processed.
                if (processedItems[ii] || monitoredItems[ii] == null)
                {
                    continue;
                }

                // check handle.
                NodeHandle? handle = IsHandleInNamespace(monitoredItems[ii].ManagerHandle);

                if (handle == null)
                {
                    continue;
                }

                nodesInNamespace.Add((ii, handle));
            }

            if (nodesInNamespace.Count == 0)
            {
                return;
            }

            var deletedItems = new List<IMonitoredItem>();

            lock (Lock)
            {
                foreach ((int, NodeHandle) nodeInNamespace in nodesInNamespace)
                {
                    int ii = nodeInNamespace.Item1;
                    NodeHandle handle = nodeInNamespace.Item2;

                    // owned by this node manager.
                    processedItems[ii] = true;

                    errors[ii] = DeleteMonitoredItem(systemContext, monitoredItems[ii], handle);

                    // save the modified item.
                    if (ServiceResult.IsGood(errors[ii]))
                    {
                        deletedItems.Add(monitoredItems[ii]);

                        // only MonitoredNode items hold a component-cache reference;
                        // sampling-group items never took one (see create).
                        if (m_monitoredItemManager is MonitoredNodeMonitoredItemManager)
                        {
                            RemoveNodeFromComponentCache(systemContext, handle);
                        }
                    }
                }
            }

            lock (Lock)
            {
                m_monitoredItemManager.ApplyChanges();
            }

            // do any post processing.
            OnDeleteMonitoredItemsComplete(systemContext, deletedItems);
        }

        /// <summary>
        /// Called when a batch of monitored items has been modified.
        /// </summary>
        protected virtual void OnDeleteMonitoredItemsComplete(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            // defined by the sub-class
        }

        /// <summary>
        /// Deletes a monitored item.
        /// </summary>
        protected virtual ServiceResult DeleteMonitoredItem(
            ServerSystemContext context,
            IMonitoredItem monitoredItem,
            NodeHandle handle)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            var sampledDataChangeMonitoredItem = monitoredItem as ISampledDataChangeMonitoredItem;

            StatusCode statusCode = m_monitoredItemManager.DeleteMonitoredItem(
                context,
                sampledDataChangeMonitoredItem!,
                handle);

            // report change.
            OnMonitoredItemDeleted(context, handle, sampledDataChangeMonitoredItem!);

            return statusCode;
        }

        /// <summary>
        /// Called after deleting a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        protected virtual void OnMonitoredItemDeleted(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            // overridden by the sub-class.
        }

        /// <summary>
        /// Transfers a set of monitored items.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="sendInitialValues">Whether the subscription should send initial values after transfer.</param>
        /// <param name="monitoredItems">The set of monitoring items to update.</param>
        /// <param name="processedItems">The list of bool with items that were already processed.</param>
        /// <param name="errors">Any errors.</param>
        [Obsolete("Use TransferMonitoredItems with MonitoredItemTransferOptions.")]
        public virtual void TransferMonitoredItems(
            OperationContext context,
            bool sendInitialValues,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors)
        {
            TransferMonitoredItems(
                context,
                sendInitialValues,
                monitoredItems,
                processedItems,
                errors,
                new MonitoredItemTransferOptions());
        }

        /// <summary>
        /// Transfers a set of monitored items.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="sendInitialValues">Whether the subscription should send initial values after transfer.</param>
        /// <param name="monitoredItems">The set of monitoring items to update.</param>
        /// <param name="processedItems">The list of bool with items that were already processed.</param>
        /// <param name="errors">Any errors.</param>
        /// <param name="transferOptions">Options that describe the transfer execution.</param>
        public virtual void TransferMonitoredItems(
            OperationContext context,
            bool sendInitialValues,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors,
            MonitoredItemTransferOptions transferOptions)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            var transferredItems = new List<IMonitoredItem>();
            bool deferInitialValues = transferOptions.DeferInitialValues;
            lock (Lock)
            {
                for (int ii = 0; ii < monitoredItems.Count; ii++)
                {
                    // skip items that have already been processed.
                    if (processedItems[ii] || monitoredItems[ii] == null)
                    {
                        continue;
                    }

                    // check handle.
                    NodeHandle? handle = IsHandleInNamespace(monitoredItems[ii].ManagerHandle);
                    if (handle == null)
                    {
                        continue;
                    }

                    // owned by this node manager.
                    processedItems[ii] = true;
                    transferredItems.Add(monitoredItems[ii]);
                    if (sendInitialValues &&
                        !deferInitialValues)
                    {
                        monitoredItems[ii].SetupResendDataTrigger();
                    }
                    errors[ii] = StatusCodes.Good;
                }
            }

            // do any post processing.
            OnMonitoredItemsTransferred(systemContext, transferredItems);
        }

        /// <summary>
        /// Called after transfer of MonitoredItems.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="monitoredItems">The transferred monitored items.</param>
        protected virtual void OnMonitoredItemsTransferred(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            // defined by the sub-class
        }

        /// <summary>
        /// Changes the monitoring mode for a set of monitored items.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="monitoringMode">The monitoring mode.</param>
        /// <param name="monitoredItems">The set of monitoring items to update.</param>
        /// <param name="processedItems">Flags indicating which items have been processed.</param>
        /// <param name="errors">Any errors.</param>
        public virtual void SetMonitoringMode(
            OperationContext context,
            MonitoringMode monitoringMode,
            IList<IMonitoredItem> monitoredItems,
            IList<bool> processedItems,
            IList<ServiceResult> errors)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);
            var nodesInNamespace = new List<(int, NodeHandle)>(monitoredItems.Count);

            for (int ii = 0; ii < monitoredItems.Count; ii++)
            {
                // skip items that have already been processed.
                if (processedItems[ii] || monitoredItems[ii] == null)
                {
                    continue;
                }

                // check handle.
                NodeHandle? handle = IsHandleInNamespace(monitoredItems[ii].ManagerHandle);

                if (handle == null)
                {
                    continue;
                }

                nodesInNamespace.Add((ii, handle));
            }

            if (nodesInNamespace.Count == 0)
            {
                return;
            }

            var changedItems = new List<IMonitoredItem>();

            lock (Lock)
            {
                foreach ((int, NodeHandle) nodeInNamespace in nodesInNamespace)
                {
                    int ii = nodeInNamespace.Item1;
                    NodeHandle handle = nodeInNamespace.Item2;

                    // indicate whether it was processed or not.
                    processedItems[ii] = true;

                    // update monitoring mode.
                    errors[ii] = SetMonitoringMode(
                        systemContext,
                        monitoredItems[ii],
                        monitoringMode,
                        handle);

                    // save the modified item.
                    if (ServiceResult.IsGood(errors[ii]))
                    {
                        changedItems.Add(monitoredItems[ii]);
                    }
                }
            }

            lock (Lock)
            {
                m_monitoredItemManager.ApplyChanges();
            }

            // do any post processing.
            OnSetMonitoringModeComplete(systemContext, changedItems);
        }

        /// <summary>
        /// Called when a batch of monitored items has their monitoring mode changed.
        /// </summary>
        protected virtual void OnSetMonitoringModeComplete(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            // defined by the sub-class
        }

        /// <summary>
        /// Changes the monitoring mode for an item.
        /// </summary>
        protected virtual ServiceResult SetMonitoringMode(
            ServerSystemContext context,
            IMonitoredItem monitoredItem,
            MonitoringMode monitoringMode,
            NodeHandle handle)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            var sampledDataChangeMonitoredItem = monitoredItem as ISampledDataChangeMonitoredItem;

            (ServiceResult result, MonitoringMode? previousMode) = m_monitoredItemManager
                .SetMonitoringModeAsync(
                    context,
                    sampledDataChangeMonitoredItem!,
                    monitoringMode,
                    handle).AsTask().GetAwaiter().GetResult();

            // report change.
            if (ServiceResult.IsGood(result) && previousMode != monitoringMode)
            {
                OnMonitoringModeChanged(
                    context,
                    handle,
                    sampledDataChangeMonitoredItem!,
                    (MonitoringMode)previousMode!,
                    monitoringMode);
            }

            return result;
        }

        /// <summary>
        /// Called after changing the MonitoringMode for a MonitoredItem.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="handle">The handle for the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="previousMode">The previous monitoring mode.</param>
        /// <param name="monitoringMode">The current monitoring mode.</param>
        protected virtual void OnMonitoringModeChanged(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode)
        {
            // overridden by the sub-class.
        }

        /// <summary>
        /// Called when a session is closed.
        /// </summary>
        public virtual void SessionClosing(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions)
        {
        }

        /// <summary>
        /// Called when a session is activated and the user identity has changed.
        /// Invalidates cached role permissions for all monitored items belonging to the session
        /// so that permissions are re-evaluated on the next data change notification.
        /// </summary>
        public virtual void SessionActivated(OperationContext context, NodeId sessionId)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            foreach (MonitoredNode2 monitoredNode in m_monitoredItemManager.MonitoredNodes.Values)
            {
                monitoredNode.InvalidatePermissionCacheForSession(sessionId);
            }
        }

        /// <summary>
        /// Returns true if a node is in a view.
        /// </summary>
        /// <remarks>
        /// Delegates to <see cref="IsNodeInView(ServerSystemContext, NodeId, NodeState)"/>,
        /// which sub-classes override to implement view membership.
        /// </remarks>
        public virtual bool IsNodeInView(OperationContext context, NodeId viewId, object nodeHandle)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            if (nodeHandle is not NodeHandle handle)
            {
                return false;
            }

            if (handle.Node != null)
            {
                return IsNodeInView(SystemContext.Copy(context), viewId, handle.Node);
            }

            return false;
        }

        /// <summary>
        /// Returns the metadata containing the AccessRestrictions, RolePermissions and UserRolePermissions for the node.
        /// Returns null if the node does not exist.
        /// </summary>
        /// <remarks>
        /// This method validates any placeholder handle.
        /// </remarks>
        public virtual NodeMetadata? GetPermissionMetadata(
            OperationContext context,
            object targetHandle,
            BrowseResultMask resultMask,
            Dictionary<NodeId, Variant[]> uniqueNodesServiceAttributesCache,
            bool permissionsOnly)
        {
            using NodeManagerOperation operation = BeginNodeManagerOperation();
            ServerSystemContext systemContext = SystemContext.Copy(context);

            // check for valid handle.
            NodeHandle? handle = IsHandleInNamespace(targetHandle);

            if (handle == null)
            {
                return null;
            }

            lock (Lock)
            {
                // validate node.
                NodeState? target = ValidateNode(systemContext, handle, null!);

                if (target == null)
                {
                    return null;
                }

                ArrayOf<Variant> values = default;

                NamespaceDefaultPermissions? permissionDefaults =
                    AsyncCustomNodeManager.RequiresDynamicPermissionReads(target)
                        ? NamespaceDefaultPermissionReader.Read(Server, systemContext, target.NodeId.NamespaceIndex)
                        : null;

                // construct the meta-data object.
                var metadata = new NodeMetadata(target, target.NodeId)
                {
                    IsPartOfTypeHierarchy = target.IsPartOfTypeHierarchy
                };

                // Treat the case of calls originating from the optimized services that use the cache (Read, Browse and Call services)
                if (uniqueNodesServiceAttributesCache != null)
                {
                    NodeId key = handle.NodeId;
                    if (uniqueNodesServiceAttributesCache.ContainsKey(key) &&
                        !AsyncCustomNodeManager.RequiresDynamicPermissionReads(target))
                    {
                        if (uniqueNodesServiceAttributesCache[key].Length == 0)
                        {
                            values = ReadAndCacheValidationAttributes(
                                uniqueNodesServiceAttributesCache,
                                systemContext,
                                target,
                                key,
                                permissionDefaults);
                        }
                        else
                        {
                            // Retrieve value from cache
                            values = uniqueNodesServiceAttributesCache[key];
                        }
                    }
                    else
                    {
                        values = ReadAndCacheValidationAttributes(
                            uniqueNodesServiceAttributesCache,
                            systemContext,
                            target,
                            key,
                            permissionDefaults);
                    }

                    SetAccessAndRolePermissions(values, metadata);
                } // All other calls that do not use the cache
                else if (permissionsOnly || AsyncCustomNodeManager.RequiresDynamicPermissionReads(target))
                {
                    values = ReadValidationAttributes(systemContext, target, permissionDefaults);
                    SetAccessAndRolePermissions(values, metadata);
                }

                SetDefaultPermissions(systemContext, target, metadata, permissionDefaults);

                return metadata;
            }
        }

        /// <summary>
        /// Set the metadata default permission values for DefaultAccessRestrictions, DefaultRolePermissions and DefaultUserRolePermissions
        /// </summary>
        private void SetDefaultPermissions(
            ServerSystemContext systemContext,
            NodeState target,
            NodeMetadata metadata,
            NamespaceDefaultPermissions? permissionDefaults = null)
        {
            NamespaceDefaultPermissions defaults = permissionDefaults ?? NamespaceDefaultPermissionReader.Read(
                Server, systemContext, target.NodeId.NamespaceIndex);
            if (!StatusCode.IsGood(defaults.Status))
            {
                throw new ServiceResultException(defaults.Status);
            }
            metadata.DefaultAccessRestrictions = target.AccessRestrictions.HasValue
                ? AccessRestrictionType.None : defaults.DefaultAccessRestrictions;
            metadata.DefaultRolePermissions = defaults.DefaultRolePermissions;
            metadata.DefaultUserRolePermissions = defaults.DefaultUserRolePermissions;
        }

        /// <summary>
        /// Stores a reference count for entries in the component cache.
        /// </summary>
        private class CacheEntry
        {
            public int RefCount;
            public NodeState? Entry;
        }

        /// <summary>
        /// Looks up a component in cache.
        /// </summary>
        protected NodeState? LookupNodeInComponentCache(ISystemContext context, NodeHandle handle)
        {
            lock (Lock)
            {
                if (m_componentCache == null)
                {
                    return null;
                }

                CacheEntry? entry = null;

                if (!string.IsNullOrEmpty(handle.ComponentPath))
                {
                    if (m_componentCache.TryGetValue(handle.RootId, out entry))
                    {
                        return entry.Entry!.FindChildBySymbolicName(context, handle.ComponentPath);
                    }
                }
                else if (m_componentCache.TryGetValue(handle.NodeId, out entry))
                {
                    return entry.Entry;
                }

                return null;
            }
        }

        /// <summary>
        /// Removes a reference to a component in thecache.
        /// </summary>
        protected void RemoveNodeFromComponentCache(ISystemContext context, NodeHandle handle)
        {
            lock (Lock)
            {
                if (handle == null)
                {
                    return;
                }

                if (m_componentCache != null)
                {
                    NodeId nodeId = handle.NodeId;

                    if (!string.IsNullOrEmpty(handle.ComponentPath))
                    {
                        nodeId = handle.RootId;
                    }

                    if (m_componentCache.TryGetValue(nodeId, out CacheEntry? entry))
                    {
                        entry.RefCount--;

                        if (entry.RefCount == 0)
                        {
                            m_componentCache.Remove(nodeId);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Adds a node to the component cache.
        /// </summary>
        protected NodeState AddNodeToComponentCache(
            ISystemContext context,
            NodeHandle handle,
            NodeState node)
        {
            lock (Lock)
            {
                if (handle == null)
                {
                    return node;
                }

                m_componentCache ??= [];

                // check if a component is actually specified.
                if (!string.IsNullOrEmpty(handle.ComponentPath))
                {
                    if (m_componentCache.TryGetValue(handle.RootId, out CacheEntry? entry))
                    {
                        entry.RefCount++;

                        if (!string.IsNullOrEmpty(handle.ComponentPath))
                        {
                            return entry.Entry!
                                .FindChildBySymbolicName(context, handle.ComponentPath)!;
                        }

                        return entry.Entry!;
                    }

                    NodeState root = node.GetHierarchyRoot();

                    if (root != null)
                    {
                        entry = new CacheEntry { RefCount = 1, Entry = root };
                        m_componentCache.Add(handle.RootId, entry);
                    }
                }
                // simply add the node to the cache.
                else
                {
                    if (m_componentCache.TryGetValue(handle.NodeId, out CacheEntry? entry))
                    {
                        entry.RefCount++;
                        return entry.Entry!;
                    }

                    entry = new CacheEntry { RefCount = 1, Entry = node };
                    m_componentCache.Add(handle.NodeId, entry);
                }

                return node;
            }
        }

        private NodeManagerOperation BeginNodeManagerOperation()
        {
            return TryBeginNodeManagerOperation() ?? throw new ObjectDisposedException(GetType().Name);
        }

        private NodeManagerOperation? TryBeginNodeManagerOperation()
        {
            lock (m_operationLifetimeLock)
            {
                NodeManagerOperationContext? previous = m_operationContext.Value;
                if (m_disposed && previous?.Active != true)
                {
                    return null;
                }
                var context = new NodeManagerOperationContext(previous);
                m_operationContext.Value = context;
                m_operationCount++;
                return new NodeManagerOperation(this, context);
            }
        }

        private void CompleteNodeManagerOperation(NodeManagerOperationContext context)
        {
            lock (m_operationLifetimeLock)
            {
                if (!context.Active)
                {
                    return;
                }
                context.Active = false;
                if (ReferenceEquals(m_operationContext.Value, context))
                {
                    m_operationContext.Value = context.Previous;
                }
                m_operationCount--;
                if (m_disposed && m_operationCount == 0)
                {
                    m_operationsDrained.TrySetResult(true);
                }
            }
        }

        private async Task DisposeOwnedResourcesAsync()
        {
            try
            {
                await m_operationsDrained.Task.ConfigureAwait(false);
                try
                {
                    m_monitoredItemManager?.Dispose();
                }
                finally
                {
                    PredefinedNodes.Clear();
                }
                m_disposalCompleted.TrySetResult(true);
            }
            catch (Exception exception)
            {
                m_logger.NodeManagerDeferredCleanupFailed(exception);
                m_disposalCompleted.TrySetException(exception);
            }
        }

        private sealed class NodeManagerOperationContext(NodeManagerOperationContext? previous)
        {
            public NodeManagerOperationContext? Previous { get; } = previous;

            public bool Active { get; set; } = true;
        }

        private readonly struct NodeManagerOperation : IDisposable
        {
            public NodeManagerOperation(CustomNodeManager2 owner, NodeManagerOperationContext context)
            {
                m_owner = owner;
                m_context = context;
            }

            public void Dispose()
            {
                m_owner.CompleteNodeManagerOperation(m_context);
            }

            private readonly CustomNodeManager2 m_owner;
            private readonly NodeManagerOperationContext m_context;
        }

        private IReadOnlyList<string>? m_namespaceUris;
        private ushort[] m_namespaceIndexes;
        private NodeIdDictionary<CacheEntry>? m_componentCache;
        private readonly IAsyncNodeManager m_asyncNodeManager;

        /// <summary>
        /// A logger to use
        /// </summary>
#pragma warning disable IDE1006 // Naming Styles
        protected ILogger m_logger { get; }
#pragma warning restore IDE1006 // Naming Styles

        /// <summary>
        /// the monitored item manager of the NodeManager
        /// </summary>
        protected IMonitoredItemManager m_monitoredItemManager;
        private readonly Lock m_removedExternalReferencesLock = new();
        private readonly List<LocalReference> m_removedExternalReferences = [];
        private readonly Lock m_operationLifetimeLock = new();
        private readonly TaskCompletionSource<bool> m_operationsDrained =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> m_disposalCompleted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int m_operationCount;
        // Ambient (keep): re-entrant calls from overrides and NodeState callbacks join the admitted operation; the
        // API has no token.
        private readonly AsyncLocal<NodeManagerOperationContext?> m_operationContext = new();
        private bool m_disposed;
    }
}
