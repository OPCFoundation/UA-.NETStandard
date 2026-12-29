// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The shared sampler of a node manager: sampling groups poll the values of the items
    /// whose source cannot report changes. Used by <see cref="ValueMonitoringManager"/>.
    /// </summary>
    internal class SamplingGroupMonitoredItemManager :
        IMonitoredItemManager,
        IMonitoredItemSourceManager,
        ICustomMonitoredItemManager
    {
        /// <inheritdoc/>
        public SamplingGroupMonitoredItemManager(
            IAsyncNodeManager nodeManager,
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            m_samplingGroupManager = new SamplingGroupManager(
                server,
                nodeManager,
                (uint)configuration.ServerConfiguration!.MaxNotificationQueueSize,
                (uint)configuration.ServerConfiguration.MaxDurableNotificationQueueSize,
                configuration.ServerConfiguration.AvailableSamplingRates.ToArray()!);

            m_nodeManager = nodeManager;
            m_server = server;
            MonitoredNodes = [];
            MonitoredItems = new ConcurrentDictionary<uint, IMonitoredItem>();
        }

        /// <summary>
        /// Creates a monitored-item manager with a supplied sampling-group manager.
        /// </summary>
        internal SamplingGroupMonitoredItemManager(
            IAsyncNodeManager nodeManager,
            IServerInternal server,
            SamplingGroupManager samplingGroupManager)
            : this(nodeManager, server, samplingGroupManager, new ConcurrentDictionary<uint, IMonitoredItem>())
        {
        }

        /// <summary>
        /// Creates the sampler with an item table shared with the push half.
        /// </summary>
        internal SamplingGroupMonitoredItemManager(
            IAsyncNodeManager nodeManager,
            IServerInternal server,
            SamplingGroupManager samplingGroupManager,
            ConcurrentDictionary<uint, IMonitoredItem> monitoredItems)
        {
            m_nodeManager = nodeManager;
            m_server = server;
            m_samplingGroupManager = samplingGroupManager;
            MonitoredNodes = [];
            MonitoredItems = monitoredItems;
        }

        /// <inheritdoc/>
        public NodeIdDictionary<MonitoredNode2> MonitoredNodes { get; }

        /// <inheritdoc/>
        public ConcurrentDictionary<uint, IMonitoredItem> MonitoredItems { get; }

        /// <summary>
        /// Queues a semantic resample through the lifecycle-owned sampling groups.
        /// </summary>
        internal bool TryQueueSemanticResample(NodeState source, ISampledDataChangeMonitoredItem item)
        {
            return m_samplingGroupManager.TryQueueSemanticResample(source, item);
        }

        /// <summary>
        /// Waits for semantic resamples already admitted by the sampling groups.
        /// </summary>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <returns>A task that completes when pending resamples finish.</returns>
        internal ValueTask WaitForPendingSemanticResamplesAsync(CancellationToken cancellationToken)
        {
            return m_samplingGroupManager.WaitForPendingSemanticResamplesAsync(cancellationToken);
        }

        /// <inheritdoc/>
        public ISampledDataChangeMonitoredItem CreateMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            ServerSystemContext context,
            NodeHandle handle,
            uint subscriptionId,
            double publishingInterval,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemCreateRequest itemToCreate,
            Range euRange,
            MonitoringFilter filterToUse,
            double samplingInterval,
            uint revisedQueueSize,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache)
        {
            // set min sampling interval if 0
            if (samplingInterval.CompareTo(0.0) == 0)
            {
                samplingInterval = 1;
            }

            uint monitoredItemId = monitoredItemIdFactory.GetNextId();

            // create monitored item.
            ISampledDataChangeMonitoredItem monitoredItem =
                m_samplingGroupManager.CreateMonitoredItem(
                    context.OperationContext!,
                    subscriptionId,
                    publishingInterval,
                    timestampsToReturn,
                    monitoredItemId,
                    handle,
                    itemToCreate,
                    filterToUse,
                    euRange,
                    samplingInterval,
                    createDurable,
                    sourceSamplingInterval: Math.Max(1, SubscriptionManager.CalculateRevisedSamplingInterval(
                        0, 1, handle.Node, itemToCreate.ItemToMonitor.AttributeId, 0)));

            // save the monitored item.
            MonitoredItems.AddOrUpdate(
                monitoredItemId,
                monitoredItem,
                (key, oldValue) => monitoredItem);

            return monitoredItem;
        }

        /// <summary>
        /// Creates an item of a raw provider, which is not sampled yet. Every request applies the
        /// changes of the shared sampling groups, so an item that was registered before its first
        /// value is queued could report a newer sample first.
        /// </summary>
        /// <param name="context">The context of the request.</param>
        /// <param name="handle">The handle of the node.</param>
        /// <param name="subscriptionId">The subscription of the item.</param>
        /// <param name="publishingInterval">The publishing interval of the subscription.</param>
        /// <param name="timestampsToReturn">The timestamps the item reports.</param>
        /// <param name="itemToCreate">The request.</param>
        /// <param name="euRange">The range a deadband in percent refers to.</param>
        /// <param name="filterToUse">The revised filter.</param>
        /// <param name="samplingInterval">The revised sampling interval.</param>
        /// <param name="minimumInterval">The shortest interval the node supports, if the provider tells it.</param>
        /// <param name="createDurable">Whether the queue of the item is durable.</param>
        /// <param name="monitoredItemIdFactory">Creates the id of the item.</param>
        internal ISampledDataChangeMonitoredItem CreateUnsampledItem(
            OperationContext context,
            NodeHandle handle,
            uint subscriptionId,
            double publishingInterval,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemCreateRequest itemToCreate,
            Range euRange,
            MonitoringFilter filterToUse,
            double samplingInterval,
            double minimumInterval,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory)
        {
            uint monitoredItemId = monitoredItemIdFactory.GetNextId();
            ISampledDataChangeMonitoredItem monitoredItem = m_samplingGroupManager.CreateUnsampledItem(
                context,
                subscriptionId,
                publishingInterval,
                timestampsToReturn,
                monitoredItemId,
                handle,
                itemToCreate,
                filterToUse,
                euRange,
                // 0 asks for the fastest rate.
                samplingInterval > 0 ? samplingInterval : DataChangeMonitoredItem.PolledSourceInterval,
                createDurable,
                DataChangeMonitoredItem.PolledSourceInterval);
            if (MonitoredItemFastPath.TryGetNative(monitoredItem, out DataChangeMonitoredItem? native))
            {
                native.SetMinimumSamplingInterval(minimumInterval);
            }
            MonitoredItems[monitoredItemId] = monitoredItem;
            return monitoredItem;
        }

        /// <summary>
        /// Registers an item of <see cref="CreateUnsampledItem"/> for sampling, once its first value
        /// was read.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="initialValueQueued">
        /// Whether the item has taken its first value. It is sampled at once otherwise.
        /// </param>
        /// <param name="savedOwnerIdentity">Owner identity for sessionless groups.</param>
        internal void StartSampling(
            OperationContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            bool initialValueQueued,
            IUserIdentity? savedOwnerIdentity = null)
        {
            if (initialValueQueued)
            {
                m_samplingGroupManager.StartMonitoringWithInitialValue(context, monitoredItem, savedOwnerIdentity);
            }
            else
            {
                m_samplingGroupManager.StartMonitoring(context, monitoredItem, savedOwnerIdentity);
            }
        }

        /// <inheritdoc/>
        ISampledDataChangeMonitoredItem ICustomMonitoredItemManager.CreateCustomMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            ServerSystemContext context,
            NodeHandle handle,
            uint subscriptionId,
            double publishingInterval,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemCreateRequest itemToCreate,
            Range euRange,
            MonitoringFilter filterToUse,
            double samplingInterval,
            uint revisedQueueSize,
            bool createDurable,
            MonitoredItemIdFactory monitoredItemIdFactory,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache,
            Action<ISystemContext, NodeHandle> removeNodeFromComponentCache,
            MonitoredItemFactory factory,
            bool initialValueQueued)
        {
            _ = addNodeToComponentCache;
            _ = removeNodeFromComponentCache;

            if (samplingInterval.CompareTo(0.0) == 0)
            {
                samplingInterval = 1;
            }

            uint monitoredItemId;
            do
            {
                monitoredItemId = monitoredItemIdFactory.GetNextId();
            } while (!MonitoredItems.TryAdd(monitoredItemId, null!));

            ISampledDataChangeMonitoredItem? monitoredItem = null;
            bool monitoringStarted = false;
            try
            {
                var factoryContext = new MonitoredItemFactoryContext(
                    server,
                    nodeManager,
                    context,
                    handle,
                    subscriptionId,
                    monitoredItemId,
                    publishingInterval,
                    diagnosticsMasks,
                    timestampsToReturn,
                    itemToCreate,
                    euRange,
                    filterToUse,
                    samplingInterval,
                    revisedQueueSize,
                    createDurable);
                monitoredItem = factory(factoryContext);
                CustomMonitoredItemValidation.Validate(factoryContext, monitoredItem);

                // the node manager reads and queues the initial value after creating
                // the item, so the group does not take another immediate sample.
                if (initialValueQueued)
                {
                    m_samplingGroupManager.MarkInitialValueQueued(monitoredItem);
                }

                m_samplingGroupManager.StartMonitoring(
                    context.OperationContext!,
                    monitoredItem);
                monitoringStarted = true;
                MonitoredItems[monitoredItemId] = monitoredItem;
                return monitoredItem;
            }
            catch
            {
                if (monitoringStarted)
                {
                    m_samplingGroupManager.StopMonitoring(monitoredItem!);
                }
                MonitoredItems.TryRemove(monitoredItemId, out _);
                monitoredItem?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Returns the sampling interval a data item created or modified with the revised
        /// sampling interval reports once its sampling group rounds it to a supported rate.
        /// </summary>
        internal double GetGroupSamplingInterval(double samplingInterval)
        {
            // the same minimum the create path applies.
            if (samplingInterval.CompareTo(0.0) == 0)
            {
                samplingInterval = 1;
            }

            return m_samplingGroupManager.GetGroupSamplingInterval(samplingInterval);
        }

        /// <inheritdoc/>
        public void ApplyChanges()
        {
            // update all groups with any new items.
            m_samplingGroupManager.ApplyChanges();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes the sampler and waits for the samples in flight.
        /// </summary>
        internal ValueTask StopAsync()
        {
            Dispose();
            return m_samplingGroupManager.StopAsync();
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                m_samplingGroupManager?.Dispose();
            }
        }

        /// <inheritdoc/>
        public StatusCode DeleteMonitoredItem(
            ServerSystemContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            NodeHandle handle)
        {
            (ServiceResult result, _) = RemoveRegistration(
                monitoredItem, monitoredItem, handle is null ? NodeId.Null : handle.NodeId, sourceRelease: false);
            return result.StatusCode;
        }

        /// <inheritdoc/>
        public ServiceResult? ModifyMonitoredItem(
            ServerSystemContext context,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoringFilter filterToUse,
            Range euRange,
            double samplingInterval,
            uint revisedQueueSize,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoredItemModifyRequest itemToModify)
        {
            // validate monitored item.
            if (!MonitoredItems.TryGetValue(
                monitoredItem.Id,
                out IMonitoredItem? existingMonitoredItem))
            {
                return StatusCodes.BadMonitoredItemIdInvalid;
            }

            if (!ReferenceEquals(monitoredItem, existingMonitoredItem))
            {
                return StatusCodes.BadMonitoredItemIdInvalid;
            }

            return m_samplingGroupManager.ModifyMonitoredItem(
                context.OperationContext!,
                timestampsToReturn,
                monitoredItem,
                itemToModify,
                filterToUse,
                euRange,
                revisedSamplingInterval: samplingInterval);
        }

        /// <inheritdoc/>
        /// <param name="context">The server system context.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="monitoringMode">The monitoring mode.</param>
        /// <param name="handle">The node handle.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        public async ValueTask<(ServiceResult, MonitoringMode?)> SetMonitoringModeAsync(
            ServerSystemContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            MonitoringMode monitoringMode,
            NodeHandle handle,
            CancellationToken cancellationToken = default)
        {
            if (!MonitoredItems.TryGetValue(
                monitoredItem.Id,
                out IMonitoredItem? existingMonitoredItem))
            {
                return (StatusCodes.BadMonitoredItemIdInvalid, null);
            }

            if (!ReferenceEquals(monitoredItem, existingMonitoredItem))
            {
                return (StatusCodes.BadMonitoredItemIdInvalid, null);
            }

            // update monitoring mode.
            MonitoringMode previousMode = monitoredItem.SetMonitoringMode(monitoringMode);
            bool enabled = previousMode == MonitoringMode.Disabled &&
                monitoringMode != MonitoringMode.Disabled;

            // the value read below is the immediate update after enabling, so the
            // sampling group does not take another one. Without a NodeState to read
            // it from, the group takes it. A raw provider is always asked for the value:
            // the NodeState it may keep in its handle is not what a client reads.
            enabled = enabled && handle?.Node != null && m_nodeManager is not NodeProviderNodeManager;
            if (enabled)
            {
                m_samplingGroupManager.MarkInitialValueQueued(monitoredItem);
            }

            m_samplingGroupManager.ModifyMonitoring(context.OperationContext!, monitoredItem);

            // need to provide an immediate update after enabling. For an item whose node
            // was deleted SetMonitoringMode already queued Bad_NodeIdUnknown, and the stale
            // node must not override it with a Good value.
            if (enabled &&
                !monitoredItem.IsDeleted &&
                (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.ExternalValueSource) == 0)
            {
                NodeState node = handle!.Node;
                var initialValue = new DataValue(
                    Variant.Null,
                    StatusCodes.BadWaitingForInitialData,
                    DateTimeUtc.MinValue,
                    DateTime.UtcNow);
                ReadValueId read = monitoredItem.GetReadValueId();
                (ServiceResult error, DataValue value) = await node.ReadAttributeAsync(
                    context,
                    monitoredItem.AttributeId,
                    monitoredItem.IndexRange,
                    read.DataEncoding,
                    initialValue,
                    cancellationToken).ConfigureAwait(false);
                initialValue = value;

                if (ServiceResult.IsBad(error))
                {
                    initialValue = initialValue
                        .WithWrappedValue(default)
                        .WithStatus(error.StatusCode);
                }
                using OperationContext operation = MonitoredReadAuthorization.CreateContext(monitoredItem);
                ServerSystemContext subscriber = context.Copy(operation);
                ServiceResult authorization = await m_nodeManager.ValidateRolePermissionsAsync(
                    operation, node.NodeId, MonitoredReadAuthorization.PermissionFor(monitoredItem.AttributeId),
                    cancellationToken).ConfigureAwait(false);
                if (!ServiceResult.IsBad(authorization))
                {
                    authorization = await MonitoredReadAuthorization.ValidateAsync(
                        m_nodeManager, node, subscriber, monitoredItem.AttributeId, cancellationToken)
                        .ConfigureAwait(false);
                }
                initialValue = ServiceResult.IsBad(authorization)
                    ? DataValue.FromStatusCode(authorization.StatusCode)
                    : await MonitoredReadAuthorization.RestrictUserWriteMaskAsync(
                        m_nodeManager, operation, node.NodeId, monitoredItem.AttributeId, initialValue,
                        cancellationToken).ConfigureAwait(false);

                if (MonitoredItemFastPath.TryGetNative(monitoredItem, out DataChangeMonitoredItem? concreteItem) &&
                    context.OperationContext is OperationContext operationContext)
                {
                    concreteItem.QueueValueIfCurrent(operationContext, initialValue, null);
                }
                else
                {
                    monitoredItem.QueueValue(initialValue, null);
                }
            }

            return (StatusCodes.Good, previousMode);
        }

        /// <inheritdoc/>
        public bool RestoreMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            ServerSystemContext context,
            NodeHandle handle,
            IStoredMonitoredItem storedMonitoredItem,
            IUserIdentity savedOwnerIdentity,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache,
            out ISampledDataChangeMonitoredItem monitoredItem)
        {
            if (MonitoredItems.ContainsKey(storedMonitoredItem.Id))
            {
                monitoredItem = null!;
                return false;
            }

            NodeManagerGeneration sourceGeneration = NodeManagerEventSources.GetSourceGeneration(
                server, m_nodeManager, context.OperationContext);
            ISampledDataChangeMonitoredItem restoredItem = m_samplingGroupManager.RestoreMonitoredItem(
                handle,
                storedMonitoredItem,
                savedOwnerIdentity);
            bool monitoringStopped = false;
            bool changesApplied = false;
            bool disposed = false;
            try
            {
                IMonitoredItemGenerationBinding binding = MonitoredItemBinding.Get(restoredItem);
                bool bound = binding.TryBindSource(
                    binding.SourceRevision, m_nodeManager, handle, sourceGeneration, out _);
                if (!bound)
                {
                    throw new InvalidOperationException("The restored source changed before native registration.");
                }

                if (MonitoredItems.TryAdd(restoredItem.Id, restoredItem))
                {
                    monitoredItem = restoredItem;
                    return true;
                }
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                CleanupOrRetain(failure);
                throw;
            }

            CleanupOrRetain(null);
            monitoredItem = null!;
            return false;

            void CleanupOrRetain(Exception? failure)
            {
                try
                {
                    CompleteCleanup();
                }
                catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                {
                    long sourceRevision = MonitoredItemBinding.TryGet(restoredItem, out IMonitoredItemGenerationBinding? itemBinding)
                        ? itemBinding.SourceRevision
                        : 0;
                    sourceGeneration.RetainSourceRelease(restoredItem, sourceRevision, _ =>
                    {
                        CompleteCleanup();
                        return default;
                    });
                    if (failure is not null)
                    {
                        throw new AggregateException(
                            "Restoring the monitored item and cleaning up its sampling both failed.",
                            failure,
                            cleanupFailure);
                    }
                    throw;
                }
            }

            void CompleteCleanup()
            {
                if (!monitoringStopped)
                {
                    m_samplingGroupManager.StopMonitoring(restoredItem);
                    monitoringStopped = true;
                }
                if (!changesApplied)
                {
                    m_samplingGroupManager.ApplyChanges();
                    changesApplied = true;
                }
                if (!disposed)
                {
                    restoredItem.Dispose();
                    disposed = true;
                }
            }
        }

        /// <summary>
        /// Starts to sample a registered item that was not sampled so far. The caller applies the change.
        /// </summary>
        /// <param name="context">The operation context.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        /// <param name="initialValueQueued">
        /// Whether the item has taken its first value. It is sampled at once otherwise.
        /// </param>
        /// <param name="savedOwnerIdentity">Owner identity for sessionless groups.</param>
        internal void ContinueSampling(
            OperationContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            bool initialValueQueued,
            IUserIdentity savedOwnerIdentity)
        {
            m_samplingGroupManager.StopMonitoring(monitoredItem);
            StartSampling(context, monitoredItem, initialValueQueued, savedOwnerIdentity);
        }

        /// <inheritdoc/>
        public (MonitoredNode2?, ServiceResult) SubscribeToEvents(
            ServerSystemContext context,
            NodeState source,
            IEventMonitoredItem monitoredItem,
            bool unsubscribe)
        {
            MonitoredNode2? monitoredNode;
            if (MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? registeredItem) &&
                !ReferenceEquals(registeredItem, monitoredItem))
            {
                return (null, StatusCodes.BadMonitoredItemIdInvalid);
            }
            // handle unsubscribe.
            if (unsubscribe)
            {
                // check for existing monitored node.
                if (!MonitoredNodes.TryGetValue(source.NodeId, out monitoredNode))
                {
                    return (null, StatusCodes.BadNodeIdUnknown);
                }

                if (monitoredNode.TryGetEventItem(
                    monitoredItem.Id, out IEventMonitoredItem? registeredEvent) &&
                    !ReferenceEquals(registeredEvent, monitoredItem))
                {
                    return (monitoredNode, StatusCodes.BadMonitoredItemIdInvalid);
                }
                monitoredNode.Remove(monitoredItem);

                // an all-events item can stay linked to other root notifiers; any
                // other event item is only linked to its own node.
                if (!monitoredItem.MonitoringAllEvents ||
                    !IsEventMonitoredItemLinked(monitoredItem.Id))
                {
                    ((ICollection<KeyValuePair<uint, IMonitoredItem>>)MonitoredItems).Remove(
                        new KeyValuePair<uint, IMonitoredItem>(monitoredItem.Id, monitoredItem));
                }

                // check if node is no longer being monitored.
                if (!monitoredNode.HasMonitoredItems)
                {
                    MonitoredNodes.Remove(source.NodeId);
                    monitoredNode.Dispose();
                }

                return (monitoredNode, ServiceResult.Good);
            }

            // only objects or views can be subscribed to.
            if (source is not BaseObjectState instance ||
                (instance.EventNotifier & EventNotifiers.SubscribeToEvents) == 0)
            {
                if (source is not ViewState view ||
                    (view.EventNotifier & EventNotifiers.SubscribeToEvents) == 0)
                {
                    return (null, StatusCodes.BadNotSupported);
                }
            }

            // check for existing monitored node.
            if (!MonitoredNodes.TryGetValue(source.NodeId, out monitoredNode))
            {
                MonitoredNodes[source.NodeId]
                    = monitoredNode = new MonitoredNode2(m_nodeManager, m_server, source,
                        IsMultiConsumerNode(source.NodeId));
            }

            bool linked = monitoredNode.TryGetEventItem(
                monitoredItem.Id, out IEventMonitoredItem? existingEvent);
            if (linked && !ReferenceEquals(existingEvent, monitoredItem))
            {
                return (monitoredNode, StatusCodes.BadMonitoredItemIdInvalid);
            }

            // this links the node to specified monitored item and ensures all events
            // reported by the node are added to the monitored item's queue.
            monitoredNode.Add(monitoredItem);
            if (!MonitoredItems.TryAdd(monitoredItem.Id, monitoredItem) &&
                (!MonitoredItems.TryGetValue(monitoredItem.Id, out registeredItem) ||
                    !ReferenceEquals(registeredItem, monitoredItem)))
            {
                if (!linked)
                {
                    monitoredNode.Remove(monitoredItem);
                    if (!monitoredNode.HasMonitoredItems)
                    {
                        MonitoredNodes.Remove(source.NodeId);
                        monitoredNode.Dispose();
                    }
                }
                return (null, StatusCodes.BadMonitoredItemIdInvalid);
            }

            return (monitoredNode, ServiceResult.Good);
        }

        /// <inheritdoc/>
        (ServiceResult Result, bool Changed) IMonitoredItemSourceManager.ReleaseSource(
            ServerSystemContext context,
            IMonitoredItem monitoredItem,
            long sourceRevision,
            Action<ISystemContext, NodeHandle> removeNodeFromComponentCache)
        {
            if (!MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                return (StatusCodes.BadNotSupported, false);
            }
            if (binding.SourceRevision != sourceRevision)
            {
                return (ServiceResult.Good, false);
            }
            return RemoveRegistration(
                monitoredItem, monitoredItem.DataChangeItem, monitoredItem.NodeId, sourceRelease: true, sourceRevision);
        }

        /// <summary>
        /// Removes exact native ownership for both client deletion and generation source release.
        /// </summary>
        /// <param name="monitoredItem">The item to remove.</param>
        /// <param name="dataItem">The sampled view of a data change item; null for an event item.</param>
        /// <param name="sourceId">The source node.</param>
        /// <param name="sourceRelease">Whether a generation source release removes the item.</param>
        /// <param name="sourceRevision">The source incarnation a release clears.</param>
        private (ServiceResult Result, bool Changed) RemoveRegistration(
            IMonitoredItem monitoredItem,
            ISampledDataChangeMonitoredItem? dataItem,
            NodeId sourceId,
            bool sourceRelease,
            long sourceRevision = 0)
        {
            if (!MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? existing))
            {
                return sourceRelease && MonitoredItemBinding.IsDetached(monitoredItem)
                    ? (ServiceResult.Good, false)
                    : (StatusCodes.BadMonitoredItemIdInvalid, false);
            }

            if (!ReferenceEquals(existing, monitoredItem))
            {
                return (StatusCodes.BadMonitoredItemIdInvalid, false);
            }

            bool isEvent = (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) != 0;
            if (isEvent)
            {
                if (!MonitoredNodes.TryGetValue(
                    sourceId,
                    out MonitoredNode2? monitoredNode) ||
                    !monitoredNode.TryGetEventItem(
                        monitoredItem.Id,
                        out IEventMonitoredItem? eventItem) ||
                    !ReferenceEquals(eventItem, monitoredItem))
                {
                    return (StatusCodes.BadInvalidState, false);
                }

                monitoredNode.Remove(eventItem);
                if (!monitoredNode.HasMonitoredItems)
                {
                    MonitoredNodes.Remove(sourceId);
                    monitoredNode.Dispose();
                }
            }
            else
            {
                ISampledDataChangeMonitoredItem sampled = dataItem!;
                m_samplingGroupManager.StopMonitoring(sampled);
                if (sourceRelease)
                {
                    // The caller's manager gate preserves the verified native entry until removal below.
                    try
                    {
                        m_samplingGroupManager.ApplyChanges();
                    }
                    catch (Exception failure) when (failure is not OutOfMemoryException)
                    {
                        try
                        {
                            using var operation = new OperationContext(monitoredItem);
                            m_samplingGroupManager.StartMonitoringWithInitialValue(
                                operation, sampled, monitoredItem.EffectiveIdentity);
                            m_samplingGroupManager.ApplyChanges();
                        }
                        catch (Exception restorationFailure) when (restorationFailure is not OutOfMemoryException)
                        {
                            throw new AggregateException(
                                "Sampling source release and restoration both failed.", failure, restorationFailure);
                        }
                        throw;
                    }
                }
            }

            bool keepAllEventsOwner = !sourceRelease &&
                monitoredItem.EventItem is { MonitoringAllEvents: true } &&
                IsEventMonitoredItemLinked(monitoredItem.Id);
            if (!keepAllEventsOwner &&
                !((ICollection<KeyValuePair<uint, IMonitoredItem>>)MonitoredItems).Remove(
                    new KeyValuePair<uint, IMonitoredItem>(monitoredItem.Id, monitoredItem)))
            {
                return (StatusCodes.BadInvalidState, false);
            }

            if (sourceRelease)
            {
                // A newer source may already own the item; its incarnation must survive this native release.
                MonitoredItemBinding.Get(monitoredItem).TryClearSource(sourceRevision);
            }
            return (ServiceResult.Good, true);
        }

        /// <inheritdoc/>
        (ServiceResult Result, bool Changed) IMonitoredItemSourceManager.AdoptSource(
            ServerSystemContext context,
            NodeHandle handle,
            IMonitoredItem monitoredItem,
            Func<ISystemContext, NodeHandle, NodeState, NodeState> addNodeToComponentCache,
            Action<ISystemContext, NodeHandle> removeNodeFromComponentCache,
            long sourceRevision,
            MonitoredItemAdoption? adoption)
        {
            if (!MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? binding))
            {
                return (StatusCodes.BadNotSupported, false);
            }
            long expectedRevision = sourceRevision;

            if (MonitoredItems.TryGetValue(monitoredItem.Id, out IMonitoredItem? existing))
            {
                if (!ReferenceEquals(existing, monitoredItem))
                {
                    return (StatusCodes.BadMonitoredItemIdInvalid, false);
                }

                return binding.IsSourceUnavailable
                    ? (StatusCodes.BadInvalidState, false)
                    : (ServiceResult.Good, false);
            }
            if (binding.SourceRevision != expectedRevision)
            {
                return (StatusCodes.BadInvalidState, false);
            }

            if (!binding.IsSourceUnavailable)
            {
                return (StatusCodes.BadInvalidState, false);
            }

            if (!MonitoredItems.TryAdd(monitoredItem.Id, monitoredItem))
            {
                return (StatusCodes.BadMonitoredItemIdInvalid, false);
            }

            bool isEvent = (monitoredItem.MonitoredItemType & MonitoredItemTypeMask.Events) != 0;
            MonitoredNode2? monitoredNode = null;
            bool monitoredNodeCreated = false;
            bool monitoredNodeLinked = false;
            bool monitoringStarted = false;
            bool attached = false;
            bool rollbackAttempted = false;
            bool sourceBound = false;
            bool initialValueQueued = false;
            long boundRevision = 0;
            try
            {
                if (!binding.TryBindSource(expectedRevision, m_nodeManager, handle, out boundRevision, adoption))
                {
                    return (StatusCodes.BadInvalidState, false);
                }
                sourceBound = true;
                if (adoption?.Bound is { } bound && monitoredItem.DataChangeItem != null)
                {
                    // the source queues the value the item continues with, so the group does not take
                    // an immediate sample.
                    initialValueQueued = bound();
                }
                if (isEvent)
                {
                    if (!MonitoredNodes.TryGetValue(handle.NodeId, out monitoredNode))
                    {
                        MonitoredNodes[handle.NodeId] = monitoredNode = new MonitoredNode2(
                            m_nodeManager,
                            m_server,
                            handle.Node,
                            IsMultiConsumerNode(handle.NodeId));
                        monitoredNodeCreated = true;
                    }
                    else
                    {
                        ServiceResult rebindResult = monitoredNode.Rebind(m_nodeManager, handle.Node);
                        if (ServiceResult.IsBad(rebindResult))
                        {
                            return (rebindResult, false);
                        }
                    }

                    handle.MonitoredNode = monitoredNode;
                    if (monitoredNode.TryGetEventItem(
                        monitoredItem.Id,
                        out IEventMonitoredItem? linkedEventItem))
                    {
                        return ReferenceEquals(linkedEventItem, monitoredItem)
                            ? (StatusCodes.BadInvalidState, false)
                            : (StatusCodes.BadMonitoredItemIdInvalid, false);
                    }

                    monitoredNode.Add(monitoredItem.EventItem!);
                    monitoredNodeLinked = true;
                }
                else
                {
                    // Either borrowed from the caller or created for the sampling group, which
                    // keeps using it, so it is not disposed here. It tracks no request.
#pragma warning disable CA2000
                    OperationContext operation = context.OperationContext ?? new OperationContext(monitoredItem);
#pragma warning restore CA2000
                    if (initialValueQueued)
                    {
                        m_samplingGroupManager.StartMonitoringWithInitialValue(
                            operation, monitoredItem.DataChangeItem!, monitoredItem.EffectiveIdentity);
                    }
                    else
                    {
                        m_samplingGroupManager.StartMonitoring(
                            operation, monitoredItem.DataChangeItem!, monitoredItem.EffectiveIdentity);
                    }
                    monitoringStarted = true;
                }

                if (!isEvent)
                {
                    m_samplingGroupManager.ApplyChanges();
                }
                attached = true;
                return (ServiceResult.Good, true);
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                rollbackAttempted = true;
                try
                {
                    RollbackRegistration();
                }
                catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException)
                {
                    throw new AggregateException(failure, cleanupFailure);
                }
                throw;
            }
            finally
            {
                if (!attached)
                {
                    adoption?.Generation = null;
                    if (!rollbackAttempted)
                    {
                        RollbackRegistration();
                    }
                }
            }

            void RollbackRegistration()
            {
                try
                {
                    if (monitoringStarted)
                    {
                        m_samplingGroupManager.StopMonitoring(monitoredItem.DataChangeItem!);
                        m_samplingGroupManager.ApplyChanges();
                    }
                }
                finally
                {
                    if (monitoredNodeLinked)
                    {
                        monitoredNode!.Remove(monitoredItem.EventItem!);
                    }

                    MonitoredItems.TryRemove(monitoredItem.Id, out _);
                    if (sourceBound)
                    {
                        binding.TryClearSource(boundRevision);
                    }

                    if (monitoredNodeCreated)
                    {
                        MonitoredNodes.Remove(handle.NodeId);
                        monitoredNode?.Dispose();
                    }
                }
            }
        }

        private bool IsEventMonitoredItemLinked(uint monitoredItemId)
        {
            foreach (MonitoredNode2 monitoredNode in MonitoredNodes.Values)
            {
                if (monitoredNode.ContainsEventItem(monitoredItemId))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsMultiConsumerNode(NodeId nodeId)
        {
            return m_nodeManager.IsMultipleEventConsumerNode(nodeId);
        }

        private readonly IAsyncNodeManager m_nodeManager;
        private readonly IServerInternal m_server;
        private readonly SamplingGroupManager m_samplingGroupManager;
    }
}
