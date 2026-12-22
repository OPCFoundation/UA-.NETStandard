// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The 2.0.3 synchronous node manager base class, restored on top of
    /// <see cref="AsyncCustomNodeManager"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The constructors, <see cref="Lock"/> and the synchronous hooks keep
    /// their 2.0.3 shapes. Each hook is bridged to the
    /// <see cref="AsyncCustomNodeManager"/> hook it became: when a subclass
    /// overrides the synchronous hook, the asynchronous hook calls it; the
    /// default of the synchronous hook calls the asynchronous base and blocks
    /// on it. A hook the subclass does not override costs nothing, because
    /// the asynchronous hook then runs the base directly.
    /// </para>
    /// <para>
    /// Not restored: overrides of the synchronous service methods
    /// (<c>Read</c>, <c>Write</c>, <c>Call</c>, <c>HistoryRead</c>, the
    /// monitored-item services, <c>Browse</c>, <c>TranslateBrowsePath</c>).
    /// They used the <c>Processed</c> claim flag and <c>ReadValueId.Handle</c>,
    /// which 2.1 removed; override the asynchronous service methods of
    /// <see cref="AsyncCustomNodeManager"/> instead.
    /// </para>
    /// <para>
    /// The stack does not take <see cref="Lock"/>; it only orders the
    /// subclass's own code, as the 2.0.3 samples use it. Do not hold it while
    /// a base hook runs, because a base hook that completes asynchronously
    /// resumes on another thread, and a hook overridden on that thread that
    /// takes <see cref="Lock"/> waits forever.
    /// </para>
    /// </remarks>
    [Obsolete(MigrationShim.Removed + "Derive from AsyncCustomNodeManager and override its asynchronous hooks " +
        "(CreateAddressSpaceAsync, LoadPredefinedNodesAsync, AddBehaviourToPredefinedNodeAsync, ...)." +
        MigrationShim.NodeManagerGuide)]
    public class CustomNodeManager2 : AsyncCustomNodeManager, INodeManager
    {
        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="namespaceUris">The namespaces of the node manager.</param>
        protected CustomNodeManager2(IServerInternal server, params string[] namespaceUris)
            : base(server, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="namespaceUris">The namespaces of the node manager.</param>
        protected CustomNodeManager2(IServerInternal server, ILogger logger, params string[] namespaceUris)
            : base(server, logger, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="namespaceUris">The namespaces of the node manager.</param>
        protected CustomNodeManager2(
            IServerInternal server,
            ApplicationConfiguration configuration,
            params string[] namespaceUris)
            : base(server, configuration, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="namespaceUris">The namespaces of the node manager.</param>
        protected CustomNodeManager2(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            params string[] namespaceUris)
            : base(server, configuration, logger, namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="useSamplingGroups">Whether to sample with sampling groups.</param>
        /// <param name="namespaceUris">The namespaces of the node manager.</param>
        protected CustomNodeManager2(
            IServerInternal server,
            ApplicationConfiguration configuration,
            bool useSamplingGroups,
            params string[] namespaceUris)
            : base(server, configuration, ToSamplingPolicy(useSamplingGroups), namespaceUris)
        {
        }

        /// <summary>
        /// Initializes the node manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="useSamplingGroups">Whether to sample with sampling groups.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="namespaceUris">The namespaces of the node manager.</param>
        protected CustomNodeManager2(
            IServerInternal server,
            ApplicationConfiguration configuration,
            bool useSamplingGroups,
            ILogger logger,
            params string[] namespaceUris)
            : base(server, configuration, ToSamplingPolicy(useSamplingGroups), logger, namespaceUris)
        {
        }

        /// <summary>
        /// Maps the 2.0.3 sampling-group switch to the 2.1 policy: sampling groups sample
        /// every item (<see cref="ValueSamplingPolicy.Always"/>), monitored nodes push every
        /// item (<see cref="ValueSamplingPolicy.Never"/>).
        /// </summary>
        private static ValueSamplingPolicy ToSamplingPolicy(bool useSamplingGroups)
        {
            return useSamplingGroups ? ValueSamplingPolicy.Always : ValueSamplingPolicy.Never;
        }

        /// <summary>
        /// The lock the 2.0.3 subclasses take around their own state.
        /// </summary>
        [Obsolete(MigrationShim.Removed + "The stack does not take this lock in 2.1; guard the node manager's " +
            "own state with a lock of its own." + MigrationShim.NodeManagerGuide)]
        public object Lock { get; } = new object();

        /// <summary>
        /// Creates a node at run time, blocking on
        /// <see cref="AsyncCustomNodeManager.CreateNodeAsync"/>.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="parentId">The parent node.</param>
        /// <param name="referenceTypeId">The reference from the parent.</param>
        /// <param name="browseName">The browse name.</param>
        /// <param name="instance">The node to create.</param>
        /// <returns>The NodeId of the created node.</returns>
        [Obsolete(MigrationShim.Removed + "Use await CreateNodeAsync(...)." + MigrationShim.NodeManagerGuide)]
        public NodeId CreateNode(
            ServerSystemContext context,
            NodeId parentId,
            NodeId referenceTypeId,
            QualifiedName browseName,
            BaseInstanceState instance)
        {
            return MigrationShim.Wait(CreateNodeAsync(context, parentId, referenceTypeId, browseName, instance));
        }

        /// <summary>
        /// Creates the address space of the node manager.
        /// </summary>
        /// <param name="externalReferences">The references to add to nodes of other node managers.</param>
        [Obsolete(kHook + "CreateAddressSpaceAsync." + MigrationShim.NodeManagerGuide)]
        public virtual void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            MigrationShim.Wait(base.CreateAddressSpaceAsync(externalReferences));
        }

        /// <inheritdoc/>
        public override ValueTask CreateAddressSpaceAsync(
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.CreateAddressSpace)
                ? Run(() => CreateAddressSpace(externalReferences))
                : base.CreateAddressSpaceAsync(externalReferences, cancellationToken);
        }

        /// <summary>
        /// Deletes the address space of the node manager.
        /// </summary>
        [Obsolete(kHook + "DeleteAddressSpaceAsync." + MigrationShim.NodeManagerGuide)]
        public virtual void DeleteAddressSpace()
        {
            MigrationShim.Wait(base.DeleteAddressSpaceAsync());
        }

        /// <inheritdoc/>
        public override ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            return Has(Hook.DeleteAddressSpace)
                ? Run(DeleteAddressSpace)
                : base.DeleteAddressSpaceAsync(cancellationToken);
        }

        /// <summary>
        /// Loads predefined nodes from an embedded NodeSet resource.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="assembly">The assembly with the resource.</param>
        /// <param name="resourcePath">The resource path.</param>
        /// <param name="externalReferences">The references to add to nodes of other node managers.</param>
        [Obsolete(kHook + "LoadPredefinedNodesAsync." + MigrationShim.NodeManagerGuide)]
        public virtual void LoadPredefinedNodes(
            ISystemContext context,
            Assembly assembly,
            string resourcePath,
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            MigrationShim.Wait(base.LoadPredefinedNodesAsync(context, assembly, resourcePath, externalReferences));
        }

        /// <inheritdoc/>
        public override ValueTask LoadPredefinedNodesAsync(
            ISystemContext context,
            Assembly assembly,
            string resourcePath,
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.LoadPredefinedNodesFromResource)
                ? Run(() => LoadPredefinedNodes(context, assembly, resourcePath, externalReferences))
                : base.LoadPredefinedNodesAsync(context, assembly, resourcePath, externalReferences, cancellationToken);
        }

        /// <summary>
        /// Returns the predefined nodes of the node manager.
        /// </summary>
        /// <param name="context">The system context.</param>
        [Obsolete(kHook + "LoadPredefinedNodesAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual NodeStateCollection? LoadPredefinedNodes(ISystemContext context)
        {
            return MigrationShim.Wait(base.LoadPredefinedNodesAsync(context));
        }

        /// <inheritdoc/>
        protected override ValueTask<NodeStateCollection> LoadPredefinedNodesAsync(
            ISystemContext context,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.LoadPredefinedNodes)
                ? Run(() => LoadPredefinedNodes(context) ?? [])
                : base.LoadPredefinedNodesAsync(context, cancellationToken);
        }

        /// <summary>
        /// Loads and adds the predefined nodes, then adds the reverse references.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="externalReferences">The references to add to nodes of other node managers.</param>
        [Obsolete(kHook + "LoadPredefinedNodesAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void LoadPredefinedNodes(
            ISystemContext context,
            IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            MigrationShim.Wait(base.LoadPredefinedNodesAsync(context, externalReferences));
        }

        /// <inheritdoc/>
        protected override ValueTask LoadPredefinedNodesAsync(
            ISystemContext context,
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.LoadPredefinedNodesWithReferences)
                ? Run(() => LoadPredefinedNodes(context, externalReferences))
                : base.LoadPredefinedNodesAsync(context, externalReferences, cancellationToken);
        }

        /// <summary>
        /// Replaces a predefined node with the node that implements its behaviour.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="predefinedNode">The predefined node.</param>
        /// <returns>The node to register.</returns>
        [Obsolete(kHook + "AddBehaviourToPredefinedNodeAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual NodeState AddBehaviourToPredefinedNode(ISystemContext context, NodeState predefinedNode)
        {
            return MigrationShim.Wait(base.AddBehaviourToPredefinedNodeAsync(context, predefinedNode));
        }

        /// <inheritdoc/>
        protected override ValueTask<NodeState> AddBehaviourToPredefinedNodeAsync(
            ISystemContext context,
            NodeState predefinedNode,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.AddBehaviourToPredefinedNode)
                ? Run(() => AddBehaviourToPredefinedNode(context, predefinedNode))
                : base.AddBehaviourToPredefinedNodeAsync(context, predefinedNode, cancellationToken);
        }

        /// <summary>
        /// Registers a predefined node and its children.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="node">The node.</param>
        [Obsolete(kHook + "AddPredefinedNodeAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void AddPredefinedNode(ISystemContext context, NodeState node)
        {
            MigrationShim.Wait(base.AddPredefinedNodeAsync(
                context,
                node,
                t_registration ?? PredefinedNodeRegistration.TopLevel));
        }

        /// <inheritdoc/>
        protected override ValueTask AddPredefinedNodeAsync(
            ISystemContext context,
            NodeState node,
            PredefinedNodeRegistration registration,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.AddPredefinedNode)
                ? Run(() => AddPredefinedNode(context, node, registration))
                : base.AddPredefinedNodeAsync(context, node, registration, cancellationToken);
        }

        /// <summary>
        /// Calls the synchronous hook, which has no registration parameter,
        /// and hands the registration to its default implementation on this
        /// thread.
        /// </summary>
        private void AddPredefinedNode(ISystemContext context, NodeState node, PredefinedNodeRegistration registration)
        {
            PredefinedNodeRegistration? previous = t_registration;
            t_registration = registration;
            try
            {
                AddPredefinedNode(context, node);
            }
            finally
            {
                t_registration = previous;
            }
        }

        /// <summary>
        /// Removes a predefined node.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="node">The node.</param>
        /// <param name="referencesToRemove">Receives the references to remove from other node managers.</param>
        [Obsolete(kHook + "RemovePredefinedNodeAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void RemovePredefinedNode(
            ISystemContext context,
            NodeState node,
            List<LocalReference> referencesToRemove)
        {
            MigrationShim.Wait(base.RemovePredefinedNodeAsync(context, node, referencesToRemove));
        }

        /// <inheritdoc/>
        protected override ValueTask RemovePredefinedNodeAsync(
            ISystemContext context,
            NodeState node,
            List<LocalReference> referencesToRemove,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.RemovePredefinedNode)
                ? Run(() => RemovePredefinedNode(context, node, referencesToRemove))
                : base.RemovePredefinedNodeAsync(context, node, referencesToRemove, cancellationToken);
        }

        /// <summary>
        /// Adds the reverse references of the predefined nodes.
        /// </summary>
        /// <param name="externalReferences">The references to add to nodes of other node managers.</param>
        [Obsolete(kHook + "AddReverseReferencesAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void AddReverseReferences(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            MigrationShim.Wait(base.AddReverseReferencesAsync(externalReferences));
        }

        /// <inheritdoc/>
        protected override ValueTask AddReverseReferencesAsync(
            IDictionary<NodeId, IList<IReference>> externalReferences,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.AddReverseReferences)
                ? Run(() => AddReverseReferences(externalReferences))
                : base.AddReverseReferencesAsync(externalReferences, cancellationToken);
        }

        /// <summary>
        /// Removes a root notifier.
        /// </summary>
        /// <param name="notifier">The notifier.</param>
        [Obsolete(kHook + "RemoveRootNotifierAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void RemoveRootNotifier(NodeState notifier)
        {
            MigrationShim.Wait(base.RemoveRootNotifierAsync(notifier));
        }

        /// <inheritdoc/>
        protected override ValueTask RemoveRootNotifierAsync(NodeState notifier, CancellationToken cancellationToken = default)
        {
            return Has(Hook.RemoveRootNotifier)
                ? Run(() => RemoveRootNotifier(notifier))
                : base.RemoveRootNotifierAsync(notifier, cancellationToken);
        }

        /// <summary>
        /// Called after a node was removed.
        /// </summary>
        /// <param name="node">The node.</param>
        [Obsolete(kHook + "OnNodeRemovedAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void OnNodeRemoved(NodeState node)
        {
            MigrationShim.Wait(base.OnNodeRemovedAsync(node));
        }

        /// <inheritdoc/>
        protected override ValueTask OnNodeRemovedAsync(NodeState node, CancellationToken cancellationToken = default)
        {
            return Has(Hook.OnNodeRemoved)
                ? Run(() => OnNodeRemoved(node))
                : base.OnNodeRemovedAsync(node, cancellationToken);
        }

        /// <summary>
        /// Called when a session is activated.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="sessionId">The session.</param>
        [Obsolete(kHook + "SessionActivatedAsync." + MigrationShim.NodeManagerGuide)]
        public virtual void SessionActivated(OperationContext context, NodeId sessionId)
        {
            MigrationShim.Wait(base.SessionActivatedAsync(context, sessionId));
        }

        /// <inheritdoc/>
        public override ValueTask SessionActivatedAsync(
            OperationContext context,
            NodeId sessionId,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.SessionActivated)
                ? Run(() => SessionActivated(context, sessionId))
                : base.SessionActivatedAsync(context, sessionId, cancellationToken);
        }

        /// <summary>
        /// Called when a session is closing.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="sessionId">The session.</param>
        /// <param name="deleteSubscriptions">Whether the subscriptions are deleted.</param>
        [Obsolete(kHook + "SessionClosingAsync." + MigrationShim.NodeManagerGuide)]
        public virtual void SessionClosing(OperationContext context, NodeId sessionId, bool deleteSubscriptions)
        {
            MigrationShim.Wait(base.SessionClosingAsync(context, sessionId, deleteSubscriptions));
        }

        /// <inheritdoc/>
        public override ValueTask SessionClosingAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.SessionClosing)
                ? Run(() => SessionClosing(context, sessionId, deleteSubscriptions))
                : base.SessionClosingAsync(context, sessionId, deleteSubscriptions, cancellationToken);
        }

        /// <summary>
        /// Refreshes the conditions of the node manager.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="monitoredItems">The event monitored items to refresh.</param>
        [Obsolete(kHook + "ConditionRefreshAsync." + MigrationShim.NodeManagerGuide)]
        public virtual ServiceResult ConditionRefresh(OperationContext context, IList<IEventMonitoredItem> monitoredItems)
        {
            return MigrationShim.Wait(base.ConditionRefreshAsync(context, monitoredItems));
        }

        /// <inheritdoc/>
        public override ValueTask<ServiceResult> ConditionRefreshAsync(
            OperationContext context,
            IList<IEventMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.ConditionRefresh)
                ? Run(() => ConditionRefresh(context, monitoredItems))
                : base.ConditionRefreshAsync(context, monitoredItems, cancellationToken);
        }

        /// <summary>
        /// Returns the handle of a node of the node manager, or
        /// <see langword="null"/>.
        /// </summary>
        /// <param name="nodeId">The node.</param>
        [Obsolete(kHook + "GetManagerHandleAsync, which returns a NodeHandle." + MigrationShim.NodeManagerGuide)]
        public virtual object? GetManagerHandle(NodeId nodeId)
        {
            return MigrationShim.Wait(base.GetManagerHandleAsync(nodeId));
        }

        /// <inheritdoc/>
        public override ValueTask<NodeHandle?> GetManagerHandleAsync(
            NodeId nodeId,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.GetManagerHandle)
                ? Run(() => GetManagerHandle(nodeId) as NodeHandle)
                : base.GetManagerHandleAsync(nodeId, cancellationToken);
        }

        /// <summary>
        /// Returns the handle of a node of the node manager, or
        /// <see langword="null"/>, caching the nodes it finds.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="nodeId">The node.</param>
        /// <param name="cache">The nodes found during the request.</param>
        [Obsolete(kHook + "GetManagerHandleAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual NodeHandle? GetManagerHandle(
            ServerSystemContext context,
            NodeId nodeId,
            IDictionary<NodeId, NodeState> cache)
        {
            return MigrationShim.Wait(base.GetManagerHandleAsync(context, nodeId, cache));
        }

        /// <inheritdoc/>
        protected override ValueTask<NodeHandle> GetManagerHandleAsync(
            ServerSystemContext context,
            NodeId nodeId,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.GetManagerHandleWithCache)
                ? Run(() => GetManagerHandle(context, nodeId, cache)!)
                : base.GetManagerHandleAsync(context, nodeId, cache, cancellationToken);
        }

        /// <summary>
        /// Validates a node and returns it, or <see langword="null"/> when it
        /// no longer exists.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="cache">The nodes found during the request.</param>
        [Obsolete(kHook + "ValidateNodeAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual NodeState? ValidateNode(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache)
        {
            return MigrationShim.Wait(base.ValidateNodeAsync(context, handle, cache));
        }

        /// <inheritdoc/>
        protected override ValueTask<NodeState> ValidateNodeAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.ValidateNode)
                ? Run(() => ValidateNode(context, handle, cache)!)
                : base.ValidateNodeAsync(context, handle, cache, cancellationToken);
        }

        /// <summary>
        /// Finds a node in the request cache, or <see langword="null"/>.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="cache">The nodes found during the request.</param>
        [Obsolete(kHook + "FindNodeInCacheAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual NodeState? FindNodeInCache(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache)
        {
            return MigrationShim.Wait(base.FindNodeInCacheAsync(context, handle, cache));
        }

        /// <inheritdoc/>
        protected override ValueTask<NodeState> FindNodeInCacheAsync(
            ServerSystemContext context,
            NodeHandle handle,
            IDictionary<NodeId, NodeState> cache,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.FindNodeInCache)
                ? Run(() => FindNodeInCache(context, handle, cache)!)
                : base.FindNodeInCacheAsync(context, handle, cache, cancellationToken);
        }

        /// <summary>
        /// Called when an event monitored item subscribes to or unsubscribes
        /// from a node.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="monitoredNode">The monitored node.</param>
        /// <param name="unsubscribe">Whether the item unsubscribes.</param>
        [Obsolete(kHook + "OnSubscribeToEventsAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void OnSubscribeToEvents(
            ServerSystemContext context,
            MonitoredNode2 monitoredNode,
            bool unsubscribe)
        {
            MigrationShim.Wait(base.OnSubscribeToEventsAsync(context, monitoredNode, unsubscribe));
        }

        /// <inheritdoc/>
        protected override ValueTask OnSubscribeToEventsAsync(
            ServerSystemContext context,
            MonitoredNode2 monitoredNode,
            bool unsubscribe,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.OnSubscribeToEvents)
                ? Run(() => OnSubscribeToEvents(context, monitoredNode, unsubscribe))
                : base.OnSubscribeToEventsAsync(context, monitoredNode, unsubscribe, cancellationToken);
        }

        /// <summary>
        /// Called after a data change monitored item was deleted.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        [Obsolete(kHook + "OnMonitoredItemDeletedAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void OnMonitoredItemDeleted(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            MigrationShim.Wait(base.OnMonitoredItemDeletedAsync(context, handle, monitoredItem));
        }

        /// <inheritdoc/>
        protected override ValueTask OnMonitoredItemDeletedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.OnMonitoredItemDeleted)
                ? Run(() => OnMonitoredItemDeleted(context, handle, monitoredItem))
                : base.OnMonitoredItemDeletedAsync(context, handle, monitoredItem, cancellationToken);
        }

        /// <summary>
        /// Called after a data change monitored item was modified.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        [Obsolete(kHook + "OnMonitoredItemModifiedAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void OnMonitoredItemModified(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            MigrationShim.Wait(base.OnMonitoredItemModifiedAsync(context, handle, monitoredItem));
        }

        /// <inheritdoc/>
        protected override ValueTask OnMonitoredItemModifiedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.OnMonitoredItemModified)
                ? Run(() => OnMonitoredItemModified(context, handle, monitoredItem))
                : base.OnMonitoredItemModifiedAsync(context, handle, monitoredItem, cancellationToken);
        }

        /// <summary>
        /// Called after the monitoring mode of a data change monitored item
        /// changed.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="previousMode">The previous monitoring mode.</param>
        /// <param name="monitoringMode">The new monitoring mode.</param>
        [Obsolete(kHook + "OnMonitoringModeChangedAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void OnMonitoringModeChanged(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode)
        {
            MigrationShim.Wait(base.OnMonitoringModeChangedAsync(
                context, handle, monitoredItem, previousMode, monitoringMode));
        }

        /// <inheritdoc/>
        protected override ValueTask OnMonitoringModeChangedAsync(
            ServerSystemContext context,
            NodeHandle handle,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode previousMode,
            MonitoringMode monitoringMode,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.OnMonitoringModeChanged)
                ? Run(() => OnMonitoringModeChanged(context, handle, monitoredItem, previousMode, monitoringMode))
                : base.OnMonitoringModeChangedAsync(
                    context, handle, monitoredItem, previousMode, monitoringMode, cancellationToken);
        }

        /// <summary>
        /// Called after monitored items were transferred to another
        /// subscription.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="monitoredItems">The monitored items.</param>
        [Obsolete(kHook + "OnMonitoredItemsTransferredAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void OnMonitoredItemsTransferred(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            MigrationShim.Wait(base.OnMonitoredItemsTransferredAsync(context, monitoredItems));
        }

        /// <inheritdoc/>
        protected override ValueTask OnMonitoredItemsTransferredAsync(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.OnMonitoredItemsTransferred)
                ? Run(() => OnMonitoredItemsTransferred(context, monitoredItems))
                : base.OnMonitoredItemsTransferredAsync(context, monitoredItems, cancellationToken);
        }

        /// <summary>
        /// Called after monitored items were deleted.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="monitoredItems">The monitored items.</param>
        [Obsolete(kHook + "OnDeleteMonitoredItemsCompleteAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void OnDeleteMonitoredItemsComplete(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            MigrationShim.Wait(base.OnDeleteMonitoredItemsCompleteAsync(context, monitoredItems));
        }

        /// <inheritdoc/>
        protected override ValueTask OnDeleteMonitoredItemsCompleteAsync(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.OnDeleteMonitoredItemsComplete)
                ? Run(() => OnDeleteMonitoredItemsComplete(context, monitoredItems))
                : base.OnDeleteMonitoredItemsCompleteAsync(context, monitoredItems, cancellationToken);
        }

        /// <summary>
        /// Called after the monitoring mode of monitored items was set.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="monitoredItems">The monitored items.</param>
        [Obsolete(kHook + "OnSetMonitoringModeCompleteAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void OnSetMonitoringModeComplete(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            MigrationShim.Wait(base.OnSetMonitoringModeCompleteAsync(context, monitoredItems));
        }

        /// <inheritdoc/>
        protected override ValueTask OnSetMonitoringModeCompleteAsync(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.OnSetMonitoringModeComplete)
                ? Run(() => OnSetMonitoringModeComplete(context, monitoredItems))
                : base.OnSetMonitoringModeCompleteAsync(context, monitoredItems, cancellationToken);
        }

        /// <summary>
        /// Called after monitored items were modified.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="monitoredItems">The monitored items.</param>
        [Obsolete(kHook + "OnModifyMonitoredItemsCompleteAsync." + MigrationShim.NodeManagerGuide)]
        protected virtual void OnModifyMonitoredItemsComplete(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems)
        {
            MigrationShim.Wait(base.OnModifyMonitoredItemsCompleteAsync(context, monitoredItems));
        }

        /// <inheritdoc/>
        protected override ValueTask OnModifyMonitoredItemsCompleteAsync(
            ServerSystemContext context,
            IList<IMonitoredItem> monitoredItems,
            CancellationToken cancellationToken = default)
        {
            return Has(Hook.OnModifyMonitoredItemsComplete)
                ? Run(() => OnModifyMonitoredItemsComplete(context, monitoredItems))
                : base.OnModifyMonitoredItemsCompleteAsync(context, monitoredItems, cancellationToken);
        }

        private const string kHook = MigrationShim.Removed + "Override the asynchronous hook ";

        /// <summary>
        /// Runs a synchronous hook and returns its outcome as a completed
        /// or faulted value task.
        /// </summary>
        private static ValueTask Run(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                return new ValueTask(Task.FromException(ex));
            }
            return default;
        }

        /// <summary>
        /// Runs a synchronous hook and returns its outcome as a completed
        /// or faulted value task.
        /// </summary>
        /// <typeparam name="T">The result type.</typeparam>
        private static ValueTask<T> Run<T>(Func<T> func)
        {
            T result;
            try
            {
                result = func();
            }
            catch (Exception ex)
            {
                return new ValueTask<T>(Task.FromException<T>(ex));
            }
            return new ValueTask<T>(result);
        }

        private bool Has(Hook hook)
        {
            Hook hooks = m_hooks ??= s_hooks.GetOrAdd(GetType(), FindOverriddenHooks);
            return (hooks & hook) != 0;
        }

        /// <summary>
        /// Finds the synchronous hooks that the concrete type overrides.
        /// </summary>
        private static Hook FindOverriddenHooks(Type type)
        {
            const BindingFlags kFlags =
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var overridden = new HashSet<int>();
            for (Type? current = type; current != null && current != typeof(CustomNodeManager2); current = current.BaseType)
            {
                foreach (MethodInfo method in current.GetMethods(kFlags))
                {
                    MethodInfo definition = method.GetBaseDefinition();
                    if (definition.DeclaringType == typeof(CustomNodeManager2))
                    {
                        overridden.Add(definition.MetadataToken);
                    }
                }
            }
            Hook hooks = Hook.None;
            foreach ((Hook hook, int token) in s_hookTokens.Value)
            {
                if (overridden.Contains(token))
                {
                    hooks |= hook;
                }
            }
            return hooks;
        }

        private static (Hook, int)[] HookTokens()
        {
            Type references = typeof(IDictionary<NodeId, IList<IReference>>);
            Type cache = typeof(IDictionary<NodeId, NodeState>);
            Type items = typeof(IList<IMonitoredItem>);
            Type context = typeof(ServerSystemContext);
            return
            [
                Token(Hook.CreateAddressSpace, nameof(CreateAddressSpace), references),
                Token(Hook.DeleteAddressSpace, nameof(DeleteAddressSpace)),
                Token(Hook.LoadPredefinedNodesFromResource, nameof(LoadPredefinedNodes),
                    typeof(ISystemContext), typeof(Assembly), typeof(string), references),
                Token(Hook.LoadPredefinedNodes, nameof(LoadPredefinedNodes), typeof(ISystemContext)),
                Token(Hook.LoadPredefinedNodesWithReferences, nameof(LoadPredefinedNodes),
                    typeof(ISystemContext), references),
                Token(Hook.AddBehaviourToPredefinedNode, nameof(AddBehaviourToPredefinedNode),
                    typeof(ISystemContext), typeof(NodeState)),
                Token(Hook.AddPredefinedNode, nameof(AddPredefinedNode), typeof(ISystemContext), typeof(NodeState)),
                Token(Hook.RemovePredefinedNode, nameof(RemovePredefinedNode),
                    typeof(ISystemContext), typeof(NodeState), typeof(List<LocalReference>)),
                Token(Hook.AddReverseReferences, nameof(AddReverseReferences), references),
                Token(Hook.RemoveRootNotifier, nameof(RemoveRootNotifier), typeof(NodeState)),
                Token(Hook.OnNodeRemoved, nameof(OnNodeRemoved), typeof(NodeState)),
                Token(Hook.SessionActivated, nameof(SessionActivated), typeof(OperationContext), typeof(NodeId)),
                Token(Hook.SessionClosing, nameof(SessionClosing),
                    typeof(OperationContext), typeof(NodeId), typeof(bool)),
                Token(Hook.ConditionRefresh, nameof(ConditionRefresh),
                    typeof(OperationContext), typeof(IList<IEventMonitoredItem>)),
                Token(Hook.GetManagerHandle, nameof(GetManagerHandle), typeof(NodeId)),
                Token(Hook.GetManagerHandleWithCache, nameof(GetManagerHandle), context, typeof(NodeId), cache),
                Token(Hook.ValidateNode, nameof(ValidateNode), context, typeof(NodeHandle), cache),
                Token(Hook.FindNodeInCache, nameof(FindNodeInCache), context, typeof(NodeHandle), cache),
                Token(Hook.OnSubscribeToEvents, nameof(OnSubscribeToEvents),
                    context, typeof(MonitoredNode2), typeof(bool)),
                Token(Hook.OnMonitoredItemDeleted, nameof(OnMonitoredItemDeleted),
                    context, typeof(NodeHandle), typeof(ISampledDataChangeMonitoredItem)),
                Token(Hook.OnMonitoredItemModified, nameof(OnMonitoredItemModified),
                    context, typeof(NodeHandle), typeof(ISampledDataChangeMonitoredItem)),
                Token(Hook.OnMonitoringModeChanged, nameof(OnMonitoringModeChanged),
                    context, typeof(NodeHandle), typeof(ISampledDataChangeMonitoredItem),
                    typeof(MonitoringMode), typeof(MonitoringMode)),
                Token(Hook.OnMonitoredItemsTransferred, nameof(OnMonitoredItemsTransferred), context, items),
                Token(Hook.OnDeleteMonitoredItemsComplete, nameof(OnDeleteMonitoredItemsComplete), context, items),
                Token(Hook.OnSetMonitoringModeComplete, nameof(OnSetMonitoringModeComplete), context, items),
                Token(Hook.OnModifyMonitoredItemsComplete, nameof(OnModifyMonitoredItemsComplete), context, items)
            ];
        }

        private static (Hook, int) Token(Hook hook, string name, params Type[] parameters)
        {
            MethodInfo method = typeof(CustomNodeManager2).GetMethod(
                name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null,
                parameters,
                null) ?? throw new MissingMethodException(nameof(CustomNodeManager2), name);
            return (hook, method.MetadataToken);
        }

        [ThreadStatic]
        private static PredefinedNodeRegistration? t_registration;

        private static readonly ConcurrentDictionary<Type, Hook> s_hooks = new();
        private static readonly Lazy<(Hook, int)[]> s_hookTokens = new(HookTokens);
        private Hook? m_hooks;

        [Flags]
        private enum Hook : long
        {
            None = 0,
            CreateAddressSpace = 1L << 0,
            DeleteAddressSpace = 1L << 1,
            LoadPredefinedNodesFromResource = 1L << 2,
            LoadPredefinedNodes = 1L << 3,
            LoadPredefinedNodesWithReferences = 1L << 4,
            AddBehaviourToPredefinedNode = 1L << 5,
            AddPredefinedNode = 1L << 6,
            RemovePredefinedNode = 1L << 7,
            AddReverseReferences = 1L << 8,
            RemoveRootNotifier = 1L << 10,
            OnNodeRemoved = 1L << 11,
            SessionActivated = 1L << 12,
            SessionClosing = 1L << 13,
            ConditionRefresh = 1L << 14,
            GetManagerHandle = 1L << 15,
            GetManagerHandleWithCache = 1L << 16,
            ValidateNode = 1L << 17,
            FindNodeInCache = 1L << 18,
            OnSubscribeToEvents = 1L << 19,
            OnMonitoredItemDeleted = 1L << 20,
            OnMonitoredItemModified = 1L << 21,
            OnMonitoringModeChanged = 1L << 22,
            OnMonitoredItemsTransferred = 1L << 23,
            OnDeleteMonitoredItemsComplete = 1L << 24,
            OnSetMonitoringModeComplete = 1L << 25,
            OnModifyMonitoredItemsComplete = 1L << 26
        }
    }
}
