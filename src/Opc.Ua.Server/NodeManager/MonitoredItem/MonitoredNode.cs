// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Stores the current set of MonitoredItems for a Node.
    /// </summary>
    /// <remarks>
    /// An instance of this object is created the first time a MonitoredItem is
    /// created for any attribute of a Node. The object is deleted when the last
    /// MonitoredItem is deleted.
    /// </remarks>
    public class MonitoredNode2 : IDisposable, IAsyncDisposable
    {
        /// <summary>
        /// Bounds retained enqueue-time values, including large structures and subscriber-specific copies,
        /// by applying asynchronous producer backpressure before thousands of snapshots accumulate.
        /// </summary>
        private const int k_defaultChannelCapacity = 2;

        /// <summary>
        /// While no notification waits in the channel, the consumer queues an event on its
        /// own for up to a thousandth of a second before it queues the remaining items in
        /// parallel.
        /// </summary>
        private const long k_parallelEventDeliveryBudgetDivisor = 1000;

        /// <summary>
        /// The fewest items queued in one range when an event is queued in parallel, so a
        /// range is worth waking a pool thread for.
        /// </summary>
        private const int k_minItemsPerEventDeliveryRange = 32;

        /// <summary>
        /// The most events the consumer queues in parallel at once when it is behind: the
        /// event it took and the events waiting behind it for the same items.
        /// </summary>
        private const int k_maxEventsPerBatch = 4;

        /// <summary>
        /// Initializes a new instance of the <see cref="MonitoredNode2"/> class.
        /// </summary>
        /// <param name="nodeManager">The node manager.</param>
        /// <param name="server">The server.</param>
        /// <param name="node">The node.</param>
        /// <param name="enableMultipleEventConsumers">
        /// When <c>true</c>, delivers each event concurrently to independent
        /// monitored items while preserving event order. The Server node
        /// (<see cref="ObjectIds.Server"/>) always opts in automatically.
        /// </param>
        public MonitoredNode2(
            IAsyncNodeManager nodeManager,
            IServerInternal server,
            NodeState node,
            bool enableMultipleEventConsumers = false)
            : this(nodeManager, server, node, enableMultipleEventConsumers, timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="MonitoredNode2"/> class
        /// with an explicit <see cref="TimeProvider"/>.
        /// </summary>
        /// <param name="nodeManager">The node manager.</param>
        /// <param name="server">The server.</param>
        /// <param name="node">The node.</param>
        /// <param name="enableMultipleEventConsumers">
        /// When <c>true</c>, delivers each event concurrently to independent
        /// monitored items while preserving event order.
        /// </param>
        /// <param name="timeProvider">
        /// Optional <see cref="TimeProvider"/> used for the operation-context
        /// cache lifetime and for wall-clock <c>SourceTimestamp</c> /
        /// <c>ServerTimestamp</c> values produced inside this node. When
        /// <c>null</c>, the time provider exposed by the server (via
        /// <see cref="ITimeProviderProvider"/>) is used, falling back to
        /// <see cref="TimeProvider.System"/>.
        /// </param>
        public MonitoredNode2(
            IAsyncNodeManager nodeManager,
            IServerInternal server,
            NodeState node,
            bool enableMultipleEventConsumers,
            TimeProvider? timeProvider)
        {
            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_metrics = NodeManagerMetrics.Of(server);
            m_nodeManager = nodeManager ?? throw new ArgumentNullException(nameof(nodeManager));
            m_nodeBinding = new NodeBinding(node ?? throw new ArgumentNullException(nameof(node)));
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
            m_logger = server.Telemetry is { } telemetry
                ? s_loggers.GetValue(
                    telemetry.GetLoggerFactory(),
                    static factory => factory.CreateLogger<MonitoredNode2>())
                : null;
            m_parallelEventDeliveryBudget = m_timeProvider.TimestampFrequency / k_parallelEventDeliveryBudgetDivisor;
            m_useMultipleConsumers = enableMultipleEventConsumers || node.NodeId == ObjectIds.Server;
            m_channel = Channel.CreateBounded<INodeNotification>(new BoundedChannelOptions(k_defaultChannelCapacity)
            {
                // One loop dequeues notifications in order. Parallel delivery fans out within
                // an event and completes before the next event can reach the same monitored item.
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });
        }

        /// <summary>
        /// The writer of the notification channel. Starts the consumer loop with the first
        /// notification: most monitored nodes of a short-lived item never report one, and a
        /// loop per node made every create and delete pay a thread-pool task.
        /// </summary>
        private ChannelWriter<INodeNotification> NotificationWriter
        {
            get
            {
                if (Volatile.Read(ref m_consumer) == null)
                {
                    StartConsumer();
                }
                return m_channel.Writer;
            }
        }

        /// <summary>
        /// The consumer loop, or a completed task when it never started.
        /// </summary>
        private Task ConsumerTask => Volatile.Read(ref m_consumer)?.Task ?? Task.CompletedTask;

        /// <summary>
        /// Starts the consumer loop unless it runs already or the node stopped accepting
        /// notifications, which completes the channel first so a late writer fails.
        /// </summary>
        private void StartConsumer()
        {
            lock (m_consumerLock)
            {
                if (m_consumer != null || m_consumerStopped)
                {
                    return;
                }
                var cts = new CancellationTokenSource();
                Volatile.Write(ref m_consumer, new ConsumerLoop(
                    Task.Run(() => ProcessChannelAsync(cts.Token)),
                    cts));
            }
        }

        /// <summary>
        /// Stops starting the consumer loop and returns it, if it started. Callers complete
        /// the channel first, so a writer that has not started the loop fails instead.
        /// </summary>
        private ConsumerLoop? StopConsumer()
        {
            lock (m_consumerLock)
            {
                m_consumerStopped = true;
                return m_consumer;
            }
        }

        /// <summary>
        /// The consumer loop of the notification channel and its cancellation, which the
        /// loop's completion disposes.
        /// </summary>
        private sealed class ConsumerLoop
        {
            public ConsumerLoop(Task task, CancellationTokenSource cancellation)
            {
                Task = task;
                Cancellation = cancellation;
            }

            /// <summary>The loop.</summary>
            public Task Task { get; }

            /// <summary>Cancels the loop.</summary>
            public CancellationTokenSource Cancellation { get; }
        }

        /// <summary>
        /// Gets or sets the NodeManager which the MonitoredNode belongs to.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Disposal has been transferred to the retired generation and the new manager differs from its owner.
        /// </exception>
        /// <exception cref="ArgumentNullException">The assigned node manager is null.</exception>
        public IAsyncNodeManager NodeManager
        {
            get => m_nodeManager;
            set
            {
                if (value is null)
                {
                    throw new ArgumentNullException(nameof(value));
                }
                lock (m_rebindLock)
                {
                    if (m_retirementOwner is not null)
                    {
                        if (ReferenceEquals(m_nodeManager, value))
                        {
                            return;
                        }
                        throw new InvalidOperationException(
                            "A monitored node whose disposal was transferred cannot be rebound.");
                    }
                    m_nodeManager = value;
                    Volatile.Write(ref m_generation, null);
                    RenewNodeBinding();
                }
            }
        }

        /// <summary>
        /// Gets the non-owning identity of the generation currently bound to this monitored node.
        /// </summary>
        internal NodeManagerGenerationReference? Generation
        {
            get
            {
                NodeManagerGenerationReference? reference = Volatile.Read(ref m_generation);
                if (reference is not null)
                {
                    return reference;
                }
                lock (m_rebindLock)
                {
                    if (m_generation is not null)
                    {
                        return m_generation;
                    }
                    NodeManagerGeneration? generation;
                    if (m_server.TryGetSourceGenerationRouting() is { } sourceRouting)
                    {
                        var staging = m_server as ChangePreparer.StagingServer;
                        generation = staging?.GetForwardedSource(m_nodeManager);
                        if (generation is null &&
                            ((staging is { IsStaging: true } or { IsDetached: true } &&
                                m_nodeManager is AsyncCustomNodeManager raw && ReferenceEquals(raw.Server, staging)) ||
                                (!sourceRouting.EventSources.TryGetSourceGeneration(m_nodeManager, out generation) &&
                                    !sourceRouting.EventSources.TryGetLegacySourceGeneration(m_nodeManager, out generation))))
                        {
                            return null;
                        }
                    }
                    else if (m_server.TryGetNodeManager() is null)
                    {
                        return null;
                    }
                    else
                    {
                        generation = NodeManagerGenerationRegistry.Of(m_server).GetOrCreate(m_nodeManager);
                    }
                    reference = generation!.Reference;
                    Volatile.Write(ref m_generation, reference);
                    return reference;
                }
            }
        }

        /// <summary>
        /// Gets or sets the Node being monitored.
        /// </summary>
        /// <remarks>
        /// Assigning the property does not move callbacks from the previous node.
        /// </remarks>
        public NodeState Node
        {
            get => CaptureNodeBinding().Node;
            set => Interlocked.Exchange(ref m_nodeBinding, new NodeBinding(value));
        }

        /// <summary>
        /// Captures the current node-binding identity.
        /// </summary>
        internal NodeBinding CaptureNodeBinding()
        {
            return Volatile.Read(ref m_nodeBinding);
        }

        /// <summary>
        /// Gets the current list of data change MonitoredItems.
        /// </summary>
        /// <remarks>
        /// Whoever holds the dictionary can change it without <see cref="Add(ISampledDataChangeMonitoredItem)"/>
        /// or <see cref="Remove(ISampledDataChangeMonitoredItem)"/>, so after the first access every change copies
        /// the items instead of sharing the cached array.
        /// </remarks>
        public ConcurrentDictionary<uint, ISampledDataChangeMonitoredItem> DataChangeMonitoredItems
        {
            get
            {
                if (!Volatile.Read(ref m_dataChangeItemsExposed))
                {
                    // Under the rebuild lock, so a rebuild in progress cannot publish the cache again
                    // and keep items alive that are removed through the dictionary.
                    lock (m_rebindLock)
                    {
                        Volatile.Write(ref m_dataChangeItemsExposed, true);
                        m_dataChangeItems = null;
                    }
                }
                return m_dataChangeMonitoredItems;
            }
        }

        /// <summary>
        /// Gets a data change item without exposing the dictionary.
        /// </summary>
        internal bool TryGetDataChangeItem(uint id, [NotNullWhen(true)] out ISampledDataChangeMonitoredItem? item)
        {
            return m_dataChangeMonitoredItems.TryGetValue(id, out item);
        }

        /// <summary>
        /// Gets the current list of event MonitoredItems.
        /// </summary>
        /// <remarks>
        /// Whoever holds the dictionary can change it without <see cref="Add(IEventMonitoredItem)"/>
        /// or <see cref="Remove(IEventMonitoredItem)"/>, so after the first access every event copies
        /// the items instead of sharing the cached array.
        /// </remarks>
        public ConcurrentDictionary<uint, IEventMonitoredItem> EventMonitoredItems
        {
            get
            {
                if (!Volatile.Read(ref m_eventItemsExposed))
                {
                    // Under the rebuild lock, so a rebuild in progress cannot publish the cache again
                    // and keep items alive that are removed through the dictionary.
                    lock (m_rebindLock)
                    {
                        Volatile.Write(ref m_eventItemsExposed, true);
                        m_eventItems = null;
                    }
                }
                return m_eventMonitoredItems;
            }
        }

        /// <summary>
        /// Gets an event item without exposing the dictionary.
        /// </summary>
        internal bool TryGetEventItem(uint id, [NotNullWhen(true)] out IEventMonitoredItem? item)
        {
            return m_eventMonitoredItems.TryGetValue(id, out item);
        }

        /// <summary>
        /// Whether an event item with the id is linked, without exposing the dictionary.
        /// </summary>
        internal bool ContainsEventItem(uint id)
        {
            return m_eventMonitoredItems.ContainsKey(id);
        }

        /// <summary>
        /// Unlinks the event item with the id without exposing the dictionary. Unlike
        /// <see cref="Remove(IEventMonitoredItem)"/> it keeps the node's event handler.
        /// </summary>
        internal void RemoveEventItem(uint id)
        {
            lock (m_rebindLock)
            {
                if (m_eventMonitoredItems.TryRemove(id, out _))
                {
                    m_eventItems = null;
                }
            }
        }

        /// <summary>
        /// Gets a value indicating whether this instance has monitored items.
        /// </summary>
        /// <value>
        /// 	<c>true</c> if this instance has monitored items; otherwise, <c>false</c>.
        /// </value>
        public bool HasMonitoredItems
        {
            get
            {
                if (m_dataChangeMonitoredItems != null && !m_dataChangeMonitoredItems.IsEmpty)
                {
                    return true;
                }

                if (m_eventMonitoredItems != null && !m_eventMonitoredItems.IsEmpty)
                {
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Adds the specified data change monitored item.
        /// </summary>
        /// <param name="datachangeItem">The monitored item.</param>
        /// <exception cref="ObjectDisposedException">The monitored node has been disposed.</exception>
        public void Add(ISampledDataChangeMonitoredItem datachangeItem)
        {
            lock (m_rebindLock)
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(nameof(MonitoredNode2));
                }
                m_dataChangeMonitoredItems.TryAdd(datachangeItem.Id, datachangeItem);
                m_dataChangeItems = null;

                Node.OnStateChangedAsync = OnMonitoredNodeChangedAsync;
            }
        }

        /// <summary>
        /// Removes the specified data change monitored item.
        /// </summary>
        /// <param name="datachangeItem">The monitored item.</param>
        public void Remove(ISampledDataChangeMonitoredItem datachangeItem)
        {
            lock (m_rebindLock)
            {
                if (m_dataChangeMonitoredItems.TryRemove(datachangeItem.Id, out _))
                {
                    m_dataChangeItems = null;
                    Interlocked.Increment(ref m_permissionGeneration);
                    m_permissionCache.TryRemove(datachangeItem.Id, out _);
                }

                if (m_dataChangeMonitoredItems.IsEmpty)
                {
                    Node.OnStateChangedAsync = null;
                }
            }
        }

        /// <summary>
        /// Admits a subscriber-specific force-resample onto the monitored node's consumer.
        /// </summary>
        /// <param name="source">The exact source node whose semantics changed.</param>
        /// <param name="item">The monitored item that must be resampled.</param>
        /// <returns><c>true</c> when the current lifecycle owns and queued the request.</returns>
        public bool TryQueueSemanticResample(NodeState source, ISampledDataChangeMonitoredItem item)
        {
            if (source == null || item == null)
            {
                return false;
            }

            lock (m_rebindLock)
            {
                if (m_disposed ||
                    m_draining ||
                    !ReferenceEquals(source, Node) ||
                    !m_dataChangeMonitoredItems.TryGetValue(item.Id, out ISampledDataChangeMonitoredItem? current) ||
                    !ReferenceEquals(current, item))
                {
                    return false;
                }

                item.SetSemanticsChanged();
                LazyInitializer.EnsureInitialized(ref m_pendingSemanticResamples).Enqueue(new SemanticResample(
                    GetSubscriberContextTemplate(),
                    source,
                    item));
                // The request is retained independently of the bounded notification channel.
                // If the channel is full, its consumer drains the pending request after older
                // notifications, so synchronous admission cannot silently lose a resample.
                _ = NotificationWriter.TryWrite(new SemanticResampleSignal(GetSubscriberContextTemplate()));
                return true;
            }
        }

        /// <summary>
        /// Adds the specified event monitored item.
        /// </summary>
        /// <param name="eventItem">The monitored item.</param>
        /// <exception cref="ObjectDisposedException">The monitored node has been disposed.</exception>
        public void Add(IEventMonitoredItem eventItem)
        {
            lock (m_rebindLock)
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(nameof(MonitoredNode2));
                }
                m_eventMonitoredItems.TryAdd(eventItem.Id, eventItem);
                m_eventItems = null;

                Node.OnReportEventAsync = OnReportEventAsync;
            }
        }

        /// <summary>
        /// Removes the specified event monitored item.
        /// </summary>
        /// <param name="eventItem">The monitored item.</param>
        public void Remove(IEventMonitoredItem eventItem)
        {
            lock (m_rebindLock)
            {
                if (m_eventMonitoredItems.TryRemove(eventItem.Id, out _))
                {
                    m_eventItems = null;
                }
                Interlocked.Increment(ref m_permissionGeneration);
                DropEventPermissionCacheEntries(eventItem.Id);

                if (m_eventMonitoredItems.IsEmpty)
                {
                    Node.OnReportEventAsync = null;
                }
            }
        }

        /// <summary>
        /// Rebinds the monitored node to a replacement NodeState and node manager.
        /// </summary>
        internal ServiceResult Rebind(IAsyncNodeManager nodeManager, NodeState node)
        {
            if (nodeManager == null)
            {
                return StatusCodes.BadInvalidArgument;
            }

            if (node == null)
            {
                return StatusCodes.BadNodeIdInvalid;
            }

            lock (m_rebindLock)
            {
                if (node.NodeId != Node.NodeId)
                {
                    return StatusCodes.BadNodeIdInvalid;
                }
                if (m_disposed)
                {
                    return StatusCodes.BadInvalidState;
                }

                if (!ReferenceEquals(Node, node))
                {
                    if (Node.OnStateChangedAsync == OnMonitoredNodeChangedAsync)
                    {
                        Node.OnStateChangedAsync = null;
                    }

                    if (Node.OnReportEventAsync == OnReportEventAsync)
                    {
                        Node.OnReportEventAsync = null;
                    }
                }

                NodeManager = nodeManager;
                Node = node;
                InvalidatePermissionCaches();

                if (!m_dataChangeMonitoredItems.IsEmpty)
                {
                    Node.OnStateChangedAsync = OnMonitoredNodeChangedAsync;
                }

                if (!m_eventMonitoredItems.IsEmpty)
                {
                    Node.OnReportEventAsync = OnReportEventAsync;
                }

                return ServiceResult.Good;
            }
        }

        /// <summary>
        /// Called asynchronously when a Node produces an event. Clones the event state and enqueues
        /// it for the consumer, awaiting the (bounded) channel so back-pressure is preserved without
        /// blocking a thread.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="node">The affected node.</param>
        /// <param name="e">The event.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public async ValueTask OnReportEventAsync(
            ISystemContext context,
            NodeState node,
            IFilterTarget e,
            CancellationToken cancellationToken = default)
        {
            if (m_disposed)
            {
                return;
            }
            NodeManagerEventSources.SourceEmissionAdmission? emission = null;
            try
            {
                if (!NodeManagerEventSources.TryCaptureSourceEmission(
                    m_server,
                    NodeManager,
                    out emission,
                    Generation,
                    isGlobalServerEventSink: Node.NodeId == ObjectIds.Server,
                    context: context))
                {
                    return;
                }
                IFilterTarget eventTarget = e;
                m_server.TryGetEventManager()?.AdmitEvent(context, e);
                // Build snapshot so the original event state is preserved when the consumer processes it.
                if (e is NodeState eventState)
                {
                    eventTarget = (IFilterTarget)eventState.Clone();
                    m_server.TryGetEventManager()?.TransferEventIdentity(context, e, eventTarget);
                }

                var notification = new EventSnapshot
                {
                    Context = context,
                    EventTargetSnapshot = eventTarget,
                    MonitoredItems = GetEventItems(),
                    SourceEmission = emission
                };
                await NotificationWriter.WriteAsync(notification, cancellationToken).ConfigureAwait(false);
                emission = null;
            }
            catch (ChannelClosedException)
            {
                // The channel was completed during shutdown/disposal.
            }
            finally
            {
                emission?.Dispose();
            }
        }

        /// <summary>
        /// Called asynchronously when the state of a Node changes. Reads each monitored attribute at
        /// enqueue time - through the async entry point, so a genuinely asynchronous read handler is
        /// honored - and enqueues the snapshot, awaiting the bounded channel for back-pressure. No
        /// thread is blocked.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="node">The affected node.</param>
        /// <param name="changes">The mask indicating what changes have occurred.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public ValueTask OnMonitoredNodeChangedAsync(
            ISystemContext context,
            NodeState node,
            NodeStateChangeMasks changes,
            CancellationToken cancellationToken = default)
        {
            return OnMonitoredNodeChangedCoreAsync(
                context, node, changes, hasReportedValue: false, default, cancellationToken);
        }

        /// <summary>
        /// Called when the value source of a monitored variable reports a new value
        /// (<see cref="MonitoredValue.ReportAsync"/>). The value is the snapshot of a Value
        /// change: it is checked, filtered and delivered like a change reported through
        /// <c>ClearChangeMasks</c>, without reading the source again.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="node">The variable.</param>
        /// <param name="value">The reported value.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        internal ValueTask OnValueReportedAsync(
            ISystemContext context,
            NodeState node,
            DataValue value,
            CancellationToken cancellationToken = default)
        {
            return OnMonitoredNodeChangedCoreAsync(
                context, node, NodeStateChangeMasks.Value, hasReportedValue: true, value, cancellationToken);
        }

        private async ValueTask OnMonitoredNodeChangedCoreAsync(
            ISystemContext context,
            NodeState node,
            NodeStateChangeMasks changes,
            bool hasReportedValue,
            DataValue reported,
            CancellationToken cancellationToken)
        {
            if (m_disposed)
            {
                return;
            }

            if ((changes & NodeStateChangeMasks.Deleted) != 0)
            {
                NodeManagerGenerationReference? reference;
                NodeBinding binding;
                KeyValuePair<uint, ISampledDataChangeMonitoredItem>[] dataChangeItems;
                KeyValuePair<uint, IEventMonitoredItem>[] eventItems;
                lock (m_rebindLock)
                {
                    binding = CaptureNodeBinding();
                    if (m_disposed || !ReferenceEquals(node, binding.Node))
                    {
                        return;
                    }
                    reference = Generation;
                    if (reference is null ||
                        !reference.TryGetGeneration(out NodeManagerGeneration? generation) ||
                        generation is null ||
                        generation.Gate.State != NodeManagerGenerationState.Live)
                    {
                        return;
                    }
                    dataChangeItems = m_dataChangeMonitoredItems.ToArray();
                    eventItems = m_eventMonitoredItems.ToArray();
                }
                foreach (KeyValuePair<uint, ISampledDataChangeMonitoredItem> entry in dataChangeItems)
                {
                    InvalidateDeletedSource(entry.Key, entry.Value, binding, reference, isEvent: false);
                }
                foreach (KeyValuePair<uint, IEventMonitoredItem> entry in eventItems)
                {
                    InvalidateDeletedSource(entry.Key, entry.Value, binding, reference, isEvent: true);
                }
                return;
            }

            if (m_dataChangeMonitoredItems == null || m_dataChangeMonitoredItems.IsEmpty)
            {
                return;
            }
            NodeManagerEventSources.SourceEmissionAdmission? emission = null;
            ValuePublication? publication = null;
            try
            {
                if (!NodeManagerEventSources.TryCaptureItemEmission(m_server, NodeManager, Generation, out emission))
                {
                    return;
                }
                DataChangeItemSet itemSet = GetDataChangeItemSet();
                KeyValuePair<uint, ISampledDataChangeMonitoredItem>[] monitoredItems = itemSet.Items;
                // Read each monitored attribute once, without any index range or data encoding;
                // each monitored item applies its own range/encoding in ProcessDataChangeSnapshotAsync.
                // The Value attribute has its own slot, so a value change allocates no lookup.
                bool hasValue = false;
                DataValue reportedValue = default;
                if (itemSet.ReadsValue && (changes & NodeStateChangeMasks.Value) != 0)
                {
                    if (hasReportedValue)
                    {
                        // a value the source pushed: the access checks of a read still apply.
                        ServiceResult? denied = (node as BaseVariableState)?.CheckValueReadable(context);
                        reportedValue = denied == null
                            ? ApplyReportMiddleware(context, node, reported)
                            : DataValue.FromStatusCode(denied.StatusCode);
                    }
                    else
                    {
                        reportedValue = await ReadSnapshotAttributeAsync(
                            context, node, Attributes.Value, cancellationToken).ConfigureAwait(false);
                    }
                    hasValue = true;
                }

                Dictionary<uint, DataValue>? attributeSnapshots = null;
                if (itemSet.NonValueAttributeIds.Length != 0 && (changes & NodeStateChangeMasks.NonValue) != 0)
                {
                    attributeSnapshots = new Dictionary<uint, DataValue>(itemSet.NonValueAttributeIds.Length);
                    foreach (uint attributeId in itemSet.NonValueAttributeIds)
                    {
                        attributeSnapshots[attributeId] = await ReadSnapshotAttributeAsync(
                            context, node, attributeId, cancellationToken).ConfigureAwait(false);
                    }
                }

                Dictionary<uint, (DataValue Value, ISession? Session, IUserIdentity? Identity)>?
                    subscriberValueSnapshots = null;
                if (hasValue &&
                    reportedValue.StatusCode == StatusCodes.BadUserAccessDenied &&
                    node is BaseVariableState variable &&
                    (variable.OnReadUserAccessLevel is not null ||
                        (NodeManager is AsyncCustomNodeManager custom &&
                            custom.HasValueReadAuthorization(variable))))
                {
                    ServerSystemContext serverContext = GetSubscriberContextTemplate();
                    foreach (KeyValuePair<uint, ISampledDataChangeMonitoredItem> kvp in monitoredItems)
                    {
                        if (kvp.Value.AttributeId != Attributes.Value ||
                            (kvp.Value.MonitoredItemType & MonitoredItemTypeMask.ExternalValueSource) != 0)
                        {
                            continue;
                        }
                        ServerSystemContext subscriberContext = GetSubscriberContext(serverContext, kvp.Value);
                        ServiceResult authorization = await MonitoredReadAuthorization.ValidateAsync(
                            NodeManager, node, subscriberContext, Attributes.Value, cancellationToken)
                            .ConfigureAwait(false);
                        if (ServiceResult.IsBad(authorization))
                        {
                            (subscriberValueSnapshots ??= [])[kvp.Key] = (
                                DataValue.FromStatusCode(authorization.StatusCode),
                                subscriberContext.OperationContext?.Session, subscriberContext.UserIdentity);
                            continue;
                        }
                        DataValue subscriberValue = reported;
                        if (hasReportedValue ||
                            ValuePublication.TryGetSourceValue(variable, context, out subscriberValue))
                        {
                            // An alarm evaluates this value: another read of the source could return a different
                            // one. The access check and the middleware decide for each subscriber.
                            if (variable.CheckValueReadable(subscriberContext) is { } subscriberDenied)
                            {
                                subscriberValue = DataValue.FromStatusCode(subscriberDenied.StatusCode);
                            }
                            else
                            {
                                if (!hasReportedValue)
                                {
                                    subscriberValue = SetServerTimestamp(subscriberValue);
                                }
                                variable.ApplyReadMiddleware(subscriberContext, Attributes.Value, ref subscriberValue);
                            }
                        }
                        else
                        {
                            (_, subscriberValue) = await node.ReadAttributeAsync(
                                subscriberContext,
                                Attributes.Value,
                                default,
                                QualifiedName.Null,
                                new DataValue(
                                    default,
                                    StatusCodes.Good,
                                    DateTime.MinValue,
                                    m_timeProvider.GetUtcNow().UtcDateTime),
                                cancellationToken).ConfigureAwait(false);
                        }
                        (subscriberValueSnapshots ??= [])[kvp.Key] = (
                            subscriberValue, subscriberContext.OperationContext?.Session, subscriberContext.UserIdentity);
                    }
                }

                DataChangeSnapshot notification = RentSnapshot();
                notification.Context = context;
                notification.NodeId = node.NodeId;
                notification.Changes = changes;
                notification.MonitoredItems = monitoredItems;
                notification.HasValueSnapshot = hasValue;
                notification.ValueSnapshot = reportedValue;
                notification.AttributeSnapshots = attributeSnapshots;
                notification.SubscriberValueSnapshots = subscriberValueSnapshots;
                notification.SourceEmission = emission;
                publication = hasValue ? ValuePublication.Hold(node) : null;
                notification.Publication = publication;
                await NotificationWriter.WriteAsync(notification, cancellationToken).ConfigureAwait(false);
                emission = null;
                publication = null;
            }
            catch (ChannelClosedException)
            {
                // The channel was completed during shutdown/disposal.
            }
            finally
            {
                emission?.Dispose();
                publication?.Release();
            }
        }

        /// <summary>
        /// Runs the read middleware of the node around a reported value, as around a read by the server. An alarm
        /// evaluates the same result: the middleware does not run again, unless it denied the value. Do not use it
        /// for a subscriber, which the middleware can deny the value the server got.
        /// </summary>
        private static DataValue ApplyReportMiddleware(ISystemContext context, NodeState node, DataValue reported)
        {
            if (ValuePublication.TryGetValue(node, null, out DataValue published) &&
                published.StatusCode != StatusCodes.BadUserAccessDenied)
            {
                return published;
            }
            node.ApplyReadMiddleware(context, Attributes.Value, ref reported);
            return reported;
        }

        /// <summary>
        /// Drops a notification that no monitored item gets any more.
        /// </summary>
        private static void Discard(INodeNotification notification)
        {
            notification.SourceEmission?.Dispose();
            (notification as DataChangeSnapshot)?.Publication?.Release();
        }

        /// <summary>
        /// Reads an attribute at enqueue time via the async entry point: ReadAttributeAsync honors an
        /// asynchronous value source when one is registered and otherwise
        /// completes synchronously. The value is therefore materialised for this change before it is
        /// enqueued (strict enqueue-time snapshot) without blocking.
        /// </summary>
        private async ValueTask<DataValue> ReadSnapshotAttributeAsync(
            ISystemContext context,
            NodeState node,
            uint attributeId,
            CancellationToken cancellationToken)
        {
            if (attributeId == Attributes.Value &&
                ValuePublication.TryGetValue(node, context, out DataValue published))
            {
                // An alarm evaluates this value: another read could return a different one.
                return SetServerTimestamp(published);
            }
            (_, DataValue value) = await node.ReadAttributeAsync(
                context,
                attributeId,
                default,
                QualifiedName.Null,
                new DataValue(
                    default,
                    StatusCodes.Good,
                    DateTime.MinValue,
                    m_timeProvider.GetUtcNow().UtcDateTime),
                cancellationToken).ConfigureAwait(false);
            return value;
        }

        private DataValue SetServerTimestamp(in DataValue value)
        {
            return new DataValue(
                value.WrappedValue,
                value.StatusCode,
                value.SourceTimestamp,
                m_timeProvider.GetUtcNow().UtcDateTime,
                value.SourcePicoseconds,
                value.ServerPicoseconds);
        }

        /// <summary>
        /// Waits for notifications already admitted to the report-by-exception consumer without stopping it.
        /// </summary>
        /// <remarks>
        /// Callers must quiesce producers first. This is a sampling fence, not evidence that any client has
        /// received a value. Cancellation releases the fence's completion even if its channel entry remains
        /// behind an uncooperative callback.
        /// </remarks>
        internal async ValueTask WaitForPendingNotificationsAsync(CancellationToken cancellationToken)
        {
            var fence = new NotificationFence(m_server.DefaultSystemContext);
            try
            {
                try
                {
                    await NotificationWriter.WriteAsync(fence, cancellationToken).ConfigureAwait(false);
                }
                catch (ChannelClosedException)
                {
                    await ConsumerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
                await Task.WhenAny(fence.Completion.Task, ConsumerTask)
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                fence.Completion.TrySetCanceled(cancellationToken);
            }
        }

        /// <summary>
        /// Consumer loop that processes notifications from the channel.
        /// </summary>
        private async Task ProcessChannelAsync(CancellationToken cancellationToken)
        {
            ChannelReader<INodeNotification> reader = m_channel.Reader;
            try
            {
                // Drains everything pending per wake-up. The wait takes no token so the channel reuses
                // one waiter instead of allocating one per wake-up; Dispose completes the writer before
                // it cancels, which ends the wait, and the drain checks the token per notification.
                while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    while (reader.TryRead(out INodeNotification? notification))
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            Discard(notification);
                            return;
                        }
                        if (!await ProcessNotificationAsync(notification, cancellationToken).ConfigureAwait(false))
                        {
                            return;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // shutdown
            }
            catch (Exception ex)
            {
                m_logger?.MonitoredNode2ConsumerTerminatedUnexpectedly(ex);
            }
        }

        /// <summary>
        /// Processes one notification taken from the channel.
        /// </summary>
        /// <returns><c>false</c> when the consumer was cancelled.</returns>
        private async ValueTask<bool> ProcessNotificationAsync(
            INodeNotification notification,
            CancellationToken cancellationToken)
        {
            try
            {
                if (notification is EventSnapshot eventSnapshot)
                {
                    EventSnapshot? next = eventSnapshot;
                    while (next is not null)
                    {
                        using var emission = next.SourceEmission;
                        next = await ProcessEventSnapshotAsync(next, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    using var emission = notification.SourceEmission;
                    if (notification is DataChangeSnapshot dataChangeSnapshot)
                    {
                        try
                        {
                            await ProcessDataChangeSnapshotAsync(dataChangeSnapshot, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            ValuePublication? publication = dataChangeSnapshot.Publication;
                            ReturnSnapshot(dataChangeSnapshot);
                            publication?.Release();
                        }
                    }
                    else if (notification is SemanticResample semanticResample)
                    {
                        await ProcessSemanticResampleAsync(semanticResample, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (notification is SemanticResampleSignal)
                    {
                    }
                    else if (notification is NotificationFence fence)
                    {
                        await ProcessPendingSemanticResamplesAsync(cancellationToken).ConfigureAwait(false);
                        fence.Completion.TrySetResult(true);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                m_logger?.MonitoredNode2ConsumerEncounteredAnErrorProcessing(ex);
            }

            if (!m_channel.Reader.TryPeek(out _))
            {
                try
                {
                    await ProcessPendingSemanticResamplesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    m_logger?.MonitoredNode2ConsumerEncounteredAnErrorProcessing(ex);
                }
            }
            return true;
        }

        /// <summary>
        /// Processes an <see cref="EventSnapshot"/> from the channel, together with the
        /// events that wait behind it for the same items when the consumer is behind.
        /// </summary>
        /// <returns>
        /// An event taken from the channel that goes to other items than the batch and is
        /// processed next, or <c>null</c>.
        /// </returns>
        private async Task<EventSnapshot?> ProcessEventSnapshotAsync(
            EventSnapshot snapshot,
            CancellationToken cancellationToken)
        {
            int count = CollectEventDeliveries(
                snapshot.EventTargetSnapshot,
                0,
                snapshot.MonitoredItems,
                snapshot.SourceEmission);
            int collected = count;
            int events = 0;
            EventSnapshot? different = null;
            List<NodeManagerEventSources.SourceEmissionAdmission?>? batchedEmissions = null;
            try
            {
                if (count == 0)
                {
                    return null;
                }

                m_eventBatch ??= new EventDelivery[k_maxEventsPerBatch];
                m_eventBatch[events++] = CreateEventDelivery(snapshot, 0, count);
                if (!m_useMultipleConsumers)
                {
                    DeferUnboundEventItems(1);
                    for (int ii = 0; ii < count; ii++)
                    {
                        await StartEventDelivery(m_eventBatch[0], ii, cancellationToken).ConfigureAwait(false);
                    }
                    return null;
                }

                // while no notification waits behind the event, the consumer keeps up on its
                // own and does not wake pool threads: it queues the event itself and splits
                // only what is left of an event that takes longer than the budget. When
                // notifications wait, the consumer is behind: it takes the events waiting for
                // the same items, too, and splits them at once, so that the pool threads are
                // woken once for a few events. Each item is in one range, which queues the
                // events of the batch to it in order, so the items are queued on several
                // threads while every item queues its events in order: the next batch is
                // taken from the channel only after all ranges completed.
                List<Task>? pending = null;
                int next = 0;
                if (m_parallelEventDeliveryBudget >= 0 && m_channel.Reader.Count == 0)
                {
                    DeferUnboundEventItems(1);
                    long start = m_timeProvider.GetTimestamp();
                    while (next < count)
                    {
                        StartEventDeliveries(m_eventBatch[0], next, next + 1, ref pending, cancellationToken);
                        next++;
                        if (cancellationToken.IsCancellationRequested ||
                            m_timeProvider.GetTimestamp() - start > m_parallelEventDeliveryBudget)
                        {
                            break;
                        }
                    }
                }
                else
                {
                    while (events < m_eventBatch.Length &&
                        m_channel.Reader.TryPeek(out INodeNotification? waiting) &&
                        waiting is EventSnapshot &&
                        m_channel.Reader.TryRead(out waiting))
                    {
                        var waitingEvent = (EventSnapshot)waiting;
                        int offset = events * count;
                        int waitingCount = CollectEventDeliveries(
                            waitingEvent.EventTargetSnapshot,
                            offset,
                            waitingEvent.MonitoredItems,
                            waitingEvent.SourceEmission);
                        collected = offset + waitingCount;
                        if (!HasSameItems(offset, waitingCount, count))
                        {
                            different = waitingEvent;
                            break;
                        }
                        if (!ReferenceEquals(
                            snapshot.SourceEmission?.Generation,
                            waitingEvent.SourceEmission?.Generation))
                        {
                            different = waitingEvent;
                            break;
                        }
                        (batchedEmissions ??= []).Add(waitingEvent.SourceEmission);
                        m_eventBatch[events++] = CreateEventDelivery(waitingEvent, offset, waitingCount);
                    }
                    DeferUnboundEventItems(events);
                }

                try
                {
                    if (next < count)
                    {
                        await DeliverEventsInRangesAsync(events, next, count, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (pending != null)
                    {
                        await Task.WhenAll(pending).ConfigureAwait(false);
                    }
                }
                return different;
            }
            catch
            {
                different?.SourceEmission?.Dispose();
                throw;
            }
            finally
            {
                if (batchedEmissions is not null)
                {
                    foreach (NodeManagerEventSources.SourceEmissionAdmission? emission in batchedEmissions)
                    {
                        emission?.Dispose();
                    }
                }
                // no reference to an item or event outlives the batch in the buffers.
                Array.Clear(m_eventDeliveries, 0, collected);
                if (events > 0)
                {
                    Array.Clear(m_eventBatch!, 0, events);
                }
            }
        }

        /// <summary>
        /// Creates the delivery of an event whose items start at <paramref name="offset"/>
        /// in <see cref="m_eventDeliveries"/>.
        /// </summary>
        private EventDelivery CreateEventDelivery(EventSnapshot snapshot, int offset, int itemCount)
        {
            // Extract EventTypeId + SourceNodeId once so the per-item
            // permission cache can be keyed by them. The asynchronous
            // permission lookup is the dominant cost; caching the verdict
            // per (item, eventType, sourceNode) avoids two role-validation
            // calls per delivered event.
            IFilterTarget target = snapshot.EventTargetSnapshot;
            (NodeId eventTypeId, NodeId sourceNodeId) = ExtractEventIdentity(target);
            return new EventDelivery(
                target,
                eventTypeId,
                sourceNodeId,
                CreateEventSourceLookup(eventTypeId, sourceNodeId),
                snapshot.SourceEmission?.Generation,
                snapshot.SourceEmission?.ReadinessPending ?? false,
                snapshot.SourceEmission?.ReadinessEventId ?? 0,
                itemCount,
                offset);
        }

        /// <summary>
        /// Creates the lookup of the source node instance that binds the cached permission
        /// verdicts of one delivery, or null when the verdicts of the event are not cached.
        /// </summary>
        private EventSourceLookup? CreateEventSourceLookup(NodeId eventTypeId, NodeId sourceNodeId)
        {
            IMasterNodeManager? masterNodeManager = m_server.NodeManager;
            return masterNodeManager != null && !eventTypeId.IsNull && !sourceNodeId.IsNull
                ? new EventSourceLookup(masterNodeManager, sourceNodeId)
                : null;
        }

        /// <summary>
        /// Retains one event delivery for all monitored items not yet bound to its source generation.
        /// </summary>
        /// <param name="events">The number of deliveries in <see cref="m_eventBatch"/> to inspect.</param>
        private void DeferUnboundEventItems(int events)
        {
            for (int eventIndex = 0; eventIndex < events; eventIndex++)
            {
                EventDelivery delivery = m_eventBatch![eventIndex];
                NodeManagerGeneration? generation = delivery.SourceGeneration;
                if (generation is null || delivery.ReadinessEventId == 0 ||
                    (!delivery.SourceReadinessPending && !generation.IsDeferringEvents))
                {
                    continue;
                }

                List<EventItemDelivery>? deferredItems = null;
                List<int>? deferredIndices = null;
                for (int itemIndex = 0; itemIndex < delivery.ItemCount; itemIndex++)
                {
                    EventItemDelivery item = m_eventDeliveries[delivery.Offset + itemIndex];
                    if (MonitoredItemBinding.TryGet(item.Item, out IMonitoredItemGenerationBinding? monitoredItem) &&
                        !monitoredItem.IsBoundToGeneration(generation))
                    {
                        (deferredItems ??= []).Add(item);
                        (deferredIndices ??= []).Add(delivery.Offset + itemIndex);
                    }
                }
                if (deferredItems is null)
                {
                    continue;
                }

                EventItemDelivery[] pendingItems = deferredItems.ToArray();
                if (generation.TryDeferEvent(
                    delivery.ReadinessEventId,
                    () => DeliverDeferredEventAsync(delivery, pendingItems),
                    pendingItems.Length,
                    out bool overflowed))
                {
                    foreach (int index in deferredIndices!)
                    {
                        m_eventDeliveries[index] = default;
                    }
                    if (overflowed && generation.TryMarkDeferredEventOverflowLogged())
                    {
                        m_logger?.DeferredEventRetentionOverflow(
                            generation.DroppedDeferredEvents,
                            generation.DroppedDeferredDeliveries);
                    }
                }
            }
        }

        private async Task DeliverDeferredEventAsync(EventDelivery delivery, EventItemDelivery[] items)
        {
            // the delivery was retained, so the instance its items saw may have been replaced.
            EventSourceLookup? sourceLookup = CreateEventSourceLookup(delivery.EventTypeId, delivery.SourceNodeId);
            Task[] pending = new Task[items.Length];
            for (int ii = 0; ii < items.Length; ii++)
            {
                EventItemDelivery item = items[ii];
                pending[ii] = ProcessEventForItemAsync(
                    item.Item,
                    delivery.Target,
                    delivery.EventTypeId,
                    delivery.SourceNodeId,
                    sourceLookup,
                    delivery.SourceGeneration,
                    item.Key,
                    item.Evaluation,
                    null,
                    CancellationToken.None);
            }
            await Task.WhenAll(pending).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the <paramref name="count"/> deliveries at <paramref name="offset"/> go to
        /// the same items in the same order as the first <paramref name="expected"/> ones.
        /// </summary>
        private bool HasSameItems(int offset, int count, int expected)
        {
            if (count != expected)
            {
                return false;
            }

            for (int ii = 0; ii < count; ii++)
            {
                if (!ReferenceEquals(m_eventDeliveries[offset + ii].Item, m_eventDeliveries[ii].Item))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Puts the items an event is delivered to into <see cref="m_eventDeliveries"/> from
        /// <paramref name="offset"/> on, each with the evaluation of the event it shares with
        /// the items with an equal filter.
        /// </summary>
        /// <remarks>
        /// Runs on the consumer, so the groups are looked up by one thread; the deliveries
        /// that run in parallel use the evaluations, which synchronize themselves. The buffer
        /// is reused for every batch, which the consumer delivers one after the other.
        /// </remarks>
        /// <returns>The number of deliveries.</returns>
        private int CollectEventDeliveries(
            IFilterTarget target,
            int offset,
            IEventMonitoredItem[] monitoredItems,
            NodeManagerEventSources.SourceEmissionAdmission? sourceEmission)
        {
            bool isAuditEvent = EventDeliveryEngine.IsAuditEvent(target);

            // the items with an equal filter share one evaluation of the event: the where
            // clause and the select clauses are evaluated once per group, not per item.
            var evaluations = new EventMonitoredItem.SharedEventEvaluations();
            int count = 0;
            foreach (IEventMonitoredItem item in monitoredItems)
            {
                if (Node.NodeId != ObjectIds.Server &&
                    sourceEmission is
                    { Generation.Gate.State: not NodeManagerGenerationState.Live } &&
                    !IsInCurrentGeneration(item) &&
                    !MonitoredItemBinding.IsDetached(item))
                {
                    continue;
                }
                if (isAuditEvent && !EventDeliveryEngine.IsAuditEventVisible(m_server, item))
                {
                    continue;
                }

                if (offset + count == m_eventDeliveries.Length)
                {
                    Array.Resize(ref m_eventDeliveries, Math.Max(16, (offset + count) * 2));
                }

                EventMonitoredItem.SharedEventEvaluation? evaluation = GetSharedEvaluation(
                    ref evaluations,
                    item,
                    out EventMonitoredItem.SharedEventFilterKey? key);
                m_eventDeliveries[offset + count++] = new EventItemDelivery(item, key, evaluation);
            }
            return count;
        }

        /// <summary>
        /// Delivers the first <paramref name="events"/> events of <see cref="m_eventBatch"/>
        /// to their items in [<paramref name="start"/>, <paramref name="end"/>) in up to
        /// <see cref="MaxEventDeliveryRanges"/> ranges at once, one of them on the calling
        /// thread.
        /// </summary>
        private Task DeliverEventsInRangesAsync(
            int events,
            int start,
            int end,
            CancellationToken cancellationToken)
        {
            // every range gets at least the minimum number of items.
            int ranges = Math.Min(
                MaxEventDeliveryRanges,
                (end - start) / m_minItemsPerEventDeliveryRange);
            if (ranges <= 1)
            {
                return DeliverEventsAsync(events, start, end, cancellationToken);
            }
            return DeliverEventsInRangesCoreAsync(events, start, end, ranges, cancellationToken);
        }

        private async Task DeliverEventsInRangesCoreAsync(
            int events,
            int start,
            int end,
            int ranges,
            CancellationToken cancellationToken)
        {
            int size = end - start;
            var others = new Task[ranges - 1];
            for (int ii = 1; ii < ranges; ii++)
            {
                int rangeStart = start + (int)((long)size * ii / ranges);
                int rangeEnd = start + (int)((long)size * (ii + 1) / ranges);
                others[ii - 1] = Task.Run(
                    () => DeliverEventsAsync(events, rangeStart, rangeEnd, cancellationToken),
                    cancellationToken);
            }

            try
            {
                await DeliverEventsAsync(
                    events,
                    start,
                    start + (size / ranges),
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // the buffers are reused by the next batch only after every range is done.
                await Task.WhenAll(others).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The most ranges the items of one event are queued in at once.
        /// </summary>
        internal static int MaxEventDeliveryRanges { get; } = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));

        /// <summary>
        /// The time, in <see cref="TimeProvider.GetTimestamp"/> ticks, the consumer queues
        /// an event on its own, while no notification waits behind it, before it queues the
        /// remaining items in parallel. Tests set a negative budget to split every event as
        /// if notifications were waiting.
        /// </summary>
        internal long ParallelEventDeliveryBudget
        {
            get => m_parallelEventDeliveryBudget;
            set => m_parallelEventDeliveryBudget = value;
        }

        /// <summary>
        /// The fewest items queued in one range when an event is queued in parallel.
        /// </summary>
        internal int MinItemsPerEventDeliveryRange
        {
            get => m_minItemsPerEventDeliveryRange;
            set => m_minItemsPerEventDeliveryRange = Math.Max(1, value);
        }

        /// <summary>
        /// Delivers the first <paramref name="events"/> events of <see cref="m_eventBatch"/>,
        /// one after the other, to their items in [<paramref name="start"/>,
        /// <paramref name="end"/>).
        /// </summary>
        private async Task DeliverEventsAsync(
            int events,
            int start,
            int end,
            CancellationToken cancellationToken)
        {
            for (int ii = 0; ii < events; ii++)
            {
                List<Task>? pending = null;
                StartEventDeliveries(m_eventBatch![ii], start, end, ref pending, cancellationToken);
                if (pending != null)
                {
                    // an item gets the next event only after it got this one.
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Starts the delivery of an event to each of its items in [<paramref name="start"/>,
        /// <paramref name="end"/>), one after the other.
        /// </summary>
        /// <remarks>
        /// A delivery that waits for an asynchronous permission check is added to
        /// <paramref name="pending"/>, and the next item is not held up by it. A canceled
        /// delivery is added, too, so that the caller sees the cancellation only once it
        /// joined every delivery it started.
        /// </remarks>
        private void StartEventDeliveries(
            EventDelivery delivery,
            int start,
            int end,
            ref List<Task>? pending,
            CancellationToken cancellationToken)
        {
            for (int ii = start; ii < end; ii++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    // the caller joins the deliveries started so far before it sees the
                    // cancellation, so no delivery outlives the batch.
                    (pending ??= []).Add(Task.FromCanceled(cancellationToken));
                    return;
                }

                Task task = StartEventDelivery(delivery, ii, cancellationToken);
                if (task.Status != TaskStatus.RanToCompletion)
                {
                    (pending ??= []).Add(task);
                }
            }
        }

        /// <summary>
        /// Starts the delivery of an event to its item at <paramref name="index"/>.
        /// </summary>
        private Task StartEventDelivery(EventDelivery delivery, int index, CancellationToken cancellationToken)
        {
            EventItemDelivery item = m_eventDeliveries[delivery.Offset + index];
            if (item.Item is null)
            {
                return Task.CompletedTask;
            }
            return ProcessEventForItemAsync(
                item.Item,
                delivery.Target,
                delivery.EventTypeId,
                delivery.SourceNodeId,
                delivery.SourceLookup,
                delivery.SourceGeneration,
                item.Key,
                item.Evaluation,
                null,
                cancellationToken);
        }

        /// <summary>
        /// The source node instance of one event delivery, looked up once for all its items.
        /// </summary>
        /// <remarks>
        /// A permission verdict is validated after the lookup it is bound to, so it never
        /// describes an older node than the instance it is cached for. Parallel delivery ranges
        /// start one lookup between them, so each of them awaits it and none is left running
        /// after the delivery ended.
        /// </remarks>
        private sealed class EventSourceLookup
        {
            public EventSourceLookup(IMasterNodeManager masterNodeManager, NodeId sourceNodeId)
            {
                m_masterNodeManager = masterNodeManager;
                m_sourceNodeId = sourceNodeId;
            }

            /// <summary>
            /// The source instance and its <see cref="NodeState.PermissionVersion"/>, both taken
            /// when the lookup resolved it.
            /// </summary>
            public readonly record struct Snapshot(NodeState? Node, long Version)
            {
                /// <summary>
                /// Whether the instance was removed after the lookup resolved it, so that a newer
                /// instance may now own the NodeId.
                /// </summary>
                public bool IsStale => Node != null && Node.PermissionVersion != Version;
            }

            public Task<Snapshot> GetAsync(CancellationToken cancellationToken)
            {
                Task<Snapshot>? lookup = Volatile.Read(ref m_lookup);
                if (lookup != null)
                {
                    return lookup;
                }
                lock (m_lock)
                {
                    lookup = m_lookup;
                    if (lookup == null)
                    {
                        lookup = ResolveAsync(m_masterNodeManager, m_sourceNodeId, cancellationToken);
                        Volatile.Write(ref m_lookup, lookup);
                    }
                    return lookup;
                }
            }

            /// <summary>
            /// Forgets a lookup whose source instance was removed after it resolved, so that
            /// the next <see cref="GetAsync"/> resolves the current instance.
            /// </summary>
            /// <param name="stale">The lookup that returned the removed instance.</param>
            public void Refresh(Task<Snapshot> stale)
            {
                Interlocked.CompareExchange(ref m_lookup, null, stale);
            }

            public bool TryGetCompleted(out Snapshot source)
            {
                Task<Snapshot>? lookup = Volatile.Read(ref m_lookup);
                if (lookup?.Status == TaskStatus.RanToCompletion)
                {
                    source = lookup.Result;
                    return true;
                }
                source = default;
                return false;
            }

            private static async Task<Snapshot> ResolveAsync(
                IMasterNodeManager masterNodeManager,
                NodeId sourceNodeId,
                CancellationToken cancellationToken)
            {
                while (true)
                {
                    // the instance may be removed between the lookup and reading its version,
                    // which would leave its settled version looking current. A removal moves
                    // AddressSpaceVersion before the instance's own version, so a version read
                    // after the removal is always followed by a changed AddressSpaceVersion.
                    long addressSpaceVersion = NodeState.AddressSpaceVersion;
                    NodeState? node = await masterNodeManager
                        .FindNodeInAddressSpaceAsync(sourceNodeId, cancellationToken)
                        .ConfigureAwait(false);
                    long version = node?.PermissionVersion ?? 0;
                    if (NodeState.AddressSpaceVersion == addressSpaceVersion)
                    {
                        return new Snapshot(node, version);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }

            private readonly Lock m_lock = new();
            private readonly IMasterNodeManager m_masterNodeManager;
            private readonly NodeId m_sourceNodeId;
            private Task<Snapshot>? m_lookup;
        }

        /// <summary>
        /// An event of a batch, whose items start at <see cref="Offset"/> in
        /// <see cref="m_eventDeliveries"/>.
        /// </summary>
        private readonly struct EventDelivery
        {
            public EventDelivery(
                IFilterTarget target,
                NodeId eventTypeId,
                NodeId sourceNodeId,
                EventSourceLookup? sourceLookup,
                NodeManagerGeneration? sourceGeneration,
                bool sourceReadinessPending,
                long readinessEventId,
                int itemCount,
                int offset)
            {
                Target = target;
                EventTypeId = eventTypeId;
                SourceNodeId = sourceNodeId;
                SourceLookup = sourceLookup;
                SourceGeneration = sourceGeneration;
                SourceReadinessPending = sourceReadinessPending;
                ReadinessEventId = readinessEventId;
                ItemCount = itemCount;
                Offset = offset;
            }

            public IFilterTarget Target { get; }

            public NodeId EventTypeId { get; }

            public NodeId SourceNodeId { get; }

            public EventSourceLookup? SourceLookup { get; }

            public NodeManagerGeneration? SourceGeneration { get; }

            public bool SourceReadinessPending { get; }

            public long ReadinessEventId { get; }

            public int ItemCount { get; }

            public int Offset { get; }
        }

        /// <summary>
        /// An item an event is delivered to, with the group evaluation it uses.
        /// </summary>
        private readonly struct EventItemDelivery
        {
            public EventItemDelivery(
                IEventMonitoredItem item,
                EventMonitoredItem.SharedEventFilterKey? key,
                EventMonitoredItem.SharedEventEvaluation? evaluation)
            {
                Item = item;
                Key = key;
                Evaluation = evaluation;
            }

            public IEventMonitoredItem Item { get; }

            public EventMonitoredItem.SharedEventFilterKey? Key { get; }

            public EventMonitoredItem.SharedEventEvaluation? Evaluation { get; }
        }

        /// <summary>
        /// Returns the evaluation of the group <paramref name="item"/> belongs to, or
        /// <c>null</c> when the item evaluates the event itself.
        /// </summary>
        private static EventMonitoredItem.SharedEventEvaluation? GetSharedEvaluation(
            ref EventMonitoredItem.SharedEventEvaluations evaluations,
            IEventMonitoredItem item,
            out EventMonitoredItem.SharedEventFilterKey? key)
        {
            key = MonitoredItemFastPath.TryGetNative(item, out EventMonitoredItem? native)
                ? native.GetSharedEventFilterKey()
                : null;
            return key == null ? null : evaluations.GetOrAdd(key);
        }

        /// <summary>
        /// Delivers one event to items of this notifier on the caller, with the checks of an
        /// event reported on the notifier: the audit gate, the subscriber's identity, the
        /// notifier's restrictions and the cached ReceiveEvents verdicts. Items with an equal
        /// filter share one evaluation of the event.
        /// </summary>
        /// <remarks>
        /// The entry point of <see cref="EventDeliveryEngine"/> for events that are not
        /// reported on the notifier, such as condition refresh. It does not use the consumer's
        /// buffers, so it runs on any thread.
        /// </remarks>
        /// <param name="target">The event.</param>
        /// <param name="monitoredItems">The items, all monitoring this notifier.</param>
        /// <param name="admission">
        /// The session and authorization the delivery is admitted for, or null for the
        /// subscriber's current ones.
        /// </param>
        /// <param name="cancellationToken">The cancellation token.</param>
        internal async ValueTask DeliverEventAsync(
            IFilterTarget target,
            IList<IEventMonitoredItem> monitoredItems,
            EventDeliveryAdmission? admission,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (m_disposed)
            {
                return;
            }

            (NodeId eventTypeId, NodeId sourceNodeId) = ExtractEventIdentity(target);
            EventSourceLookup? sourceLookup = CreateEventSourceLookup(eventTypeId, sourceNodeId);
            var evaluations = new EventMonitoredItem.SharedEventEvaluations();
            List<Task>? pending = null;
            foreach (IEventMonitoredItem monitoredItem in monitoredItems)
            {
                if (monitoredItem == null)
                {
                    continue;
                }
                EventMonitoredItem.SharedEventFilterKey? key = null;
                EventMonitoredItem.SharedEventEvaluation? evaluation = null;
                if (monitoredItems.Count > 1)
                {
                    evaluation = GetSharedEvaluation(ref evaluations, monitoredItem, out key);
                }
                Task delivery = ProcessEventForItemAsync(
                    monitoredItem,
                    target,
                    eventTypeId,
                    sourceNodeId,
                    sourceLookup,
                    null,
                    key,
                    evaluation,
                    admission,
                    cancellationToken);
                // a delivery that completes synchronously on a cached verdict needs no join;
                // a pending, cancelled or faulted one is observed only after every delivery
                // started here has finished.
                if (delivery.Status != TaskStatus.RanToCompletion)
                {
                    (pending ??= []).Add(delivery);
                }
            }
            if (pending != null)
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Delivers one event to one item of this notifier on the caller.
        /// </summary>
        /// <inheritdoc cref="DeliverEventAsync(IFilterTarget, IList{IEventMonitoredItem}, EventDeliveryAdmission?, CancellationToken)"/>
        internal ValueTask DeliverEventAsync(
            IFilterTarget target,
            IEventMonitoredItem monitoredItem,
            EventDeliveryAdmission? admission,
            CancellationToken cancellationToken)
        {
            if (m_disposed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return default;
            }
            (NodeId eventTypeId, NodeId sourceNodeId) = ExtractEventIdentity(target);
            return new ValueTask(ProcessEventForItemAsync(
                monitoredItem,
                target,
                eventTypeId,
                sourceNodeId,
                CreateEventSourceLookup(eventTypeId, sourceNodeId),
                null,
                null,
                null,
                admission,
                cancellationToken));
        }

        /// <summary>
        /// Checks audit visibility and event permissions before queuing an event for one monitored item.
        /// </summary>
        private async Task ProcessEventForItemAsync(
            IEventMonitoredItem monitoredItem,
            IFilterTarget target,
            NodeId eventTypeId,
            NodeId sourceNodeId,
            EventSourceLookup? sourceLookup,
            NodeManagerGeneration? sourceGeneration,
            EventMonitoredItem.SharedEventFilterKey? key,
            EventMonitoredItem.SharedEventEvaluation? evaluation,
            EventDeliveryAdmission? admission,
            CancellationToken cancellationToken)
        {
            if (EventDeliveryEngine.IsAuditEvent(target) &&
                !EventDeliveryEngine.IsAuditEventVisible(m_server, monitoredItem))
            {
                return;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                for (int attempt = 0; ; attempt++)
                {
                    (ServiceResult validationResult, ISession? authorizationSession,
                        NotificationAuthorization? authorization) = await GetOrAddEventPermissionAsync(
                        monitoredItem, target, eventTypeId, sourceNodeId, sourceLookup, cancellationToken)
                        .ConfigureAwait(false);
                    // An Uncertain verdict is not a denial, so it must not drop the event.
                    if (ServiceResult.IsBad(validationResult))
                    {
                        break;
                    }
                    if (EventDeliveryEngine.TryAdmit(
                        admission, authorizationSession, authorization,
                        out ISession? admittedSession, out NotificationAuthorization? admittedAuthorization))
                    {
                        if (MonitoredItemFastPath.TryGetNative(monitoredItem, out EventMonitoredItem? concreteItem))
                        {
                            concreteItem.QueueEventIfCurrent(
                                admittedSession,
                                admittedAuthorization,
                                target,
                                key,
                                evaluation,
                                admittedGeneration: sourceGeneration);
                        }
                        // a custom receiver checks no session at insertion: the event authorized
                        // for one session must not reach the session it moved to meanwhile.
                        else if (ReferenceEquals(monitoredItem.Session, admittedSession))
                        {
                            monitoredItem.QueueEvent(target);
                        }
                        break;
                    }
                    if (!EventDeliveryEngine.CanRevalidate(admission, attempt))
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (
                error is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
            {
                m_logger?.EventReceiverFailed(error, monitoredItem.Id);
            }
        }

        /// <summary>
        /// Extracts the <c>EventTypeId</c> and <c>SourceNode</c> from an
        /// event payload. Returns default <see cref="NodeId"/> values when
        /// the payload is not a <see cref="BaseEventState"/> (or wrapped
        /// in an <see cref="InstanceStateSnapshot"/> over one), in which
        /// case the result is not cached.
        /// </summary>
        private static (NodeId EventTypeId, NodeId SourceNodeId) ExtractEventIdentity(IFilterTarget filterTarget)
        {
            var baseEventState = filterTarget as BaseEventState;
            if (baseEventState == null && filterTarget is InstanceStateSnapshot snapshot)
            {
                baseEventState = snapshot.Handle as BaseEventState;
            }

            if (baseEventState == null)
            {
                return (default, default);
            }

            NodeId eventTypeId = baseEventState.EventType?.Value ?? default;
            NodeId sourceNodeId = baseEventState.SourceNode?.Value ?? default;
            return (eventTypeId, sourceNodeId);
        }

        /// <summary>
        /// Returns the cached permission verdict for the
        /// (item, eventType, sourceNode) tuple, computing and caching it
        /// on miss. A verdict is bound to the subscriber's current session,
        /// effective identity, identity generation, node permission version,
        /// and the resolved source-node instance. Falls back to an uncached
        /// lookup when either NodeId is null or the source node cannot be resolved.
        /// </summary>
        private ValueTask<(ServiceResult Result, ISession? Session, NotificationAuthorization? Authorization)>
            GetOrAddEventPermissionAsync(
            IEventMonitoredItem monitoredItem,
            IFilterTarget filterTarget,
            NodeId eventTypeId,
            NodeId sourceNodeId,
            EventSourceLookup? sourceLookup,
            CancellationToken cancellationToken)
        {
            return TryGetCachedEventPermission(
                monitoredItem,
                eventTypeId,
                sourceNodeId,
                sourceLookup,
                out ServiceResult? result,
                out ISession? session,
                out NotificationAuthorization? authorization)
                ? new ValueTask<(ServiceResult, ISession?, NotificationAuthorization?)>((result!, session, authorization))
                : ValidateEventPermissionAsync(
                    monitoredItem, filterTarget, eventTypeId, sourceNodeId, sourceLookup, cancellationToken);
        }

        /// <summary>
        /// Returns a current cached verdict without suspending, so an event fan-out keeps the
        /// permission context of each item on the stack instead of copying it into a state
        /// machine through the GC write barrier. Anything else is left to
        /// <see cref="ValidateEventPermissionAsync"/>. No input is awaited here, so one check of
        /// the restrictions and one recapture of the context cover the whole path. It only uses a
        /// source lookup that has completed: the async validation starts the lookup, and only
        /// for an item that passed the restrictions and then awaits it.
        /// </summary>
        private bool TryGetCachedEventPermission(
            IEventMonitoredItem monitoredItem,
            NodeId eventTypeId,
            NodeId sourceNodeId,
            EventSourceLookup? sourceLookup,
            out ServiceResult? result,
            out ISession? session,
            out NotificationAuthorization? authorization)
        {
            result = null;
            session = null;
            authorization = null;
            if (sourceLookup == null ||
                !MonitoredReadAuthorization.TryRefreshIdentity(m_server, monitoredItem.Session))
            {
                return false;
            }
            MonitoredItemPermissionContext context = CapturePermissionContext(monitoredItem);
            if (context.Session?.HasStaleIdentity() == true)
            {
                return false;
            }
            authorization = NotificationAuthorization.Capture(context.Session);
            if (!sourceLookup.TryGetCompleted(out EventSourceLookup.Snapshot source) ||
                source.Node is not { } sourceNode ||
                source.IsStale ||
                !m_eventPermissionCache.TryGetValue(
                    new EventPermissionCacheKey(monitoredItem.Id, eventTypeId, sourceNodeId),
                    out CachedEventPermission? cached) ||
                !cached.Context.Matches(context) ||
                !cached.SourceNode.TryGetTarget(out NodeState? cachedSourceNode) ||
                !ReferenceEquals(cachedSourceNode, sourceNode) ||
                cached.SourceVersion != source.Version ||
                cached.AddressSpaceVersion != NodeState.AddressSpaceVersion)
            {
                return false;
            }
            EndpointDescription? endpoint = MonitoredReadAuthorization.GetEndpoint(context.Session);
            if (!TryGetEventRestrictionVerdict(
                    endpoint,
                    PermissionGeneration,
                    NamespaceDefaultPermissionReader.Generation,
                    Node.AccessRestrictions,
                    out _,
                    out _) ||
                !context.Matches(CapturePermissionContext(monitoredItem)))
            {
                return false;
            }
            result = cached.Result;
            session = context.Session;
            return true;
        }

        /// <summary>
        /// Whether <paramref name="session"/> is set but was not created by a SessionManager.
        /// </summary>
        private static bool IsUnknownSession(ISession? session)
        {
            return EventDeliveryEngine.IsUnknownSession(session);
        }

        /// <summary>
        /// Validates the event permission of an item, for every case that
        /// <see cref="TryGetCachedEventPermission"/> does not answer.
        /// </summary>
        private async ValueTask<(ServiceResult Result, ISession? Session, NotificationAuthorization? Authorization)>
            ValidateEventPermissionAsync(
            IEventMonitoredItem monitoredItem,
            IFilterTarget filterTarget,
            NodeId eventTypeId,
            NodeId sourceNodeId,
            EventSourceLookup? sourceLookup,
            CancellationToken cancellationToken)
        {
            bool cacheable = sourceLookup != null;
            var key = new EventPermissionCacheKey(monitoredItem.Id, eventTypeId, sourceNodeId);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool currentIdentity = MonitoredReadAuthorization.TryRefreshIdentity(m_server, monitoredItem.Session);
                MonitoredItemPermissionContext authorization = CapturePermissionContext(monitoredItem);
                // A session that no SessionManager created is an unknown session: no grants.
                if (!currentIdentity || IsUnknownSession(authorization.Session))
                {
                    return (new ServiceResult(StatusCodes.BadUserAccessDenied), authorization.Session, null);
                }
                if (authorization.Session?.HasStaleIdentity() == true)
                {
                    continue;
                }
                NotificationAuthorization? notificationAuthorization = NotificationAuthorization.Capture(
                    authorization.Session);
                ServiceResult result;
                ServiceResult restrictions = await ValidateEventRestrictionsAsync(
                    monitoredItem, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(restrictions))
                {
                    return (restrictions, authorization.Session, notificationAuthorization);
                }
                NodeState? sourceNode = null;
                Task<EventSourceLookup.Snapshot>? sourceTask = null;
                long sourceVersion = 0;
                if (cacheable)
                {
                    sourceTask = sourceLookup!.GetAsync(cancellationToken);
                    EventSourceLookup.Snapshot source = await sourceTask.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    // the shared lookup may hold an instance removed after it resolved; a verdict
                    // validated for it would not see the removal of the instance that replaced it.
                    if (source.IsStale)
                    {
                        sourceLookup.Refresh(sourceTask);
                        continue;
                    }
                    sourceNode = source.Node;
                    sourceVersion = source.Version;
                    if (!authorization.Matches(CapturePermissionContext(monitoredItem)))
                    {
                        continue;
                    }
                    cacheable = sourceNode != null;
                }
                else
                {
                    cacheable = false;
                }
                // the verdict also depends on what the event type NodeId resolves to; taken
                // after the source lookup, whose own retries move it, and before the role check.
                long addressSpaceVersion = NodeState.AddressSpaceVersion;
                if (cacheable &&
                    m_eventPermissionCache.TryGetValue(
                        key,
                        out CachedEventPermission? cached) &&
                    cached.Context.Matches(authorization) &&
                    cached.SourceNode.TryGetTarget(out NodeState? cachedSourceNode) &&
                    ReferenceEquals(cachedSourceNode, sourceNode) &&
                    cached.SourceVersion == sourceVersion &&
                    cached.AddressSpaceVersion == addressSpaceVersion)
                {
                    result = cached.Result;
                }
                else
                {
                    result = await NodeManager.ValidateEventRolePermissionsAsync(
                        monitoredItem, filterTarget, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (cacheable)
                    {
                        m_eventPermissionCache[key] = new CachedEventPermission(
                            authorization, sourceNode!, sourceVersion, addressSpaceVersion, result);
                    }
                }
                if (!ServiceResult.IsBad(result))
                {
                    ServiceResult currentRestrictions = await ValidateEventRestrictionsAsync(
                        monitoredItem, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ServiceResult.IsBad(currentRestrictions))
                    {
                        return (currentRestrictions, authorization.Session, notificationAuthorization);
                    }
                }
                // the event source may be removed while the role check is suspended; that moves
                // only the source's own version, not the notifier's context, so the verdict was
                // computed for an instance that is gone and is validated again for the current one.
                if (sourceNode != null && sourceNode.PermissionVersion != sourceVersion)
                {
                    sourceLookup!.Refresh(sourceTask!);
                    continue;
                }
                // node management may have added or removed the event type meanwhile.
                if (NodeState.AddressSpaceVersion != addressSpaceVersion)
                {
                    continue;
                }
                if (authorization.Matches(CapturePermissionContext(monitoredItem)))
                {
                    return (result, authorization.Session, notificationAuthorization);
                }
            }
        }

        /// <summary>
        /// Applies the notifier's current channel restrictions to the delivery of an event to
        /// one monitored item.
        /// </summary>
        /// <remarks>
        /// The verdict only depends on the subscriber's accepted endpoint, the notifier's
        /// restrictions and the namespace default restrictions, not on the item or the identity.
        /// A good verdict is therefore kept per endpoint, and reused by every item and event
        /// until one of these inputs moves, so a delivery creates no subscriber context. Defaults
        /// behind read callbacks or access levels are not keyed by any version, so a verdict is
        /// only kept while the defaults are static, as for the exact-source read verdicts.
        /// </remarks>
        private async ValueTask<ServiceResult> ValidateEventRestrictionsAsync(
            IEventMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            ISession? session = monitoredItem.Session;
            EndpointDescription? endpoint = MonitoredReadAuthorization.GetEndpoint(session);
            long generation = PermissionGeneration;
            long defaultsGeneration = NamespaceDefaultPermissionReader.Generation;
            AccessRestrictionType? restrictions = Node.AccessRestrictions;
            if (TryGetEventRestrictionVerdict(
                endpoint,
                generation,
                defaultsGeneration,
                restrictions,
                out NamespaceMetadataNode? defaults,
                out EventRestrictionVerdictSlot? slot))
            {
                return ServiceResult.Good;
            }

            using OperationContext context = MonitoredReadAuthorization.CreateContext(monitoredItem);
            ServiceResult result = await MonitoredReadAuthorization.ValidateEventRestrictionsAsync(
                m_server, Node, context, cancellationToken).ConfigureAwait(false);
            if (slot != null &&
                ServiceResult.IsGood(result) &&
                ReferenceEquals(context.ChannelContext?.EndpointDescription, endpoint) &&
                generation == PermissionGeneration &&
                defaultsGeneration == NamespaceDefaultPermissionReader.Generation &&
                restrictions == Node.AccessRestrictions &&
                NamespaceDefaultPermissionReader.AreDefaultsStatic(defaults))
            {
                Volatile.Write(
                    ref slot.Current,
                    new EventRestrictionVerdict(generation, defaultsGeneration, defaults, endpoint!, restrictions));
            }
            return result;
        }

        /// <summary>
        /// Returns whether the endpoint holds a good restriction verdict for the given inputs,
        /// and the slot a new verdict can be kept in while the defaults are static.
        /// </summary>
        private bool TryGetEventRestrictionVerdict(
            EndpointDescription? endpoint,
            long generation,
            long defaultsGeneration,
            AccessRestrictionType? restrictions,
            out NamespaceMetadataNode? defaults,
            out EventRestrictionVerdictSlot? slot)
        {
            defaults = null;
            slot = null;
            if (endpoint == null ||
                Node.OnReadAccessRestrictions != null ||
                !NamespaceDefaultPermissionReader.TryGetStaticDefaults(
                    m_server, Node.NodeId.NamespaceIndex, out defaults))
            {
                return false;
            }
            slot = LazyInitializer.EnsureInitialized(ref m_eventRestrictionVerdicts)
                .GetValue(endpoint, static _ => new EventRestrictionVerdictSlot());
            EventRestrictionVerdict? verdict = Volatile.Read(ref slot.Current);
            return verdict != null &&
                verdict.Matches(generation, defaultsGeneration, defaults, endpoint, restrictions) &&
                generation == PermissionGeneration &&
                defaultsGeneration == NamespaceDefaultPermissionReader.Generation &&
                restrictions == Node.AccessRestrictions;
        }

        /// <summary>
        /// Resolves the host that routes this node through the manager's own slot, without type-testing
        /// the server's master NodeManager. The cached generation avoids the registry lookup once bound.
        /// </summary>
        private IDynamicNodeManagerBatchHost? GetRoutingHost()
        {
            return Volatile.Read(ref m_generation)?.Host ??
                NodeManagerGenerationRegistry.Of(m_server).GetHost(m_nodeManager, out _);
        }

        /// <summary>
        /// Captures the authorization inputs that may change while a monitored-item permission lookup is suspended.
        /// </summary>
        private MonitoredItemPermissionContext CapturePermissionContext(IMonitoredItem monitoredItem)
        {
            ISession? session = monitoredItem.Session;
            return new MonitoredItemPermissionContext(
                PermissionGeneration,
                NodeState.RolePermissionsVersion,
                Node,
                Node.PermissionVersion,
                GetRoutingHost()?.RoutingRevision,
                session,
                session?.EffectiveIdentity ?? monitoredItem.EffectiveIdentity,
                session?.GetIdentityGeneration() ?? 0);
        }

        /// <summary>
        /// Processes a <see cref="DataChangeSnapshot"/> from the channel.
        /// </summary>
        private async Task ProcessDataChangeSnapshotAsync(
            DataChangeSnapshot snapshot,
            CancellationToken cancellationToken)
        {
            if (m_dataChangeMonitoredItems == null)
            {
                return;
            }

            // If RolePermissions or UserRolePermissions have changed, invalidate the permission cache.
            if ((snapshot.Changes & NodeStateChangeMasks.RolePermissions) != 0)
            {
                InvalidatePermissionCaches();
            }

            foreach (KeyValuePair<uint, ISampledDataChangeMonitoredItem> kvp in snapshot.MonitoredItems)
            {
                ISampledDataChangeMonitoredItem monitoredItem = kvp.Value;
                if (snapshot.SourceEmission is
                    { Generation.Gate.State: not NodeManagerGenerationState.Live } &&
                    !IsInCurrentGeneration(monitoredItem) &&
                    !MonitoredItemBinding.IsDetached(monitoredItem))
                {
                    continue;
                }
                if ((monitoredItem.MonitoredItemType & MonitoredItemTypeMask.ExternalValueSource) != 0)
                {
                    continue;
                }
                try
                {
                    await ProcessDataChangeForItemAsync(snapshot, monitoredItem, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error) when (
                    error is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
                {
                    m_logger?.MonitoredNode2ConsumerEncounteredAnErrorProcessing(error);
                }
            }
        }

        /// <summary>
        /// Authorizes and delivers one subscriber's snapshot independently of other monitored items.
        /// </summary>
        private async Task ProcessDataChangeForItemAsync(
            DataChangeSnapshot snapshot,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken)
        {
            bool valueChanged = monitoredItem.AttributeId == Attributes.Value &&
                (snapshot.Changes & NodeStateChangeMasks.Value) != 0;
            bool attributeChanged = monitoredItem.AttributeId != Attributes.Value &&
                (snapshot.Changes & NodeStateChangeMasks.NonValue) != 0;
            if ((!valueChanged && !attributeChanged) ||
                !snapshot.TryGetAttributeSnapshot(monitoredItem.AttributeId, out DataValue snapshotValue))
            {
                return;
            }

            (ServiceResult validationResult, ServerSystemContext contextToUse) = await GetDataChangePermissionAsync(
                snapshot, monitoredItem, MonitoredReadAuthorization.PermissionFor(monitoredItem.AttributeId),
                cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(validationResult))
            {
                QueueError(monitoredItem, validationResult, contextToUse, snapshot.SourceEmission);
                return;
            }

            if (valueChanged)
            {
                if (Node is BaseVariableState variable)
                {
                    if (variable.OnReadUserAccessLevel != null)
                    {
                        byte userAccessLevel = variable.UserAccessLevel;
                        ServiceResult userAccess = variable.OnReadUserAccessLevel(
                            contextToUse, variable, ref userAccessLevel);
                        if (ServiceResult.IsBad(userAccess) || (userAccessLevel & AccessLevels.CurrentRead) == 0)
                        {
                            QueueError(monitoredItem, ServiceResult.IsBad(userAccess)
                                ? userAccess : new ServiceResult(StatusCodes.BadUserAccessDenied),
                                contextToUse, snapshot.SourceEmission);
                            return;
                        }
                    }

                    if (snapshotValue.StatusCode == StatusCodes.BadUserAccessDenied &&
                        (variable.OnReadUserAccessLevel != null ||
                            (NodeManager is AsyncCustomNodeManager custom && custom.HasValueReadAuthorization(variable))))
                    {
                        if (snapshot.SubscriberValueSnapshots == null ||
                            !snapshot.SubscriberValueSnapshots.TryGetValue(
                                monitoredItem.Id,
                                out (DataValue Value, ISession? Session, IUserIdentity? Identity) captured) ||
                            !ReferenceEquals(captured.Session, monitoredItem.Session) ||
                            !ReferenceEquals(captured.Identity,
                                monitoredItem.Session?.EffectiveIdentity ?? monitoredItem.EffectiveIdentity))
                        {
                            // A later subscriber cannot inherit the reporter's value or a later reread.
                            return;
                        }
                        snapshotValue = captured.Value;
                    }
                }
                DataValue valueToQueue = ApplyRangeAndEncoding(contextToUse, monitoredItem, snapshotValue);
                QueueValueIfCurrent(
                    monitoredItem, contextToUse, valueToQueue, valueToQueue.StatusCode, snapshot.SourceEmission);
                return;
            }

            if (IsUserDependentAttribute(monitoredItem.AttributeId))
            {
                ServiceResult readResult;
                (readResult, snapshotValue) = await Node.ReadAttributeAsync(
                    contextToUse,
                    monitoredItem.AttributeId,
                    default,
                    QualifiedName.Null,
                    new DataValue(
                        default, StatusCodes.Good, DateTime.MinValue, m_timeProvider.GetUtcNow().UtcDateTime),
                    cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(readResult))
                {
                    QueueError(monitoredItem, readResult, contextToUse, snapshot.SourceEmission);
                    return;
                }
                snapshotValue = await MonitoredReadAuthorization.RestrictUserWriteMaskAsync(
                    NodeManager, contextToUse.OperationContext!, Node.NodeId, monitoredItem.AttributeId,
                    snapshotValue, cancellationToken).ConfigureAwait(false);
            }
            QueueValueIfCurrent(
                monitoredItem, contextToUse, snapshotValue, ServiceResult.Good, snapshot.SourceEmission);
        }

        /// <summary>
        /// Re-reads one semantic-change item using its current subscriber identity and policy.
        /// </summary>
        private async Task ProcessSemanticResampleAsync(
            SemanticResample request,
            CancellationToken cancellationToken)
        {
            ISampledDataChangeMonitoredItem item = request.Item;
            if (!IsSemanticResampleCurrent(request))
            {
                return;
            }

            var snapshot = new DataChangeSnapshot
            {
                Context = request.Context,
                NodeId = request.Source.NodeId,
                Changes = NodeStateChangeMasks.Value
            };

            while (IsSemanticResampleCurrent(request))
            {
                cancellationToken.ThrowIfCancellationRequested();
                MonitoredItemPermissionContext authorization = CapturePermissionContext(item);
                (ServiceResult permission, ServerSystemContext contextToUse) =
                    await GetDataChangePermissionAsync(
                        snapshot,
                        item,
                        MonitoredReadAuthorization.PermissionFor(item.AttributeId),
                        cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(permission))
                {
                    if (authorization.Matches(CapturePermissionContext(item)) &&
                        IsSemanticResampleCurrent(request))
                    {
                        QueueError(item, permission, contextToUse);
                        return;
                    }
                    continue;
                }

                ServiceResult readResult;
                DataValue value;
                (readResult, value) = await request.Source.ReadAttributeAsync(
                    contextToUse,
                    item.AttributeId,
                    default,
                    QualifiedName.Null,
                    new DataValue(
                        default,
                        StatusCodes.Good,
                        DateTime.MinValue,
                        m_timeProvider.GetUtcNow().UtcDateTime),
                    cancellationToken).ConfigureAwait(false);

                if (!authorization.Matches(CapturePermissionContext(item)) ||
                    !IsSemanticResampleCurrent(request))
                {
                    continue;
                }

                if (ServiceResult.IsBad(readResult))
                {
                    QueueError(item, readResult, contextToUse);
                    return;
                }

                DataValue queuedValue = ApplyRangeAndEncoding(contextToUse, item, value);
                QueueValueIfCurrent(item, contextToUse, queuedValue, queuedValue.StatusCode, ignoreFilters: true);
                return;
            }
        }

        private async Task ProcessPendingSemanticResamplesAsync(CancellationToken cancellationToken)
        {
            ConcurrentQueue<SemanticResample>? pending = Volatile.Read(ref m_pendingSemanticResamples);
            while (pending != null && pending.TryDequeue(out SemanticResample? request))
            {
                await ProcessSemanticResampleAsync(request, cancellationToken).ConfigureAwait(false);
            }
        }

        private bool IsSemanticResampleCurrent(SemanticResample request)
        {
            lock (m_rebindLock)
            {
                return !m_disposed &&
                    ReferenceEquals(request.Source, Node) &&
                    IsInCurrentGeneration(request.Item) &&
                    m_dataChangeMonitoredItems.TryGetValue(request.Item.Id, out ISampledDataChangeMonitoredItem? current) &&
                    ReferenceEquals(current, request.Item);
            }
        }

        /// <summary>
        /// Queues a bad status value so the Publish response reports the error
        /// instead of the item going silent.
        /// </summary>
        private void QueueError(
            ISampledDataChangeMonitoredItem monitoredItem,
            ServiceResult error,
            ServerSystemContext? context = null,
            NodeManagerEventSources.SourceEmissionAdmission? sourceEmission = null)
        {
            if (!IsInCurrentGeneration(monitoredItem))
            {
                return;
            }
            DataValue value = DataValue.FromStatusCode(
                error.StatusCode, m_timeProvider.GetUtcNow().UtcDateTime);
            if (context != null)
            {
                QueueValueIfCurrent(monitoredItem, context, value, error, sourceEmission);
            }
            else
            {
                monitoredItem.QueueValue(value, error);
            }
        }

        private static bool IsUserDependentAttribute(uint attributeId)
        {
            return attributeId is Attributes.UserAccessLevel or
                Attributes.UserWriteMask or
                Attributes.UserExecutable or
                Attributes.UserRolePermissions;
        }

        /// <summary>
        /// Resolves current subscriber permissions and reuses only an unchanged exact-source grant.
        /// </summary>
        private ValueTask<(ServiceResult Result, ServerSystemContext Context)> GetDataChangePermissionAsync(
            DataChangeSnapshot snapshot,
            ISampledDataChangeMonitoredItem monitoredItem,
            PermissionType permission,
            CancellationToken ct)
        {
            return TryGetCachedDataChangePermission(
                monitoredItem,
                ct,
                out ServiceResult? result,
                out ServerSystemContext? context)
                ? new ValueTask<(ServiceResult, ServerSystemContext)>((result!, context!))
                : ValidateDataChangePermissionAsync(snapshot, monitoredItem, permission, ct);
        }

        /// <summary>
        /// Returns a current cached verdict without suspending, so a data change fan-out keeps
        /// the permission context and read inputs of each item on the stack instead of copying
        /// them into a state machine through the GC write barrier. It answers a cached bad
        /// role verdict, or a cached good one whose exact-source read verdict may be reused;
        /// anything else is left to <see cref="ValidateDataChangePermissionAsync"/>. No input is
        /// awaited here, so one recapture of the context and inputs covers the whole path.
        /// </summary>
        private bool TryGetCachedDataChangePermission(
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken ct,
            out ServiceResult? result,
            out ServerSystemContext? context)
        {
            result = null;
            context = null;
            if (ct.IsCancellationRequested)
            {
                return false;
            }
            _ = MonitoredReadAuthorization.TryRefreshIdentity(m_server, monitoredItem.Session);
            MonitoredItemPermissionContext authorization = CapturePermissionContext(monitoredItem);
            if (authorization.Session?.HasStaleIdentity() == true ||
                !m_permissionCache.TryGetValue(monitoredItem.Id, out CachedDataChangePermission? cached))
            {
                return false;
            }
            long generation = authorization.Generation +
                authorization.RolePermissionsVersion +
                authorization.NodePermissionVersion +
                authorization.IdentityGeneration;
            var inputs = MonitoredReadInputs.Capture(monitoredItem.Session, Node);
            ServerSystemContext cachedContext = GetSubscriberContext(GetSubscriberContextTemplate(), monitoredItem);
            if (!cached.Matches(generation, cachedContext.OperationContext!.Session, cachedContext))
            {
                return false;
            }
            ServiceResult verdict = cached.Result;
            if (!ServiceResult.IsBad(verdict))
            {
                if (!MonitoredReadVerdict.TryReuse(
                    cached.Read, m_server, NodeManager, Node, monitoredItem.AttributeId, inputs,
                    out ServiceResult? reused))
                {
                    return false;
                }
                m_metrics?.VerdictReused(NodeManagerMetrics.ReportedPath);
                verdict = reused;
            }
            if (!authorization.Matches(CapturePermissionContext(monitoredItem)) ||
                !inputs.IsCurrent(monitoredItem.Session, Node))
            {
                return false;
            }
            result = verdict;
            context = cachedContext;
            return true;
        }

        /// <summary>
        /// Validates the data change permission of an item, for every case that
        /// <see cref="TryGetCachedDataChangePermission"/> does not answer.
        /// </summary>
        private async ValueTask<(ServiceResult Result, ServerSystemContext Context)> ValidateDataChangePermissionAsync(
            DataChangeSnapshot snapshot,
            ISampledDataChangeMonitoredItem monitoredItem,
            PermissionType permission,
            CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                _ = MonitoredReadAuthorization.TryRefreshIdentity(m_server, monitoredItem.Session);
                MonitoredItemPermissionContext authorization = CapturePermissionContext(monitoredItem);
                long generation = authorization.Generation +
                    authorization.RolePermissionsVersion +
                    authorization.NodePermissionVersion +
                    authorization.IdentityGeneration;
                var inputs = MonitoredReadInputs.Capture(monitoredItem.Session, Node);
                // the subscriber's own context, also when the reporter's context is not a
                // ServerSystemContext: every access check of the item uses its identity.
                ServerSystemContext cachedContext = GetSubscriberContext(
                    GetSubscriberContextTemplate(), monitoredItem);
                OperationContext operationContext = cachedContext.OperationContext!;
                ServiceResult result;
                // A session that no SessionManager created is an unknown session: no grants.
                if (authorization.Session?.HasStaleIdentity() == true || IsUnknownSession(authorization.Session))
                {
                    return (new ServiceResult(StatusCodes.BadUserAccessDenied), cachedContext);
                }
                MonitoredReadVerdict? readVerdict = null;
                if (m_permissionCache.TryGetValue(monitoredItem.Id, out CachedDataChangePermission? cached) &&
                    cached.Matches(generation, operationContext.Session, cachedContext))
                {
                    result = cached.Result;
                    readVerdict = cached.Read;
                }
                else
                {
                    result = await NodeManager.ValidateRolePermissionsAsync(
                        operationContext, snapshot.NodeId, permission, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    m_permissionCache[monitoredItem.Id] = new CachedDataChangePermission(
                        generation, operationContext.Session, cachedContext, result, null);
                }
                if (!ServiceResult.IsBad(result))
                {
                    // The exact-source recheck runs per delivery and item; a good verdict is kept in
                    // the role-permission entry, so it is retired with it (see MonitoredReadVerdict).
                    if (MonitoredReadVerdict.TryReuse(
                        readVerdict, m_server, NodeManager, Node, monitoredItem.AttributeId, inputs,
                        out ServiceResult? reused))
                    {
                        m_metrics?.VerdictReused(NodeManagerMetrics.ReportedPath);
                        result = reused;
                    }
                    else
                    {
                        m_metrics?.VerdictValidated(NodeManagerMetrics.ReportedPath);
                        ServiceResult roleResult = result;
                        (result, readVerdict) = await MonitoredReadVerdict.ValidateAsync(
                            m_server, NodeManager, Node, cachedContext, monitoredItem.AttributeId, inputs, ct)
                            .ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        if (readVerdict != null)
                        {
                            m_permissionCache[monitoredItem.Id] = new CachedDataChangePermission(
                                generation, operationContext.Session, cachedContext, roleResult, readVerdict);
                        }
                    }
                }
                if (authorization.Matches(CapturePermissionContext(monitoredItem)) &&
                    inputs.IsCurrent(monitoredItem.Session, Node))
                {
                    return (result, cachedContext);
                }
            }
        }

        /// <summary>
        /// Reads the value of an attribute and reports it to the MonitoredItem.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token passed to the asynchronous operation.</param>
        /// <param name="context">The system context.</param>
        /// <param name="node">The node state.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        public async ValueTask QueueValueAsync(
            ISystemContext context,
            NodeState node,
            ISampledDataChangeMonitoredItem monitoredItem,
            CancellationToken cancellationToken = default)
        {
            if ((monitoredItem.MonitoredItemType & MonitoredItemTypeMask.ExternalValueSource) != 0)
            {
                return;
            }
            bool admitted = NodeManagerEventSources.TryCaptureItemEmission(
                m_server, NodeManager, Generation, out var emission);
            using var emissionLease = emission;
            if (!admitted)
            {
                return;
            }
            if (!ReferenceEquals(node, Node))
            {
                QueueError(monitoredItem, new ServiceResult(StatusCodes.BadNodeIdUnknown));
                return;
            }
            var snapshot = new DataChangeSnapshot { Context = context, NodeId = node.NodeId };
            PermissionType requested = MonitoredReadAuthorization.PermissionFor(monitoredItem.AttributeId);
            (ServiceResult authorization, ServerSystemContext subscriberContext) = await GetDataChangePermissionAsync(
                snapshot, monitoredItem, requested, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(authorization))
            {
                QueueError(monitoredItem, authorization, subscriberContext, emission);
                return;
            }
            var value = new DataValue(
                Variant.Null,
                StatusCodes.Good,
                DateTime.MinValue,
                m_timeProvider.GetUtcNow().UtcDateTime);
            (ServiceResult error, value) = await node.ReadAttributeAsync(
                subscriberContext,
                monitoredItem.AttributeId,
                monitoredItem.IndexRange,
                monitoredItem.DataEncoding,
                value,
                cancellationToken).ConfigureAwait(false);

            // a failed read has no SourceTimestamp and is reported as the error alone; a value
            // with a Bad StatusCode keeps its SourceTimestamp, so an aggregate can place it.
            if (ServiceResult.IsBad(error) && value.SourceTimestamp == DateTimeUtc.MinValue)
            {
                value = default;
            }
            else
            {
                value = await MonitoredReadAuthorization.RestrictUserWriteMaskAsync(
                    NodeManager, subscriberContext.OperationContext!, node.NodeId, monitoredItem.AttributeId,
                    value, cancellationToken).ConfigureAwait(false);
            }

            (authorization, ServerSystemContext currentContext) = await GetDataChangePermissionAsync(
                snapshot, monitoredItem, requested, cancellationToken).ConfigureAwait(false);
            if (ServiceResult.IsBad(authorization) ||
                !ReferenceEquals(subscriberContext.UserIdentity, currentContext.UserIdentity))
            {
                QueueError(monitoredItem, ServiceResult.IsBad(authorization)
                    ? authorization : new ServiceResult(StatusCodes.BadUserAccessDenied), subscriberContext, emission);
                return;
            }
            QueueValueIfCurrent(monitoredItem, subscriberContext, value, error, emission);
        }

        /// <summary>
        /// Preserves read authorization provenance through the final monitored-item enqueue.
        /// </summary>
        private static void QueueValueIfCurrent(
            ISampledDataChangeMonitoredItem item,
            ServerSystemContext context,
            in DataValue value,
            ServiceResult? error,
            NodeManagerEventSources.SourceEmissionAdmission? sourceEmission = null,
            bool ignoreFilters = false)
        {
            if (MonitoredItemFastPath.TryGetNative(item, out DataChangeMonitoredItem? concreteItem) && context.OperationContext is OperationContext operation)
            {
                concreteItem.QueueValueIfCurrent(
                    operation, value, error, ignoreFilters, sourceEmission: sourceEmission);
            }
            else if (ignoreFilters)
            {
                item.QueueValue(value, error, ignoreFilters: true);
            }
            else
            {
                item.QueueValue(value, error);
            }
        }

        /// <summary>
        /// Applies the monitored item's <see cref="ISampledDataChangeMonitoredItem.IndexRange"/> and
        /// <see cref="ISampledDataChangeMonitoredItem.DataEncoding"/> to the raw snapshot value.
        /// The snapshot <see cref="DataValue"/> is shared across items, so the <see cref="Variant"/>
        /// is cloned before transformation to avoid mutating the shared copy.
        /// </summary>
        private static DataValue ApplyRangeAndEncoding(
            ISystemContext context,
            ISampledDataChangeMonitoredItem monitoredItem,
            in DataValue snapshotValue)
        {
            // Clone the Variant so we do not mutate the shared snapshot value.
            Variant value = snapshotValue.WrappedValue.Copy();

            ServiceResult applyResult = BaseVariableState.ApplyIndexRangeAndDataEncoding(
                context,
                monitoredItem.IndexRange,
                monitoredItem.DataEncoding,
                ref value);

            if (ServiceResult.IsBad(applyResult))
            {
                return new DataValue(
                    Variant.Null,
                    applyResult.StatusCode,
                    snapshotValue.SourceTimestamp,
                    snapshotValue.ServerTimestamp);
            }

            return new DataValue(value, snapshotValue.StatusCode, snapshotValue.SourceTimestamp, snapshotValue.ServerTimestamp);
        }

        /// <summary>
        /// Gets the subscriber's system context for the monitored item: the context shared by all
        /// items of its session, copied once per node manager. Nothing is allocated per item or
        /// notification; a changed identity, epoch or endpoint replaces the shared context, which
        /// also retires the item's cached permission verdicts (they are keyed by the context).
        /// </summary>
        /// <param name="template">The node manager's system context.</param>
        /// <param name="monitoredItem">The monitored item.</param>
        private static ServerSystemContext GetSubscriberContext(
            ServerSystemContext template,
            ISampledDataChangeMonitoredItem monitoredItem)
        {
            // CA2000: the shared context is owned by the session's entry and never disposed by callers.
#pragma warning disable CA2000
            OperationContext context = MonitoredReadAuthorization.GetSubscriberContext(monitoredItem);
#pragma warning restore CA2000
            return context.Execution.GetSystemContext(context, template);
        }

        /// <summary>
        /// Invalidates the permission and context caches for all monitored items belonging
        /// to the specified session. Call this when the session's user identity changes so
        /// that role permissions are re-evaluated on the next data change notification.
        /// </summary>
        /// <param name="sessionId">The NodeId of the session whose identity has changed.</param>
        public void InvalidatePermissionCacheForSession(NodeId sessionId)
        {
            bool invalidated = false;
            foreach (KeyValuePair<uint, ISampledDataChangeMonitoredItem> kvp in m_dataChangeMonitoredItems)
            {
                ISampledDataChangeMonitoredItem monitoredItem = kvp.Value;

                if (monitoredItem?.Session?.Id.Equals(sessionId) == true)
                {
                    if (!invalidated)
                    {
                        Interlocked.Increment(ref m_permissionGeneration);
                        invalidated = true;
                    }
                    uint id = monitoredItem.Id;
                    m_permissionCache.TryRemove(id, out _);
                }
            }

            foreach (KeyValuePair<uint, IEventMonitoredItem> kvp in m_eventMonitoredItems)
            {
                IEventMonitoredItem monitoredItem = kvp.Value;
                if (monitoredItem?.Session?.Id.Equals(sessionId) == true)
                {
                    if (!invalidated)
                    {
                        Interlocked.Increment(ref m_permissionGeneration);
                        invalidated = true;
                    }
                    DropEventPermissionCacheEntries(monitoredItem.Id);
                }
            }
        }

        /// <summary>
        /// The stamp of every cached permission verdict of the node. It moves when the node
        /// invalidates its caches and when the namespace default permissions
        /// (<c>DefaultRolePermissions</c>, <c>DefaultUserRolePermissions</c> or
        /// <c>DefaultAccessRestrictions</c>) change, so every verdict is validated again on its
        /// next use. The defaults are observed through one server-wide counter instead of a
        /// subscription per node, which keeps adding and removing items O(1).
        /// </summary>
        private long PermissionGeneration =>
            Volatile.Read(ref m_permissionGeneration) +
            (DefaultPermissionsVersion.Get(m_server, ref m_defaultPermissionsVersion)?.Value ?? 0);

        /// <summary>
        /// Invalidates an item only while the deleted source still owns its binding.
        /// </summary>
        private void InvalidateDeletedSource(
            uint itemId,
            IMonitoredItem monitoredItem,
            NodeBinding binding,
            NodeManagerGenerationReference generation,
            bool isEvent)
        {
            if (MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? concrete))
            {
                if (concrete.TryMarkDeletedSource(
                    generation, this, binding, itemId, isEvent, out long sourceRevision,
                    out NodeManagerGenerationReference? sourceGeneration))
                {
                    concrete.QueueDeletedSourceStatus(sourceRevision, sourceGeneration, this, binding);
                }
            }
            else if (MonitoredItemBinding.TryGet(monitoredItem, out IMonitoredItemGenerationBinding? legacyBinding) &&
                IsCurrentDeletedSource(itemId, monitoredItem, binding, generation, isEvent))
            {
                legacyBinding.Invalidate(terminal: false);
            }
        }

        /// <summary>
        /// Checks a deleted source without acquiring the monitored-node gate.
        /// </summary>
        internal bool IsCurrentDeletedSource(
            uint itemId,
            IMonitoredItem monitoredItem,
            NodeBinding binding,
            NodeManagerGenerationReference generation,
            bool isEvent)
        {
            if (Volatile.Read(ref m_disposed) ||
                !ReferenceEquals(CaptureNodeBinding(), binding) ||
                !ReferenceEquals(Volatile.Read(ref m_generation), generation) ||
                !generation.TryGetGeneration(out NodeManagerGeneration? currentGeneration) ||
                currentGeneration is null ||
                currentGeneration.Gate.State != NodeManagerGenerationState.Live ||
                (currentGeneration.ForwardingFacade is not null &&
                    (m_server.TryGetSourceGenerationRouting() is not { } sourceRouting ||
                        !sourceRouting.EventSources.TryGetVisibleForwardingFacade(currentGeneration, out _))))
            {
                return false;
            }
            if (isEvent)
            {
                return m_eventMonitoredItems.TryGetValue(itemId, out IEventMonitoredItem? currentEvent) &&
                    ReferenceEquals(currentEvent, monitoredItem) &&
                    ReferenceEquals(CaptureNodeBinding(), binding);
            }
            return m_dataChangeMonitoredItems.TryGetValue(itemId, out ISampledDataChangeMonitoredItem? currentDataChange) &&
                ReferenceEquals(currentDataChange, monitoredItem) &&
                ReferenceEquals(CaptureNodeBinding(), binding);
        }

        private void RenewNodeBinding()
        {
            NodeBinding previous;
            NodeBinding replacement;
            do
            {
                previous = CaptureNodeBinding();
                replacement = new NodeBinding(previous.Node);
            }
            while (!ReferenceEquals(
                Interlocked.CompareExchange(ref m_nodeBinding, replacement, previous), previous));
        }

        /// <summary>
        /// Identifies one assignment of a monitored node and its manager.
        /// </summary>
        internal sealed class NodeBinding(NodeState node)
        {
            /// <summary>
            /// Gets the node captured by this binding.
            /// </summary>
            internal NodeState Node { get; } = node;
        }

        private bool IsInCurrentGeneration(IMonitoredItem monitoredItem)
        {
            if (MonitoredItemBinding.Find(monitoredItem)?.Generation is not { } itemGeneration)
            {
                return true;
            }

            NodeManagerGenerationReference? generation = Generation;
            return generation is null
                ? m_server.TryGetSourceGenerationRouting() is null
                : ReferenceEquals(itemGeneration.RoutingOwner, generation.RoutingOwner);
        }

        private void InvalidatePermissionCaches()
        {
            Interlocked.Increment(ref m_permissionGeneration);
            m_permissionCache.Clear();
            m_eventPermissionCache.Clear();
        }

        /// <summary>
        /// Drops every <see cref="EventPermissionCacheKey"/> entry that
        /// belongs to the specified monitored item id.
        /// </summary>
        private void DropEventPermissionCacheEntries(uint monitoredItemId)
        {
            foreach (KeyValuePair<EventPermissionCacheKey, CachedEventPermission> entry in m_eventPermissionCache)
            {
                if (entry.Key.MonitoredItemId == monitoredItemId)
                {
                    m_eventPermissionCache.TryRemove(entry.Key, out _);
                }
            }
        }


        private readonly ConcurrentDictionary<uint, CachedDataChangePermission> m_permissionCache =
            CreateNodeDictionary<uint, CachedDataChangePermission>();

        private readonly ConcurrentDictionary<EventPermissionCacheKey, CachedEventPermission>
            m_eventPermissionCache = CreateNodeDictionary<EventPermissionCacheKey, CachedEventPermission>();

        /// <summary>
        /// The good event restriction verdicts of the notifier, one per subscriber endpoint.
        /// Created on first use: only event notifiers need it.
        /// </summary>
        private ConditionalWeakTable<EndpointDescription, EventRestrictionVerdictSlot>?
            m_eventRestrictionVerdicts;

        private long m_permissionGeneration;
        private DefaultPermissionsVersion? m_defaultPermissionsVersion;


        /// <summary>
        /// Uses the owner or server template so reporter-specific authority cannot enter a subscriber's context.
        /// </summary>
        private ServerSystemContext GetSubscriberContextTemplate()
        {
            return (NodeManager as AsyncCustomNodeManager)?.SystemContext ??
                m_server.DefaultSystemContext ??
                LazyInitializer.EnsureInitialized(
                    ref m_subscriberContextTemplate,
                    () => new ServerSystemContext(m_server))!;
        }

        /// <summary>
        /// Returns the items an event is delivered to. Until the items change, the events
        /// share one array, so it must not be modified.
        /// </summary>
        internal IEventMonitoredItem[] GetEventItems()
        {
            if (Volatile.Read(ref m_eventItemsExposed))
            {
                return [.. m_eventMonitoredItems.Values];
            }

            IEventMonitoredItem[]? items = Volatile.Read(ref m_eventItems);
            if (items != null)
            {
                return items;
            }

            // Add, Remove and Dispose change the dictionary under the same lock, so the copy
            // cannot miss a concurrent registration.
            lock (m_rebindLock)
            {
                items = m_eventItems;
                if (items == null)
                {
                    items = [.. m_eventMonitoredItems.Values];
                    if (!m_eventItemsExposed)
                    {
                        Volatile.Write(ref m_eventItems, items);
                    }
                }
                return items;
            }
        }

        /// <summary>
        /// Gets the data change items as an array that add and remove replace rather than change,
        /// so every change captures them without a copy, a lock or an enumerator allocation.
        /// Snapshots share the array, so it is never modified.
        /// </summary>
        private DataChangeItemSet GetDataChangeItemSet()
        {
            if (Volatile.Read(ref m_dataChangeItemsExposed))
            {
                return new DataChangeItemSet(m_dataChangeMonitoredItems.ToArray());
            }

            DataChangeItemSet? itemSet = Volatile.Read(ref m_dataChangeItems);
            if (itemSet != null)
            {
                return itemSet;
            }

            // Rebuilt on first use rather than in Add, so attaching many items costs one copy.
            // Add, Remove and Dispose change the dictionary under the same lock, so the copy
            // cannot miss a concurrent registration.
            lock (m_rebindLock)
            {
                itemSet = m_dataChangeItems;
                if (itemSet == null)
                {
                    itemSet = new DataChangeItemSet(
                        m_dataChangeMonitoredItems.IsEmpty ? [] : m_dataChangeMonitoredItems.ToArray());
                    if (!Volatile.Read(ref m_dataChangeItemsExposed))
                    {
                        Volatile.Write(ref m_dataChangeItems, itemSet);
                    }
                }
                return itemSet;
            }
        }

        /// <summary>
        /// The data change items of the node and the attributes a change must read for them.
        /// </summary>
        private sealed class DataChangeItemSet
        {
            public DataChangeItemSet(KeyValuePair<uint, ISampledDataChangeMonitoredItem>[] items)
            {
                Items = items;
                List<uint>? nonValueAttributeIds = null;
                foreach (KeyValuePair<uint, ISampledDataChangeMonitoredItem> kvp in items)
                {
                    ISampledDataChangeMonitoredItem item = kvp.Value;
                    if ((item.MonitoredItemType & MonitoredItemTypeMask.ExternalValueSource) != 0)
                    {
                        continue;
                    }
                    if (item.AttributeId == Attributes.Value)
                    {
                        ReadsValue = true;
                    }
                    else if (nonValueAttributeIds?.Contains(item.AttributeId) != true)
                    {
                        (nonValueAttributeIds ??= []).Add(item.AttributeId);
                    }
                }
                NonValueAttributeIds = nonValueAttributeIds?.ToArray() ?? [];
            }

            /// <summary>
            /// The data change items.
            /// </summary>
            public KeyValuePair<uint, ISampledDataChangeMonitoredItem>[] Items { get; }

            /// <summary>
            /// Whether an item sampled by the node monitors the Value attribute.
            /// </summary>
            public bool ReadsValue { get; }

            /// <summary>
            /// The distinct other attributes that items sampled by the node monitor.
            /// </summary>
            public uint[] NonValueAttributeIds { get; }
        }

        /// <summary>
        /// Takes a snapshot the consumer has finished with, or a new one.
        /// </summary>
        private DataChangeSnapshot RentSnapshot()
        {
            DataChangeSnapshot?[] spares = m_spareSnapshots;
            for (int i = 0; i < spares.Length; i++)
            {
                DataChangeSnapshot? spare = Interlocked.Exchange(ref spares[i], null);
                if (spare != null)
                {
                    return spare;
                }
            }
            return new DataChangeSnapshot();
        }

        /// <summary>
        /// Keeps a delivered snapshot for the next change. The consumer no longer references it,
        /// and clearing it releases the value, the items and the reporter's context it held.
        /// </summary>
        private void ReturnSnapshot(DataChangeSnapshot snapshot)
        {
            snapshot.Context = null!;
            snapshot.SourceEmission = null;
            snapshot.NodeId = default;
            snapshot.Changes = NodeStateChangeMasks.None;
            snapshot.MonitoredItems = [];
            snapshot.HasValueSnapshot = false;
            snapshot.ValueSnapshot = default;
            snapshot.Publication = null;
            snapshot.AttributeSnapshots = null;
            snapshot.SubscriberValueSnapshots = null;
            DataChangeSnapshot?[] spares = m_spareSnapshots;
            for (int i = 0; i < spares.Length; i++)
            {
                if (Interlocked.CompareExchange(ref spares[i], snapshot, null) == null)
                {
                    return;
                }
            }
        }

        private readonly ConcurrentDictionary<uint, ISampledDataChangeMonitoredItem> m_dataChangeMonitoredItems =
            CreateNodeDictionary<uint, ISampledDataChangeMonitoredItem>();
        private DataChangeItemSet? m_dataChangeItems;
        private bool m_dataChangeItemsExposed;
        private readonly ConcurrentDictionary<uint, IEventMonitoredItem> m_eventMonitoredItems =
            CreateNodeDictionary<uint, IEventMonitoredItem>();
        private IEventMonitoredItem[]? m_eventItems;
        private bool m_eventItemsExposed;

        /// <summary>
        /// Delivered snapshots kept for reuse: as many as the channel holds plus the one the
        /// consumer delivers and the one a producer fills.
        /// </summary>
        private readonly DataChangeSnapshot?[] m_spareSnapshots = new DataChangeSnapshot?[k_defaultChannelCapacity + 2];
        private ServerSystemContext? m_subscriberContextTemplate;
        private readonly IServerInternal m_server;
        private readonly NodeManagerMetrics? m_metrics;
        private IAsyncNodeManager m_nodeManager = null!;
        private NodeBinding m_nodeBinding;
        private NodeManagerGenerationReference? m_generation;
        private NodeManagerGenerationReference? m_retirementOwner;
        private readonly TimeProvider m_timeProvider;

        /// <summary>
        /// Creates a per-node table. A node usually has one or two items, its items are
        /// added and removed under the rebind lock and its permission caches see little
        /// write contention, while lookups stay lock free: one lock and a small table
        /// instead of the per-processor locks and counters of the default constructor,
        /// which cost about a kilobyte per dictionary on many-core machines.
        /// </summary>
        /// <typeparam name="TKey">The key type.</typeparam>
        /// <typeparam name="TValue">The value type.</typeparam>
        private static ConcurrentDictionary<TKey, TValue> CreateNodeDictionary<TKey, TValue>()
            where TKey : notnull
        {
            return new ConcurrentDictionary<TKey, TValue>(concurrencyLevel: 1, capacity: 1);
        }

        /// <summary>One logger per logger factory, shared by every monitored node.</summary>
        private static readonly ConditionalWeakTable<ILoggerFactory, ILogger> s_loggers = new();

        private readonly ILogger? m_logger;
        private readonly Channel<INodeNotification> m_channel;
        private readonly Lock m_consumerLock = new();
        private ConsumerLoop? m_consumer;
        private bool m_consumerStopped;
        private readonly bool m_useMultipleConsumers;
        private EventItemDelivery[] m_eventDeliveries = [];

        /// <summary>The event batch of the consumer loop, created with the first event.</summary>
        private EventDelivery[]? m_eventBatch;
        private long m_parallelEventDeliveryBudget;
        private int m_minItemsPerEventDeliveryRange = k_minItemsPerEventDeliveryRange;
        private readonly Lock m_rebindLock = new();

        /// <summary>Created with the first semantic resample request.</summary>
        private ConcurrentQueue<SemanticResample>? m_pendingSemanticResamples;
        private bool m_disposed;
        private bool m_draining;

        /// <summary>
        /// Completes the notification writer and asynchronously waits for all queued
        /// notifications to be delivered. No further notifications can be enqueued.
        /// </summary>
        /// <param name="cancellationToken">Cancels waiting for queued notifications to drain.</param>
        /// <returns>A task that completes when the notification consumer has stopped.</returns>
        public async ValueTask DrainAsync(CancellationToken cancellationToken = default)
        {
            lock (m_rebindLock)
            {
                m_draining = true;
                m_channel.Writer.TryComplete();
            }
            // The channel is complete: a writer that has not started the loop yet fails instead.
            ConsumerLoop? consumer = StopConsumer();
            if (consumer != null)
            {
                await consumer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Drains queued notifications before releasing the consumer resources.
        /// Use <see cref="Dispose()"/> instead to cancel delivery immediately.
        /// </summary>
        /// <remarks>
        /// If a retiring generation still has admitted work, disposal transfers to that generation rather than
        /// waiting for the caller's own admission. The generation's retirement reports the physical cleanup outcome.
        /// </remarks>
        /// <returns>A task that completes after cleanup or after disposal has transferred to a retiring generation.</returns>
        public async ValueTask DisposeAsync()
        {
            if (TryTransferRetiredDisposal())
            {
                return;
            }
            try
            {
                await DrainAsync().ConfigureAwait(false);
            }
            finally
            {
                Dispose();
                GC.SuppressFinalize(this);
            }
        }

        /// <inheritdoc/>
        // Retirement admission must precede derived Dispose(bool) implementations that release resources.
        // TODO: Remove this exception when the analyzer supports guarded virtual-disposal admission.
        [SuppressMessage("Design", "CA1063:Implement IDisposable Correctly",
            Justification = "Retirement admission must run before any derived disposal hook releases resources.")]
        public void Dispose()
        {
            if (TryTransferRetiredDisposal())
            {
                return;
            }
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        private bool TryTransferRetiredDisposal()
        {
            lock (m_rebindLock)
            {
                if (m_disposed)
                {
                    return true;
                }
                if (m_retirementOwner is { } owner)
                {
                    return !owner.TryGetGeneration(out NodeManagerGeneration? retained) ||
                        !retained!.TryEnterRetiredConsumerDisposal(this);
                }
                if (Generation?.RoutingOwner.TryGetGeneration(out NodeManagerGeneration? generation) == true &&
                    generation!.TryDeferDisposal(this))
                {
                    m_retirementOwner = generation.Reference;
                    m_draining = true;
                    return true;
                }
                return false;
            }
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            lock (m_rebindLock)
            {
                if (m_disposed)
                {
                    return;
                }
                if (disposing &&
                    Generation?.RoutingOwner.TryGetGeneration(out NodeManagerGeneration? generation) == true &&
                    generation!.TryDeferDisposal(this))
                {
                    m_retirementOwner ??= generation.Reference;
                    m_draining = true;
                    return;
                }
                m_disposed = true;
                m_draining = true;
                if (disposing)
                {
                    if (Node.OnStateChangedAsync == OnMonitoredNodeChangedAsync)
                    {
                        Node.OnStateChangedAsync = null;
                    }
                    if (Node.OnReportEventAsync == OnReportEventAsync)
                    {
                        Node.OnReportEventAsync = null;
                    }
                    InvalidatePermissionCaches();

                    m_dataChangeMonitoredItems.Clear();
                    m_dataChangeItems = null;
                    m_eventMonitoredItems.Clear();
                    m_eventItems = null;
                }
            }

            if (disposing)
            {
                // Synchronous disposal must not block on an asynchronous delivery callback.
                m_channel.Writer.TryComplete();

                ConsumerLoop? consumer = StopConsumer();
                if (consumer != null)
                {
                    consumer.Cancellation.Cancel();
                    _ = consumer.Task.ContinueWith(
                        static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                        consumer.Cancellation,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }

                while (m_channel.Reader.TryRead(out INodeNotification? pending))
                {
                    Discard(pending);
                }
            }
        }

        /// <summary>
        /// Binds a monitored-item verdict to the effective authorization context that produced it.
        /// </summary>
        /// <param name="Generation">The monitored node's local invalidation generation.</param>
        /// <param name="RolePermissionsVersion">The version of node and user role-permission attributes.</param>
        /// <param name="Node">The current node-state instance, guarding against NodeId reuse.</param>
        /// <param name="NodePermissionVersion">
        /// The <see cref="NodeState.PermissionVersion"/> of <paramref name="Node"/>, which moves when it is removed.
        /// </param>
        /// <param name="RoutingRevision">The address-space routing snapshot used to resolve event nodes.</param>
        /// <param name="Session">The subscription's current owning session.</param>
        /// <param name="Identity">The current effective identity, not merely the principal's display name.</param>
        /// <param name="IdentityGeneration">The session's activation and live-role refresh generation.</param>
        private readonly record struct MonitoredItemPermissionContext(
            long Generation,
            long RolePermissionsVersion,
            NodeState Node,
            long NodePermissionVersion,
            NodeManagerRoutingTable.RoutingSnapshot? RoutingRevision,
            ISession? Session,
            IUserIdentity? Identity,
            long IdentityGeneration)
        {
            /// <summary>
            /// Compares identity references because principal equality does not imply equal effective role grants.
            /// </summary>
            public bool Matches(in MonitoredItemPermissionContext other)
            {
                return Generation == other.Generation &&
                    RolePermissionsVersion == other.RolePermissionsVersion &&
                    ReferenceEquals(Node, other.Node) &&
                    NodePermissionVersion == other.NodePermissionVersion &&
                    ReferenceEquals(RoutingRevision, other.RoutingRevision) &&
                    ReferenceEquals(Session, other.Session) &&
                    ReferenceEquals(Identity, other.Identity) &&
                    IdentityGeneration == other.IdentityGeneration;
            }
        }

        /// <summary>
        /// A good event restriction verdict for one endpoint and the inputs it was computed
        /// with. The namespace metadata node (or its absence) is kept, so metadata linked later
        /// or a read callback attached to one of its defaults later retires the verdict.
        /// </summary>
        private sealed class EventRestrictionVerdict(
            long generation,
            long defaultsGeneration,
            NamespaceMetadataNode? defaults,
            EndpointDescription endpoint,
            AccessRestrictionType? restrictions)
        {
            private readonly MessageSecurityMode m_securityMode = endpoint.SecurityMode;
            private readonly string? m_transport = endpoint.TransportProfileUri;

            public bool Matches(
                long currentGeneration,
                long currentDefaultsGeneration,
                NamespaceMetadataNode? currentDefaults,
                EndpointDescription currentEndpoint,
                AccessRestrictionType? currentRestrictions)
            {
                return generation == currentGeneration &&
                    defaultsGeneration == currentDefaultsGeneration &&
                    ReferenceEquals(defaults, currentDefaults) &&
                    ReferenceEquals(endpoint, currentEndpoint) &&
                    m_securityMode == currentEndpoint.SecurityMode &&
                    string.Equals(m_transport, currentEndpoint.TransportProfileUri, StringComparison.Ordinal) &&
                    restrictions == currentRestrictions;
            }
        }

        /// <summary>
        /// A cached event permission verdict. It is a class because every delivered event reads
        /// one per item, and copying the context out of the cache takes the GC write barrier.
        /// </summary>
        private sealed class CachedEventPermission
        {
            public CachedEventPermission(
                in MonitoredItemPermissionContext context,
                NodeState sourceNode,
                long sourceVersion,
                long addressSpaceVersion,
                ServiceResult result)
            {
                Context = context;
                SourceNode = new WeakReference<NodeState>(sourceNode);
                SourceVersion = sourceVersion;
                AddressSpaceVersion = addressSpaceVersion;
                Result = result;
            }

            public readonly MonitoredItemPermissionContext Context;
            public readonly WeakReference<NodeState> SourceNode;
            public readonly long SourceVersion;
            public readonly long AddressSpaceVersion;
            public readonly ServiceResult Result;
        }

        /// <summary>
        /// A cached data change permission verdict of one item. It is a class, and a changed
        /// verdict replaces the entry, because every node change reads one per item, and copying
        /// a value tuple out of the cache takes the GC write barrier.
        /// </summary>
        private sealed class CachedDataChangePermission(
            long generation,
            ISession? session,
            ServerSystemContext context,
            ServiceResult result,
            MonitoredReadVerdict? read)
        {
            /// <summary>The sum of the permission, role-permission and identity generations.</summary>
            public readonly long Generation = generation;

            /// <summary>The session the verdict was computed for.</summary>
            public readonly ISession? Session = session;

            /// <summary>The subscriber context the verdict was computed with.</summary>
            public readonly ServerSystemContext Context = context;

            /// <summary>The role-permission verdict.</summary>
            public readonly ServiceResult Result = result;

            /// <summary>The good exact-source read verdict, if one may be reused.</summary>
            public readonly MonitoredReadVerdict? Read = read;

            /// <summary>
            /// Returns whether the verdict was computed for the generation, session and context.
            /// </summary>
            public bool Matches(long currentGeneration, ISession? currentSession, ServerSystemContext currentContext)
            {
                return Generation == currentGeneration &&
                    ReferenceEquals(Session, currentSession) &&
                    ReferenceEquals(Context, currentContext);
            }
        }

        /// <summary>
        /// Holds the current event restriction verdict of an endpoint.
        /// </summary>
        private sealed class EventRestrictionVerdictSlot
        {
            public EventRestrictionVerdict? Current;
        }

        private sealed class NotificationFence : INodeNotification
        {
            public NotificationFence(ISystemContext context)
            {
                Context = context;
            }

            public ISystemContext Context { get; }

            /// <summary>
            /// Gets the source emission, which a drain fence never holds.
            /// </summary>
            public NodeManagerEventSources.SourceEmissionAdmission? SourceEmission => null;

            public TaskCompletionSource<bool> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>
    /// Source-generated log messages for MonitoredNode.
    /// </summary>
    internal static partial class MonitoredNodeLog
    {
        /// <summary>
        /// Logs a notification processing error in a monitored-node consumer.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        [LoggerMessage(EventId = ServerEventIds.MonitoredNode + 0, Level = LogLevel.Warning,
            Message = "MonitoredNode2 consumer encountered an error processing a notification.")]
        public static partial void MonitoredNode2ConsumerEncounteredAnErrorProcessing(
            this ILogger logger,
            Exception ex);

        /// <summary>
        /// Logs unexpected termination of a monitored-node consumer.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        [LoggerMessage(EventId = ServerEventIds.MonitoredNode + 1, Level = LogLevel.Error,
            Message = "MonitoredNode2 consumer terminated unexpectedly.")]
        public static partial void MonitoredNode2ConsumerTerminatedUnexpectedly(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs a drain timeout that forces cancellation of additional monitored-node consumers.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        [LoggerMessage(EventId = ServerEventIds.MonitoredNode + 2, Level = LogLevel.Warning,
            Message = "MonitoredNode2 additional consumers did not drain within 5 s; cancelling forcibly.")]
        public static partial void MonitoredNode2AdditionalConsumersDidNotDrainWithin(this ILogger logger);

        /// <summary>
        /// Logs failures of additional monitored-node consumers during shutdown.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        [LoggerMessage(EventId = ServerEventIds.MonitoredNode + 3, Level = LogLevel.Warning,
            Message = "MonitoredNode2 additional consumers faulted during shutdown.")]
        public static partial void MonitoredNode2AdditionalConsumersFaultedDuring(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs a drain timeout that forces cancellation of the monitored-node consumer.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        [LoggerMessage(EventId = ServerEventIds.MonitoredNode + 4, Level = LogLevel.Warning,
            Message = "MonitoredNode2 consumer did not drain within 5 s; cancelling forcibly.")]
        public static partial void MonitoredNode2ConsumerDidNotDrainWithin5(this ILogger logger);

        /// <summary>
        /// Logs a monitored-node consumer failure during shutdown.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic messages.</param>
        /// <param name="ex">The exception that caused the failure.</param>
        [LoggerMessage(EventId = ServerEventIds.MonitoredNode + 5, Level = LogLevel.Warning,
            Message = "MonitoredNode2 consumer faulted during shutdown.")]
        public static partial void MonitoredNode2ConsumerFaultedDuringShutdown(this ILogger logger, Exception ex);

        /// <summary>
        /// Logs that readiness-time event retention dropped old events.
        /// </summary>
        /// <param name="logger">The logger receiving the diagnostic message.</param>
        /// <param name="events">The number of dropped events observed so far.</param>
        /// <param name="deliveries">The number of dropped item deliveries observed so far.</param>
        [LoggerMessage(EventId = ServerEventIds.MonitoredNode + 6, Level = LogLevel.Warning,
            Message = "Readiness event retention overflowed; dropped {Events} event(s) and {Deliveries} item delivery(ies).")]
        public static partial void DeferredEventRetentionOverflow(
            this ILogger logger,
            long events,
            long deliveries);
    }
}
