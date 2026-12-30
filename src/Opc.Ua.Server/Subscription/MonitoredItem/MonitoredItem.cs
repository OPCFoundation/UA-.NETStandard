// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The state and lifecycle shared by the server's data change and event monitored items.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The kind of an item is fixed when it is created: a <see cref="DataChangeMonitoredItem"/>
    /// reports data changes and an <see cref="EventMonitoredItem"/> reports events. Use
    /// <see cref="Create"/> or
    /// <see cref="Restore(IServerInternal, IAsyncNodeManager, NodeHandle, IStoredMonitoredItem, TimeProvider?)"/>
    /// to create the item of the kind its filter or stored state asks for.
    /// </para>
    /// <para>
    /// The class cannot be derived from outside of the server library and both
    /// implementations are sealed, so the members on the data change and event paths are
    /// direct calls.
    /// </para>
    /// </remarks>
    public abstract partial class MonitoredItem : IMonitoredItemGenerationBinding
    {
        /// <summary>
        /// Creates the monitored item of the kind its filter asks for: an
        /// <see cref="EventMonitoredItem"/> for an <see cref="EventFilter"/> and a
        /// <see cref="DataChangeMonitoredItem"/> otherwise.
        /// </summary>
        /// <param name="server">The server used to initialize the instance.</param>
        /// <param name="nodeManager">The node manager used to initialize the instance.</param>
        /// <param name="managerHandle">The manager handle used to initialize the instance.</param>
        /// <param name="subscriptionId">The subscription ID used to initialize the instance.</param>
        /// <param name="id">The ID used to initialize the instance.</param>
        /// <param name="itemToMonitor">The item to monitor used to initialize the instance.</param>
        /// <param name="diagnosticsMasks">The diagnostics masks used to initialize the instance.</param>
        /// <param name="timestampsToReturn">The timestamps to return used to initialize the instance.</param>
        /// <param name="monitoringMode">The monitoring mode used to initialize the instance.</param>
        /// <param name="clientHandle">The client handle used to initialize the instance.</param>
        /// <param name="originalFilter">The original filter used to initialize the instance.</param>
        /// <param name="filterToUse">The filter to use used to initialize the instance.</param>
        /// <param name="range">The range used to initialize the instance.</param>
        /// <param name="samplingInterval">The sampling interval used to initialize the instance.</param>
        /// <param name="queueSize">The queue size used to initialize the instance.</param>
        /// <param name="discardOldest">The discard-oldest flag used to initialize the instance.</param>
        /// <param name="sourceSamplingInterval">The source sampling interval used to initialize the instance.</param>
        /// <param name="createDurable">The create-durable flag used to initialize the instance.</param>
        /// <param name="timeProvider">The time provider used to initialize the instance.</param>
        /// <returns>The new monitored item.</returns>
        public static MonitoredItem Create(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            uint subscriptionId,
            uint id,
            ReadValueId itemToMonitor,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoringMode monitoringMode,
            uint clientHandle,
            MonitoringFilter? originalFilter,
            MonitoringFilter? filterToUse,
            Range? range,
            double samplingInterval,
            uint queueSize,
            bool discardOldest,
            double sourceSamplingInterval,
            bool createDurable = false,
            TimeProvider? timeProvider = null)
        {
            if (originalFilter is EventFilter)
            {
                return new EventMonitoredItem(
                    server, nodeManager, managerHandle, subscriptionId, id, itemToMonitor,
                    diagnosticsMasks, timestampsToReturn, monitoringMode, clientHandle,
                    originalFilter, filterToUse, samplingInterval, queueSize, discardOldest,
                    createDurable, timeProvider);
            }
            return new DataChangeMonitoredItem(
                server, nodeManager, managerHandle, subscriptionId, id, itemToMonitor,
                diagnosticsMasks, timestampsToReturn, monitoringMode, clientHandle,
                originalFilter, filterToUse, range, samplingInterval, queueSize, discardOldest,
                sourceSamplingInterval, createDurable, timeProvider);
        }

        /// <summary>
        /// Restores the monitored item of the kind the stored state records
        /// (<see cref="IStoredMonitoredItem.TypeMask"/>) after a restart.
        /// </summary>
        /// <param name="server">The server owning the persisted queues.</param>
        /// <param name="nodeManager">The node manager owning the source.</param>
        /// <param name="managerHandle">The source handle.</param>
        /// <param name="storedMonitoredItem">The persisted item state.</param>
        /// <param name="timeProvider">The optional time provider.</param>
        /// <returns>The restored monitored item.</returns>
        public static MonitoredItem Restore(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider = null)
        {
            if (storedMonitoredItem == null)
            {
                throw new ArgumentNullException(nameof(storedMonitoredItem));
            }
            if (IsEventTypeMask(storedMonitoredItem.TypeMask))
            {
                return new EventMonitoredItem(server, nodeManager, managerHandle, storedMonitoredItem, timeProvider);
            }
            return new DataChangeMonitoredItem(server, nodeManager, managerHandle, storedMonitoredItem, timeProvider);
        }

        /// <summary>
        /// Restores an unresolved item of the kind the stored state records, without
        /// creating a synthetic manager binding.
        /// </summary>
        internal static MonitoredItem RestoreUnresolved(
            IServerInternal server,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider = null)
        {
            if (storedMonitoredItem == null)
            {
                throw new ArgumentNullException(nameof(storedMonitoredItem));
            }
            if (IsEventTypeMask(storedMonitoredItem.TypeMask))
            {
                return new EventMonitoredItem(server, storedMonitoredItem, timeProvider);
            }
            return new DataChangeMonitoredItem(server, storedMonitoredItem, timeProvider);
        }

        /// <summary>
        /// Restores an item of the kind the stored state records with a source generation
        /// resolved before native registration.
        /// </summary>
        internal static MonitoredItem Restore(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider,
            NodeManagerGeneration sourceGeneration)
        {
            if (storedMonitoredItem == null)
            {
                throw new ArgumentNullException(nameof(storedMonitoredItem));
            }
            if (IsEventTypeMask(storedMonitoredItem.TypeMask))
            {
                return new EventMonitoredItem(
                    server, nodeManager, managerHandle, storedMonitoredItem, timeProvider, sourceGeneration);
            }
            return new DataChangeMonitoredItem(
                server, nodeManager, managerHandle, storedMonitoredItem, timeProvider, sourceGeneration);
        }

        /// <summary>
        /// Whether a stored type mask records an event item.
        /// </summary>
        private protected static bool IsEventTypeMask(int typeMask)
        {
            return (typeMask & MonitoredItemTypeMask.Events) != 0;
        }

        /// <summary>
        /// Initializes the state shared by both kinds of a new item.
        /// </summary>
        private protected MonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            uint subscriptionId,
            uint id,
            ReadValueId itemToMonitor,
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            MonitoringMode monitoringMode,
            uint clientHandle,
            MonitoringFilter? originalFilter,
            MonitoringFilter? filterToUse,
            double samplingInterval,
            uint queueSize,
            bool discardOldest,
            double sourceSamplingInterval,
            bool createDurable,
            TimeProvider? timeProvider,
            NodeManagerGeneration? sourceGeneration,
            int monitoredItemType)
        {
            m_logger = GetSharedLogger(server);
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;

            Initialize();

            m_server = server;
            SetNodeManager(nodeManager, sourceGeneration);
            ManagerHandle = managerHandle;
            SourceMetadata = CaptureSourceMetadata(server, nodeManager, managerHandle);
            SubscriptionId = subscriptionId;
            Id = id;
            NodeId = itemToMonitor.NodeId;
            AttributeId = itemToMonitor.AttributeId;
            DiagnosticsMasks = diagnosticsMasks;
            m_timestampsToReturn = timestampsToReturn;
            MonitoringMode = monitoringMode;
            ClientHandle = clientHandle;
            Filter = originalFilter;
            m_filterToUse = filterToUse;
            m_samplingInterval = samplingInterval;
            QueueSize = queueSize;
            m_discardOldest = discardOldest;
            m_sourceSamplingInterval = (int)sourceSamplingInterval;
            m_nextSamplingTime = m_timeProvider.GetTimestampMilliseconds();
            m_monitoredItemQueueFactory = m_server.MonitoredItemQueueFactory;
            m_subscriptionStore = m_server.SubscriptionStore;
            IsDurable = createDurable;
            MonitoredItemType = monitoredItemType;

            if (!m_monitoredItemQueueFactory.SupportsDurableQueues && IsDurable)
            {
                m_logger.DurableSubscriptionWasCreateButNoMonitoredItemQueueFactory(id, subscriptionId);
                throw new ServiceResultException(StatusCodes.BadInternalError);
            }
        }

        /// <summary>
        /// Restores the state shared by both kinds of a persisted item with an optional real
        /// source binding.
        /// </summary>
        private protected MonitoredItem(
            IServerInternal server,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider,
            IAsyncNodeManager? nodeManager,
            NodeHandle? managerHandle,
            NodeManagerGeneration? sourceGeneration)
        {
            if (storedMonitoredItem == null)
            {
                throw new ArgumentNullException(nameof(storedMonitoredItem));
            }
            m_logger = GetSharedLogger(server);
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;

            Initialize();

            m_server = server;
            if (nodeManager is not null)
            {
                if (storedMonitoredItem.IsDetached ||
                    storedMonitoredItem is IStoredMonitoredItemInvalidation { IsTerminal: true })
                {
                    m_slot = (sourceGeneration ?? NodeManagerEventSources.GetSourceGeneration(server, nodeManager)).Slot;
                }
                else
                {
                    SetNodeManager(nodeManager, sourceGeneration);
                }
            }
            else
            {
                m_slot = NodeManagerGenerationRegistry.Of(server).GetOwnerlessSlot();
            }
            ManagerHandle = Generation is null ? null : managerHandle;
            SubscriptionId = storedMonitoredItem.SubscriptionId;
            Id = storedMonitoredItem.Id;
            NodeId = storedMonitoredItem.NodeId;
            AttributeId = storedMonitoredItem.AttributeId;
            DiagnosticsMasks = storedMonitoredItem.DiagnosticsMasks;
            m_timestampsToReturn = storedMonitoredItem.TimestampsToReturn;
            MonitoringMode = storedMonitoredItem.MonitoringMode;
            ClientHandle = storedMonitoredItem.ClientHandle;
            Filter = storedMonitoredItem.OriginalFilter;
            m_filterToUse = storedMonitoredItem.FilterToUse;
            m_samplingInterval = storedMonitoredItem.SamplingInterval;
            QueueSize = storedMonitoredItem.QueueSize;
            m_discardOldest = storedMonitoredItem.DiscardOldest;
            m_sourceSamplingInterval = storedMonitoredItem.SourceSamplingInterval;
            m_nextSamplingTime = m_timeProvider.GetTimestampMilliseconds();
            m_monitoredItemQueueFactory = m_server.MonitoredItemQueueFactory;
            m_subscriptionStore = m_server.SubscriptionStore;
            IsDurable = storedMonitoredItem.IsDurable;
            MonitoredItemType = storedMonitoredItem.TypeMask;

            lock (m_lock)
            {
                m_isTerminal = (storedMonitoredItem as IStoredMonitoredItemInvalidation)?.IsTerminal ?? false;
                SetLostNodeState(storedMonitoredItem.IsDeleted);
            }
        }

        /// <summary>
        /// Completes the restore of the queues: notifications that were queued before the
        /// restart are still owed to the client, so the item is ready without waiting for the
        /// next change.
        /// </summary>
        /// <remarks>
        /// Only a reporting item delivers them and triggers its linked items with them: the
        /// queue of a sampling item keeps its samples until it is triggered itself, so it
        /// holds nothing new since the restart.
        /// </remarks>
        private protected void CompleteRestore(int itemsInQueue)
        {
            ServerUtils.ReportCreateMonitoredItem(
                NodeId,
                Id,
                m_samplingInterval,
                QueueSize,
                m_discardOldest,
                FilterToUse!,
                MonitoringMode);

            if (itemsInQueue > 0)
            {
                m_readyToPublish = true;
                m_readyToTrigger = MonitoringMode == MonitoringMode.Reporting;
            }
        }

        /// <summary>
        /// Sets private members to default values.
        /// </summary>
        private protected void Initialize()
        {
            m_server = null!;
            m_nodeManager = null;
            Generation = null;
            ManagerHandle = null;
            SubscriptionId = 0;
            Id = 0;
            NodeId = default;
            AttributeId = 0;
            ClientHandle = 0;
            MonitoringMode = MonitoringMode.Disabled;
            m_samplingInterval = 0;
            QueueSize = 0;
            m_discardOldest = true;
            Filter = null!;
            m_readyToPublish = false;
            m_readyToTrigger = false;
            m_sourceSamplingInterval = 0;
            m_samplingError = ServiceResult.Good;
            m_resendData = false;
        }

        /// <summary>
        /// The currently bound node manager, or null while the item is unresolved.
        /// </summary>
        public IAsyncNodeManager? NodeManager
        {
            get => m_nodeManager;
            private set => SetNodeManager(value, null);
        }

        /// <summary>
        /// Gets the non-owning identity of the generation currently bound to this monitored item.
        /// </summary>
        internal NodeManagerGenerationReference? Generation { get; private set; }

        /// <summary>
        /// Gets the metadata snapshot of the source node captured when the item was created or last rebound, which
        /// lets a detached item be modified after its source node left the address space.
        /// </summary>
        internal SourceMetadataSnapshot? SourceMetadata { get; private set; }

        /// <summary>
        /// Sets the lost-node status and updates slot ownership while the item lock is held.
        /// </summary>
        private protected void SetLostNodeState(bool isDeleted)
        {
            m_isDeleted = isDeleted;
            if (!isDeleted)
            {
                m_pendingDeletedSourceStatus = false;
            }

            UpdateUnresolvedOwnership();
        }

        /// <summary>
        /// Updates the stable slot's unresolved set while the item lock is held.
        /// </summary>
        private protected void UpdateUnresolvedOwnership()
        {
            if (m_subscriptionOwnership == SubscriptionOwnership.Bound &&
                !m_isDisposed &&
                !m_isTerminal &&
                (Generation is null || m_isDeleted))
            {
                m_slot.UnresolvedItems[this] = m_subscription!;
            }
            else
            {
                m_slot.UnresolvedItems.TryRemove(this, out _);
            }
        }

        /// <inheritdoc/>
        public bool IsSourceUnavailable
        {
            get
            {
                lock (m_lock)
                {
                    return Generation is null || m_isTerminal;
                }
            }
        }

        /// <inheritdoc/>
        public bool IsDeleted
        {
            get
            {
                lock (m_lock)
                {
                    return m_isDeleted;
                }
            }
        }

        /// <summary>
        /// The handle assigned by the bound node manager, or null while the item is unresolved.
        /// </summary>
        public NodeHandle? ManagerHandle { get; private set; }

        /// <summary>
        /// The identifier for the subscription that owns the monitored item.
        /// </summary>
        public uint SubscriptionId { get; private set; }

        /// <summary>
        /// A bit mask that indicates what the monitored item is.
        /// </summary>
        /// <remarks>
        /// Predefined bits are defined by the MonitoredItemTypeMasks class.
        /// NodeManagers may use the remaining bits.
        /// </remarks>
        public int MonitoredItemType { get; private init; }

        /// <summary>
        /// Returns true if the item is ready to publish.
        /// </summary>
        public bool IsReadyToPublish
        {
            get
            {
                if (MonitoringMode == MonitoringMode.Disabled ||
                    (MonitoringMode != MonitoringMode.Reporting && !m_triggered) ||
                    IsReadinessPending())
                {
                    return false;
                }

                // check if aggregate interval has passed.
                if (AggregateFilter?.HasEndTimePassed(DateTime.UtcNow) == true)
                {
                    return true;
                }

                // check if not ready to publish in case it doesn't ResendData
                if (!m_readyToPublish)
                {
                    return false;
                }

                // check if it has been triggered.
                if (m_triggered)
                {
                    return true;
                }

                // events are exception based and are not sampled (Part 4, 5.13.1.2), so a
                // requested sampling interval must not hold back their delivery.
                if (m_sourceSamplingInterval == 0 &&
                    (MonitoredItemType & MonitoredItemTypeMask.Events) == 0)
                {
                    // re-queue if too little time has passed since the last publish, in case it doesn't ResendData
                    long now = m_timeProvider.GetTimestampMilliseconds();

                    if (m_nextSamplingTime > now)
                    {
                        return false;
                    }
                }
                return true;
            }
        }

        /// <summary>
        /// Gets or Sets a value indicating whether the item is ready to trigger in case it has some linked items.
        /// </summary>
        public bool IsReadyToTrigger
        {
            get
            {
                // only allow to trigger if sampling or reporting.
                if (MonitoringMode == MonitoringMode.Disabled || IsReadinessPending())
                {
                    return false;
                }

                return Volatile.Read(ref m_readyToTrigger);
            }
            set
            {
                lock (m_lock)
                {
                    m_readyToTrigger = value;
                }
            }
        }

        /// <inheritdoc/>
        public bool IsResendData => !IsReadinessPending() && Volatile.Read(ref m_resendData);

        /// <inheritdoc/>
        public void SetupResendDataTrigger()
        {
            lock (m_lock)
            {
                if (MonitoringMode == MonitoringMode.Reporting &&
                    (MonitoredItemType & MonitoredItemTypeMask.DataChange) != 0)
                {
                    m_resendData = true;
                    SignalReady();
                }
            }
        }

        void IMonitoredItemGenerationBinding.RestoreResendDataTrigger(bool resendData)
        {
            lock (m_lock)
            {
                m_resendData = resendData;
                if (resendData)
                {
                    SignalReady();
                }
                else
                {
                    // a rolled-back resend may have signalled ready to report.
                    InvalidateReadiness();
                }
            }
        }

        /// <inheritdoc/>
        public bool IsReadySignaling => true;

        /// <inheritdoc/>
        public bool HasPendingNotifications =>
            !IsReadinessPending() &&
            (Volatile.Read(ref m_readyToPublish) ||
                Volatile.Read(ref m_readyToTrigger) ||
                Volatile.Read(ref m_resendData) ||
                // an aggregate becomes ready when its processing interval ends, without a new value.
                AggregateFilter != null);

        /// <summary>
        /// Re-signals retained samples after this exact bound generation finishes initialization.
        /// </summary>
        /// <param name="generation">The generation whose readiness policy was released.</param>
        internal void CompleteReadiness(NodeManagerGeneration generation)
        {
            lock (m_lock)
            {
                if (!m_isDisposed &&
                    IsBoundToGeneration(generation) &&
                    (m_readyToPublish || m_readyToTrigger || m_resendData || AggregateFilter is not null))
                {
                    SignalReady();
                }
            }
        }

        /// <inheritdoc/>
        public bool TryAcquireReadySignal()
        {
            return Interlocked.CompareExchange(ref m_readySignal, 1, 0) == 0;
        }

        /// <inheritdoc/>
        public void ReleaseReadySignal()
        {
            Interlocked.Exchange(ref m_readySignal, 0);
        }

        /// <summary>
        /// Tells the owning subscription that the item has something to report, unless it
        /// was told already and has not looked at the item since. Called after the ready
        /// flags were set, while holding <c>m_lock</c>.
        /// </summary>
        private protected void SignalReady()
        {
            // the compare-exchange is a full fence: the flags set before it are visible to a
            // subscription that releases the signal and then checks the flags again.
            if (!IsReadinessPending() &&
                m_subscription is IMonitoredItemReadySink sink &&
                Interlocked.CompareExchange(ref m_readySignal, 1, 0) == 0)
            {
                sink.OnMonitoredItemReady(this, Id, IsReadyToReportNow());
            }
        }

        /// <summary>
        /// Tells the owning subscription that a ready-to-report flag this item signalled
        /// earlier may no longer hold, so its next publish-timer pass checks every candidate.
        /// Called while holding <c>m_lock</c> after a change that can take readiness back.
        /// </summary>
        private protected void InvalidateReadiness()
        {
            (m_subscription as IMonitoredItemReadySink)?.OnMonitoredItemReadinessInvalidated();
        }

        /// <summary>
        /// Whether the subscription would report this item now: the REPORTING case of the
        /// subscription's readiness rule, decided while the writer has the item in its cache.
        /// <c>false</c> for every state the subscription has to look at itself (other modes,
        /// aggregates, a sampling deadline still ahead). Called while holding <c>m_lock</c>.
        /// </summary>
        private protected bool IsReadyToReportNow()
        {
            if (MonitoringMode != MonitoringMode.Reporting || AggregateFilter != null)
            {
                return false;
            }

            if (m_resendData)
            {
                return true;
            }

            if (!m_readyToPublish)
            {
                return false;
            }

            if (m_triggered ||
                m_sourceSamplingInterval != 0 ||
                (MonitoredItemType & MonitoredItemTypeMask.Events) != 0)
            {
                return true;
            }

            // the deadline only passes: an item ready now stays ready until it publishes.
            return m_nextSamplingTime <= m_timeProvider.GetTimestampMilliseconds();
        }

        /// <summary>
        /// Sets a flag indicating that the item has been triggered and should publish.
        /// </summary>
        public bool SetTriggered()
        {
            lock (m_lock)
            {
                if (m_readyToPublish)
                {
                    m_logger.SetTriggeredId(Id, SubscriptionId);
                    m_triggered = true;
                    return true;
                }
            }

            return false;
        }

        /// <inheritdoc/>
        public bool IsDisposed
        {
            get
            {
                lock (m_lock)
                {
                    return m_isDisposed;
                }
            }
        }

        /// <inheritdoc/>
        void IMonitoredItemGenerationBinding.DeferDisposal()
        {
            lock (m_lock)
            {
                if (!m_isDisposed)
                {
                    m_deferredDisposalCount++;
                }
            }
        }

        /// <inheritdoc/>
        void IMonitoredItemGenerationBinding.CompleteDeferredDisposal()
        {
            bool dispose;
            lock (m_lock)
            {
                if (m_deferredDisposalCount == 0)
                {
                    return;
                }
                m_deferredDisposalCount--;
                dispose = m_deferredDisposalCount == 0 && m_disposalRequested;
            }
            if (dispose)
            {
                Dispose();
            }
        }

        /// <inheritdoc/>
        public bool IsRemoved
        {
            get
            {
                lock (m_lock)
                {
                    return m_subscriptionOwnership == SubscriptionOwnership.Released;
                }
            }
        }

        /// <inheritdoc/>
        void IMonitoredItemGenerationBinding.Invalidate(bool terminal)
        {
            Invalidate(terminal);
        }

        /// <summary>
        /// Marks a node deleted only if the expected generation still owns the item.
        /// </summary>
        /// <param name="generation">The generation that reported the deletion.</param>
        /// <param name="owner">The monitored-node owner that reported the deletion.</param>
        /// <param name="binding">The captured monitored-node binding.</param>
        /// <param name="itemId">The captured item identifier.</param>
        /// <param name="isEvent">Whether the owner captured an event item.</param>
        /// <param name="sourceRevision">The marked source's binding revision.</param>
        /// <param name="sourceGeneration">The marked source's generation, if bound.</param>
        /// <returns>Whether a new lost-node notification needs to be queued.</returns>
        internal bool TryMarkDeletedSource(
            NodeManagerGenerationReference generation,
            MonitoredNode2 owner,
            MonitoredNode2.NodeBinding binding,
            uint itemId,
            bool isEvent,
            out long sourceRevision,
            out NodeManagerGenerationReference? sourceGeneration)
        {
            lock (m_lock)
            {
                sourceRevision = m_sourceRevision;
                sourceGeneration = Generation;
                if (m_isDisposed ||
                    !owner.IsCurrentDeletedSource(itemId, this, binding, generation, isEvent) ||
                    (Generation is { } current && !ReferenceEquals(current.RoutingOwner, generation.RoutingOwner)))
                {
                    return false;
                }
                if (m_isDeleted)
                {
                    SetLostNodeState(isDeleted: true);
                    return m_pendingDeletedSourceStatus;
                }
                // Keep the provisional change local until the owner binding is checked again.
                m_isDeleted = true;
                if (!owner.IsCurrentDeletedSource(itemId, this, binding, generation, isEvent))
                {
                    m_isDeleted = false;
                    return false;
                }
                OnSourceLost(StatusCodes.BadNodeIdUnknown);
                UpdateUnresolvedOwnership();
                m_pendingDeletedSourceStatus = true;
                return true;
            }
        }

        /// <summary>
        /// Queues a marked deletion only while the same source remains lost.
        /// </summary>
        /// <param name="sourceRevision">The marked source's binding revision.</param>
        /// <param name="sourceGeneration">The marked source's generation, if bound.</param>
        /// <param name="owner">The monitored-node owner that reported the deletion.</param>
        /// <param name="binding">The captured monitored-node binding.</param>
        internal void QueueDeletedSourceStatus(
            long sourceRevision,
            NodeManagerGenerationReference? sourceGeneration,
            MonitoredNode2 owner,
            MonitoredNode2.NodeBinding binding)
        {
            lock (m_lock)
            {
                bool released = Generation is null &&
                    sourceGeneration is not null &&
                    ReferenceEquals(m_releasedGeneration, sourceGeneration);
                if (!m_isDisposed &&
                    m_isDeleted &&
                    m_pendingDeletedSourceStatus &&
                    m_sourceRevision == sourceRevision &&
                    (ReferenceEquals(Generation, sourceGeneration) ||
                        released) &&
                    (released || ReferenceEquals(owner.CaptureNodeBinding(), binding)))
                {
                    QueueNodeIdUnknown();
                }
            }
        }

        /// <inheritdoc/>
        public bool IsTerminal
        {
            get
            {
                lock (m_lock)
                {
                    return m_isTerminal;
                }
            }
        }

        /// <summary>
        /// Records the lost-node state without repeating its initial status notification.
        /// </summary>
        /// <param name="terminal">Whether future adoption is forbidden.</param>
        private protected void Invalidate(bool terminal)
        {
            lock (m_lock)
            {
                if (MarkDeleted(terminal))
                {
                    QueueNodeIdUnknown();
                }
            }
        }

        /// <summary>
        /// Records the lost-node state while the item lock is held.
        /// </summary>
        /// <param name="terminal">Whether future adoption is forbidden.</param>
        /// <returns>Whether this is the first report of the lost node.</returns>
        private protected bool MarkDeleted(bool terminal)
        {
            m_isTerminal |= terminal;
            if (m_isDeleted)
            {
                SetLostNodeState(isDeleted: true);
                return false;
            }
            OnSourceLost(StatusCodes.BadNodeIdUnknown);
            SetLostNodeState(isDeleted: true);
            return true;
        }

        /// <inheritdoc/>
        bool IMonitoredItemGenerationBinding.TryClearSource(long sourceRevision)
        {
            return ClearSource(sourceRevision);
        }

        /// <inheritdoc/>
        bool IMonitoredItemGenerationBinding.TryInvalidateSource(long sourceRevision, bool terminal)
        {
            lock (m_lock)
            {
                if (sourceRevision != m_sourceRevision || Generation is not null)
                {
                    return false;
                }
                ClearSource(sourceRevision);
                Invalidate(terminal);
                return true;
            }
        }

        /// <inheritdoc/>
        bool IMonitoredItemGenerationBinding.TryInvalidateRejectedSource(
            long sourceRevision,
            long settingsRevision,
            OperationContext subscriber)
        {
            // as for a publish, the lock of the subscription comes before the one of the item.
            return Opc.Ua.Server.Subscription.Resolve(Volatile.Read(ref m_subscription)) is { } subscription
                ? subscription.TryRunFor(subscriber, InvalidateUnmodified)
                : ReferenceEquals(Session, subscriber.Session) && InvalidateUnmodified();

            bool InvalidateUnmodified()
            {
                lock (m_lock)
                {
                    return settingsRevision == m_settingsRevision &&
                        ((IMonitoredItemGenerationBinding)this).TryInvalidateSource(sourceRevision, terminal: false);
                }
            }
        }

        /// <inheritdoc/>
        bool IMonitoredItemGenerationBinding.TryInvalidateRetiredSource(
            long sourceRevision,
            NodeManagerGenerationReference generation)
        {
            lock (m_lock)
            {
                if (sourceRevision != m_sourceRevision ||
                    !ReferenceEquals(Generation, generation) ||
                    !generation.TryGetGeneration(out NodeManagerGeneration? retiredGeneration) ||
                    retiredGeneration is null ||
                    retiredGeneration.Gate.State != NodeManagerGenerationState.Retiring ||
                    !retiredGeneration.IsQuiescent)
                {
                    return false;
                }
                ClearSource(sourceRevision);
                Invalidate(terminal: true);
                return true;
            }
        }

        /// <summary>
        /// Clears native ownership while preserving the binding's revision and lost-node state.
        /// </summary>
        private protected bool ClearSource(long sourceRevision)
        {
            lock (m_lock)
            {
                if (sourceRevision != m_sourceRevision)
                {
                    return false;
                }
                OnSourceLost(StatusCodes.BadInvalidState);
                if (Generation?.TryGetGeneration(out NodeManagerGeneration? previous) == true)
                {
                    previous!.MonitoredItems.TryRemove(this, out _);
                }
                if (Generation is not null)
                {
                    m_releasedGeneration = Generation;
                }
                m_nodeManager = null;
                Generation = null;
                ManagerHandle = null;
                UpdateUnresolvedOwnership();
                return true;
            }
        }

        /// <inheritdoc/>
        void IMonitoredItemGenerationBinding.EnsureLostNodeNotification()
        {
            lock (m_lock)
            {
                if (m_isDeleted)
                {
                    QueueNodeIdUnknown();
                }
            }
        }

        /// <inheritdoc/>
        long IMonitoredItemGenerationBinding.SettingsRevision
        {
            get
            {
                lock (m_lock)
                {
                    return m_settingsRevision;
                }
            }
        }

        /// <inheritdoc/>
        long IMonitoredItemGenerationBinding.SourceRevision
        {
            get
            {
                lock (m_lock)
                {
                    return m_sourceRevision;
                }
            }
        }

        /// <inheritdoc/>
        MonitoredItemSourceSnapshot IMonitoredItemGenerationBinding.CaptureSource()
        {
            lock (m_lock)
            {
                return new MonitoredItemSourceSnapshot(
                    Generation, ManagerHandle, m_sourceRevision, m_releasedGeneration);
            }
        }

        /// <inheritdoc/>
        bool IMonitoredItemGenerationBinding.TryBindSource(
            long sourceRevision,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            out long boundRevision,
            MonitoredItemAdoption? adoption)
        {
            return BindSource(nodeManager, managerHandle, sourceRevision, out boundRevision, adoption: adoption);
        }

        /// <summary>
        /// Binds a native source using the generation resolved before registration.
        /// </summary>
        internal bool TryBindSource(
            long sourceRevision,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            NodeManagerGeneration sourceGeneration,
            out long boundRevision)
        {
            return BindSource(nodeManager, managerHandle, sourceRevision, out boundRevision, sourceGeneration);
        }

        /// <summary>
        /// Atomically validates and installs one prepared native source binding.
        /// </summary>
        private protected bool BindSource(
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            long sourceRevision,
            out long boundRevision,
            NodeManagerGeneration? sourceGeneration = null,
            MonitoredItemAdoption? adoption = null)
        {
            SourceMetadataSnapshot? metadata = CaptureSourceMetadata(m_server, nodeManager, managerHandle);
            lock (m_lock)
            {
                boundRevision = m_sourceRevision;
                if (sourceRevision != m_sourceRevision ||
                    (adoption?.SettingsRevision is { } settingsRevision && settingsRevision != m_settingsRevision))
                {
                    return false;
                }
                if (m_isDisposed || m_subscriptionOwnership == SubscriptionOwnership.Released)
                {
                    throw new ServiceResultException(StatusCodes.BadMonitoredItemIdInvalid);
                }
                if (m_isTerminal)
                {
                    throw new InvalidOperationException("A terminal monitored item cannot be rebound.");
                }
                NodeManagerGeneration generation = SetNodeManager(nodeManager, sourceGeneration);
                ManagerHandle = managerHandle;
                SourceMetadata = metadata;
                SetLostNodeState(isDeleted: false);
                OnSourceBound();
                boundRevision = m_sourceRevision = unchecked(m_sourceRevision + 1);
                if (adoption is not null)
                {
                    adoption.SourceRevision = boundRevision;
                    adoption.Generation = generation;
                }
                return true;
            }
        }

        /// <summary>
        /// Gets the original client filter before server-side revision.
        /// </summary>
        public MonitoringFilter? Filter { get; private protected set; }

        /// <summary>
        /// The session that owns the monitored item.
        /// </summary>
        /// <remarks>
        /// Read without the item lock. The data-change fan-out reads this
        /// several times per item and value, and each locked round trip
        /// serialized the item's cache misses (about 9 % of server CPU per
        /// notification at load). Taking the lock gave callers no snapshot
        /// either, because it was released before they used the result.
        /// </remarks>
        public ISession Session => Volatile.Read(ref m_subscription)?.Session!;

        /// <summary>
        /// The monitored items owner identity.
        /// </summary>
        /// <remarks>
        /// Read without the item lock, see <see cref="Session"/>.
        /// </remarks>
        public IUserIdentity EffectiveIdentity
            => Volatile.Read(ref m_subscription)?.EffectiveIdentity!;

        /// <summary>
        /// The identifier for the item that is unique within the server.
        /// </summary>
        public uint Id { get; private set; }

        /// <summary>
        /// The identifier for the client handle assigned to the monitored item.
        /// </summary>
        public uint ClientHandle { get; private protected set; }

        /// <summary>
        /// The node id being monitored.
        /// </summary>
        public NodeId NodeId { get; private set; }

        /// <summary>
        /// The attribute being monitored.
        /// </summary>
        public uint AttributeId { get; private set; }

        /// <summary>
        /// The current monitoring mode for the item
        /// </summary>
        public MonitoringMode MonitoringMode { get; private set; }

        /// <summary>
        /// The sampling interval for the item.
        /// </summary>
        public double SamplingInterval
        {
            get
            {
                lock (m_lock)
                {
                    return m_samplingInterval;
                }
            }
        }

        /// <summary>
        /// The queue size for the item.
        /// </summary>
        public uint QueueSize { get; private protected set; }

        /// <summary>
        /// The diagnostics masks to use when collecting notifications for the item.
        /// </summary>
        public DiagnosticsMasks DiagnosticsMasks { get; private protected set; }

        /// <summary>
        /// Gets or initializes whether values are supplied by an external source instead of stack sampling.
        /// </summary>
        internal bool UsesExternalValueSource
        {
            get => (MonitoredItemType & MonitoredItemTypeMask.ExternalValueSource) != 0;
            init => MonitoredItemType = value
                ? MonitoredItemType | MonitoredItemTypeMask.ExternalValueSource
                : MonitoredItemType & ~MonitoredItemTypeMask.ExternalValueSource;
        }

        /// <summary>
        /// Sets an error that occured in the sampling group.
        /// </summary>
        /// <remarks>
        /// The sampling group or node manager that owns the item may call this to indicate that
        /// a fatal error occurred which means the item will no longer receive any data updates.
        /// This error state can be cleared by calling this method and passing in ServiceResult.Good.
        /// </remarks>
        public void SetSamplingError(ServiceResult error)
        {
            lock (m_lock)
            {
                m_samplingError = error ?? ServiceResult.Good;
            }
        }

        /// <summary>
        /// Returns the result after creating the monitor item.
        /// </summary>
        public ServiceResult GetCreateResult(out MonitoredItemCreateResult result)
        {
            lock (m_lock)
            {
                result = new MonitoredItemCreateResult
                {
                    MonitoredItemId = Id,
                    RevisedSamplingInterval = m_samplingInterval,
                    RevisedQueueSize = QueueSize,
                    StatusCode = StatusCodes.Good
                };

                if (ServiceResult.IsBad(m_samplingError))
                {
                    result.StatusCode = m_samplingError!.Code;
                }

                return m_samplingError!;
            }
        }

        /// <summary>
        /// Returns the result after modifying the monitor item.
        /// </summary>
        public ServiceResult GetModifyResult(out MonitoredItemModifyResult result)
        {
            lock (m_lock)
            {
                result = new MonitoredItemModifyResult
                {
                    RevisedSamplingInterval = m_samplingInterval,
                    RevisedQueueSize = QueueSize,
                    StatusCode = StatusCodes.Good
                };

                if (ServiceResult.IsBad(m_samplingError))
                {
                    result.StatusCode = m_samplingError!.Code;
                }

                return m_samplingError!;
            }
        }

        /// <summary>
        /// Revises unresolved attributes against server policy without racing source adoption or disposal.
        /// </summary>
        internal (ServiceResult? Error, MonitoringFilterResult? FilterResult) ModifyUnresolvedAttributes(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemModifyRequest request,
            ServerConfiguration configuration)
        {
            // The publishing interval takes the subscription lock. Read it before the item
            // lock: every other path takes the subscription lock first and the item lock
            // second, so reading it under the item lock deadlocks against them.
            double? publishingInterval = SubscriptionCallback is ISubscription owner
                ? owner.PublishingInterval : null;
            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    return (StatusCodes.BadMonitoredItemIdInvalid, null);
                }
                if (Generation is not null && !m_isTerminal)
                {
                    return (StatusCodes.BadInvalidState, null);
                }
                MonitoringParameters parameters = request.RequestedParameters;
                NodeState? metadata = SourceMetadata?.ToNodeState();
                if (metadata is null && !parameters.Filter.IsNull)
                {
                    return (StatusCodes.BadMonitoredItemFilterUnsupported, null);
                }
                double defaultInterval = publishingInterval ?? SamplingInterval;
                double samplingInterval = SubscriptionManager.CalculateRevisedSamplingInterval(
                    parameters.SamplingInterval, defaultInterval, metadata, AttributeId,
                    configuration.MinSupportedSamplingInterval);
                uint queueSize = SubscriptionManager.CalculateRevisedQueueSize(
                    IsDurable, parameters.QueueSize, (uint)configuration.MaxNotificationQueueSize,
                    (uint)configuration.MaxDurableNotificationQueueSize);
                AsyncCustomNodeManager.ValidateMonitoringFilterResult validated =
                    MonitoredItemFilterValidation.Validate(
                        m_server, new ServerSystemContext(m_server, context), metadata, AttributeId, parameters.Filter);
                if (StatusCode.IsBad(validated.StatusCode))
                {
                    return (validated.StatusCode, validated.FilterResult);
                }
                if (validated.FilterToUse is ServerAggregateFilter aggregate)
                {
                    MonitoredItemFilterValidation.ReviseDefaultAggregate(
                        m_server, samplingInterval, queueSize, aggregate);
                    validated.FilterResult = MonitoredItemFilterValidation.CreateAggregateResult(aggregate);
                }
                ServiceResult? error = ModifyAttributes(
                    context.DiagnosticsMask, timestampsToReturn, parameters.ClientHandle,
                    validated.FilterToUse, validated.FilterToUse, validated.Range, samplingInterval,
                    queueSize, parameters.DiscardOldest);
                return (error, validated.FilterResult);
            }
        }

        /// <summary>
        /// Updates the sampling interval for an item.
        /// </summary>
        public void SetSamplingInterval(double samplingInterval)
        {
            lock (m_lock)
            {
                if (samplingInterval == -1)
                {
                    return;
                }

                // subtract the previous sampling interval.
                long oldSamplingInterval = (long)m_samplingInterval;

                if (oldSamplingInterval < m_nextSamplingTime)
                {
                    m_nextSamplingTime -= oldSamplingInterval;
                }

                m_samplingInterval = samplingInterval;

                // calculate the next sampling interval.
                long newSamplingInterval = (long)m_samplingInterval;

                if (m_samplingInterval > 0)
                {
                    m_nextSamplingTime += newSamplingInterval;
                }
                else
                {
                    m_nextSamplingTime = 0;
                }

                // a later deadline takes back a ready to report signalled earlier.
                InvalidateReadiness();
            }
        }

        /// <summary>
        /// Changes the monitoring mode for the item.
        /// </summary>
        public MonitoringMode SetMonitoringMode(MonitoringMode monitoringMode)
        {
            lock (m_lock)
            {
                MonitoringMode previousMode = MonitoringMode;

                if (previousMode == monitoringMode)
                {
                    return previousMode;
                }

                m_logger.MONITORINGMODEMonitoredItemIdPreviousNew(
                    Id,
                    MonitoringMode,
                    monitoringMode,
                    SubscriptionId);

                if (previousMode == MonitoringMode.Disabled)
                {
                    m_nextSamplingTime = m_timeProvider.GetTimestampMilliseconds();
                    ResetLastValue();
                    m_readyToPublish = false;
                }

                MonitoringMode = monitoringMode;

                // a pending ResendData/transfer resend only applies to a reporting item;
                // a sampling or disabled item must not report (Part 4, 5.13.1.3).
                if (monitoringMode != MonitoringMode.Reporting)
                {
                    OnReportingStopped();
                    m_resendData = false;
                }

                if (monitoringMode == MonitoringMode.Disabled)
                {
                    m_readyToPublish = false;
                    m_readyToTrigger = false;
                    m_triggered = false;
                }

                InvalidateReadiness();

                // report change to item state.
                ServerUtils.ReportModifyMonitoredItem(
                    NodeId,
                    Id,
                    m_samplingInterval,
                    QueueSize,
                    m_discardOldest,
                    FilterToUse!,
                    MonitoringMode);

                InitializeQueue();

                // the node was deleted while the item was disabled, or before it was
                // disabled: the item reports Bad_NodeIdUnknown again once it samples.
                if (previousMode == MonitoringMode.Disabled && m_isDeleted)
                {
                    QueueNodeIdUnknown();
                }

                return previousMode;
            }
        }

        /// <summary>
        /// Removes notifications that were authorized under a previous session identity.
        /// </summary>
        internal void ClearQueuedNotifications()
        {
            lock (m_lock)
            {
                ClearQueues();
                AggregateFilter?.ClearNotifications();
                m_readyToPublish = false;
                m_readyToTrigger = false;
                m_resendData = false;
                m_triggered = false;

                // the signal stays with its holder (a candidate or the publish list), which
                // checks the item again and releases it; resetting it here would let a later
                // value add a second candidate for the item.
                InvalidateReadiness();
            }
        }

        /// <summary>
        /// Discards only notifications predating the current identity, preserving newly admitted events.
        /// </summary>
        internal void EnsureNotificationAuthorization()
        {
            lock (m_lock)
            {
                EnsureNotificationAuthorizationLocked();
            }
        }

        /// <summary>
        /// <see cref="EnsureNotificationAuthorization"/> for callers that already hold
        /// <c>m_lock</c>.
        /// </summary>
        /// <remarks>
        /// The queue and publish paths call this once per value and per notification while
        /// they hold the item lock. Re-entering the lock is a second locked read-modify-write
        /// that waits for the item's outstanding cache misses, so it is skipped here. The
        /// body runs under the same held lock as before, so the check and the queue changes
        /// it makes stay atomic with the caller's work.
        /// </remarks>
        private protected void EnsureNotificationAuthorizationLocked()
        {
            System.Diagnostics.Debug.Assert(m_lock.IsHeldByCurrentThread);
            ISession? session = Session;
            if (session == null)
            {
                return;
            }
            var epoch = NotificationEpoch.Capture(session);
            if (m_notificationEpoch.IsReplacedBy(epoch))
            {
                ClearQueuedNotifications();
            }
            m_notificationEpoch = epoch;
        }

        /// <summary>
        /// Increments the sample time to the next interval.
        /// </summary>
        private protected void IncrementSampleTime()
        {
            // update next sample time.
            long now = m_timeProvider.GetTimestampMilliseconds();
            long samplingInterval = (long)m_samplingInterval;

            if (m_nextSamplingTime > 0)
            {
                long delta = now - m_nextSamplingTime;

                if (samplingInterval > 0 && delta >= 0)
                {
                    m_nextSamplingTime += ((delta / samplingInterval) + 1) * samplingInterval;
                }
            }
            // set sampling time based on current time.
            else
            {
                m_nextSamplingTime = now + samplingInterval;
            }
        }

        /// <summary>
        /// The object to call when item is ready to publish.
        /// </summary>
        public ISubscription SubscriptionCallback
        {
            get
            {
                lock (m_lock)
                {
                    return m_subscription!;
                }
            }
            set
            {
                lock (m_lock)
                {
                    // Published for the lock-free Session/EffectiveIdentity reads.
                    Volatile.Write(ref m_subscription, value);
                    EnsureNotificationAuthorizationLocked();
                    OnSubscriptionAssigned();
                }
            }
        }

        /// <inheritdoc/>
        void IMonitoredItemGenerationBinding.BindSubscription(ISubscription subscription)
        {
            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    throw new ObjectDisposedException(nameof(MonitoredItem));
                }
                if (m_subscriptionOwnership == SubscriptionOwnership.Released)
                {
                    throw new InvalidOperationException("A removed monitored item cannot be reclaimed.");
                }
                if (!ReferenceEquals(m_subscription, subscription))
                {
                    throw new InvalidOperationException("The monitored item belongs to another subscription.");
                }
                NodeManagerGeneration? generation = null;
                if (Generation is { } source && !source.TryGetGeneration(out generation))
                {
                    throw new InvalidOperationException("The monitored item's generation is unavailable.");
                }
                m_subscriptionOwnership = SubscriptionOwnership.Bound;
                if (generation is not null)
                {
                    generation.MonitoredItems[this] = subscription;
                }
                UpdateUnresolvedOwnership();
            }
        }

        /// <inheritdoc/>
        void IMonitoredItemGenerationBinding.UnbindSubscription(ISubscription subscription)
        {
            lock (m_lock)
            {
                if (!ReferenceEquals(m_subscription, subscription))
                {
                    return;
                }
                m_subscriptionOwnership = SubscriptionOwnership.Released;
                m_slot.UnresolvedItems.TryRemove(this, out _);
                if (Generation?.TryGetGeneration(out NodeManagerGeneration? generation) == true)
                {
                    generation!.MonitoredItems.TryRemove(this, out _);
                }
            }
        }

        /// <inheritdoc/>
        public bool IsDurable { get; }

        private protected MonitoringFilter? FilterToUse => m_filterToUse?.Filter;

        private protected AggregationFilterHandler? AggregateFilter => m_filterToUse as AggregationFilterHandler;

        /// <inheritdoc/>
        public abstract IStoredMonitoredItem ToStorableMonitoredItem();

        /// <summary>
        /// Creates the stored state shared by both kinds of item.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private protected StoredMonitoredItem CreateStoredMonitoredItem()
        {
            EnsureNotificationAuthorizationLocked();
            return new StoredMonitoredItem
            {
                SamplingInterval = m_samplingInterval,
                SourceSamplingInterval = m_sourceSamplingInterval,
                SubscriptionId = SubscriptionId,
                QueueSize = QueueSize,
                AttributeId = AttributeId,
                ClientHandle = ClientHandle,
                DiagnosticsMasks = DiagnosticsMasks,
                DiscardOldest = m_discardOldest,
                IsDurable = IsDurable,
                IsDeleted = m_isDeleted,
                IsDetached = Generation is null || m_isTerminal,
                IsTerminal = m_isTerminal,
                FilterToUse = FilterToUse!,
                Id = Id,
                MonitoringMode = MonitoringMode,
                NodeId = NodeId,
                OriginalFilter = Filter!,
                TimestampsToReturn = m_timestampsToReturn,
                TypeMask = MonitoredItemType
            };
        }

        /// <summary>
        /// Keeps queued samples and events private until their bound generation finishes initialization.
        /// </summary>
        private protected bool IsReadinessPending()
        {
            return Generation is { } reference &&
                reference.TryGetGeneration(out NodeManagerGeneration? generation) &&
                generation is { ReadinessPending: true };
        }

        private protected bool CanQueueSourceEmission()
        {
            return Generation is not null &&
                !m_isTerminal &&
                (!m_isDeleted ||
                    (!UsesExternalValueSource && (MonitoredItemType & MonitoredItemTypeMask.DataChange) != 0));
        }

        /// <summary>
        /// Compares the bound generation without consulting the public slot identifier or taking its lock.
        /// </summary>
        internal bool IsBoundToGeneration(NodeManagerGeneration generation)
        {
            return Generation is { } reference &&
                reference.TryGetGeneration(out NodeManagerGeneration? boundGeneration) &&
                ReferenceEquals(boundGeneration, generation);
        }

        /// <summary>
        /// Installs a source binding, optionally using an already resolved generation.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="nodeManager"/> is null.
        /// </exception>
        private protected NodeManagerGeneration SetNodeManager(
            IAsyncNodeManager? nodeManager,
            NodeManagerGeneration? sourceGeneration)
        {
            IAsyncNodeManager source = nodeManager ?? throw new ArgumentNullException(nameof(nodeManager));
            NodeManagerGeneration generation = sourceGeneration ??
                NodeManagerEventSources.GetSourceGeneration(m_server, source);
            if (Generation?.TryGetGeneration(out NodeManagerGeneration? previous) == true)
            {
                previous!.MonitoredItems.TryRemove(this, out _);
            }
            if (m_slot is { } previousSlot && !ReferenceEquals(previousSlot, generation.Slot))
            {
                previousSlot.UnresolvedItems.TryRemove(this, out _);
            }
            m_slot = generation.Slot;
            m_nodeManager = source;
            Generation = generation.Reference;
            m_releasedGeneration = null;
            if (m_subscriptionOwnership == SubscriptionOwnership.Bound)
            {
                generation.MonitoredItems[this] = m_subscription!;
            }
            return generation;
        }

        /// <summary>
        /// Returns the logger shared by all items created with the server's logger factory.
        /// </summary>
        private protected static ILogger GetSharedLogger(IServerInternal server)
        {
            return s_loggers.GetValue(
                server.Telemetry.GetLoggerFactory(),
                static factory => factory.CreateLogger<MonitoredItem>());
        }

        /// <summary>
        /// Captures the source node metadata needed to revise and validate item modifications.
        /// </summary>
        /// <param name="server">The server providing the type tree and system context.</param>
        /// <param name="nodeManager">The node manager of the monitored source node.</param>
        /// <param name="managerHandle">The node manager handle of the monitored source node.</param>
        /// <returns>
        /// The metadata snapshot, or null when the handle does not carry a node, or one that a raw provider
        /// keeps for itself.
        /// </returns>
        private protected static SourceMetadataSnapshot? CaptureSourceMetadata(
            IServerInternal server,
            IAsyncNodeManager? nodeManager,
            NodeHandle managerHandle)
        {
            if (nodeManager is NodeProviderNodeManager || managerHandle is not { Node: { } source })
            {
                return null;
            }
            if (source is not BaseVariableState variable)
            {
                return new SourceMetadataSnapshot(source.NodeId);
            }
            Range? euRange = null;
            if (variable.FindChild(server.DefaultSystemContext, QualifiedName.From(BrowseNames.EURange)) is
                PropertyState property &&
                property.Value.TryGetStructure<Range>(out Range? range))
            {
                euRange = new Range { Low = range.Low, High = range.High };
            }
            return new SourceMetadataSnapshot(
                source.NodeId,
                server.TypeTree.IsTypeOf(variable.DataType, DataTypeIds.Number)
                    ? DataTypeIds.Number
                    : variable.DataType,
                variable.MinimumSamplingInterval,
                euRange);
        }

        /// <summary>
        /// The few source node attributes a detached item needs when it is modified. Every
        /// item holds one, so it stays small; the node form the validation code expects is
        /// only built when a detached item is actually modified.
        /// </summary>
        internal sealed class SourceMetadataSnapshot
        {
            /// <summary>
            /// Creates the snapshot of a source that is not a variable.
            /// </summary>
            public SourceMetadataSnapshot(NodeId nodeId)
            {
                NodeId = nodeId;
            }

            /// <summary>
            /// Creates the snapshot of a variable source.
            /// </summary>
            public SourceMetadataSnapshot(
                NodeId nodeId,
                NodeId dataType,
                double minimumSamplingInterval,
                Range? euRange)
            {
                NodeId = nodeId;
                IsVariable = true;
                DataType = dataType;
                MinimumSamplingInterval = minimumSamplingInterval;
                m_euRange = euRange;
            }

            /// <summary>The source node id.</summary>
            public NodeId NodeId { get; }

            /// <summary>Whether the source is a variable.</summary>
            public bool IsVariable { get; }

            /// <summary>The data type, folded to Number for numeric types.</summary>
            public NodeId DataType { get; }

            /// <summary>The minimum sampling interval of a variable source.</summary>
            public double MinimumSamplingInterval { get; }

            /// <summary>
            /// Builds a detached node carrying the captured metadata, in the form
            /// sampling interval revision and filter validation expect.
            /// </summary>
            public NodeState ToNodeState()
            {
                if (!IsVariable)
                {
                    return new BaseObjectState(null) { NodeId = NodeId };
                }
                var metadata = new BaseDataVariableState(null)
                {
                    NodeId = NodeId,
                    DataType = DataType,
                    MinimumSamplingInterval = MinimumSamplingInterval
                };
                if (m_euRange is { } range)
                {
                    metadata.AddChild(new PropertyState(metadata)
                    {
                        BrowseName = QualifiedName.From(BrowseNames.EURange),
                        Value = new Variant(new ExtensionObject(new Range { Low = range.Low, High = range.High }))
                    });
                }
                return metadata;
            }

            /// <summary>The engineering unit range, never handed out so it stays immutable.</summary>
            private readonly Range? m_euRange;
        }

        /// <summary>
        /// Applies the filter to value to determine if the new value should be kept.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="value"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        public static bool ValueChanged(
            in DataValue value,
            ServiceResult error,
            in DataValue lastValue,
            ServiceResult lastError,
            DataChangeFilter filter,
            double range)
        {
            if (value.IsNull)
            {
                throw new ArgumentException("value cannot be null/default", nameof(value));
            }

            // select default data change filters.
            DeadbandType deadbandType = DeadbandType.None;
            DataChangeTrigger trigger = DataChangeTrigger.StatusValue;

            // apply filter.
            if (filter != null)
            {
                trigger = filter.Trigger;
                deadbandType = (DeadbandType)(int)filter.DeadbandType;
                _ = filter.DeadbandValue;

                // when deadband is used and the trigger is StatusValueTimestamp, then it should behave as if trigger is StatusValue.
                if ((deadbandType != DeadbandType.None) &&
                    (trigger == DataChangeTrigger.StatusValueTimestamp))
                {
                    trigger = DataChangeTrigger.StatusValue;
                }
            }
            else
            {
                // runs for every sampled value of an unfiltered item; AreEqual only reads it.
                filter = s_defaultDataChangeFilter;
            }

            // get the current status.
            uint status = 0;

            if (error != null)
            {
                status = error.StatusCode.Code;
            }
            else if (!lastValue.IsNull)
            {
                status = value.StatusCodeValue;
            }

            // get the last status.
            uint lastStatus = 0;

            if (lastError != null)
            {
                lastStatus = lastError.StatusCode.Code;
            }
            else if (!lastValue.IsNull)
            {
                lastStatus = lastValue.StatusCodeValue;
            }

            // value changed if any status change occurrs.
            if (status != lastStatus)
            {
                return true;
            }

            // value changed if only one is null.
            if (lastValue.IsNull)
            {
                return true;
            }

            // check if timestamp has changed.
            if (trigger == DataChangeTrigger.StatusValueTimestamp &&
                lastValue.SourceTimestamp != value.SourceTimestamp)
            {
                return true;
            }

            // check if value changes are ignored.
            if (trigger == DataChangeTrigger.Status)
            {
                return false;
            }

            // check if reference to same object.
            if (!filter.AreEqual(lastValue.WrappedValue, value.WrappedValue, range))
            {
                return true;
            }

            // must be equal.
            return false;
        }

        /// <summary>
        /// Update the overflow count.
        /// </summary>
        private protected void QueueOverflowHandler()
        {
            ((ISubscriptionPublishPipeline?)Subscription.Resolve(m_subscription))?.QueueOverflowHandler();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing)
            {
                return;
            }

            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    return;
                }
                if (m_deferredDisposalCount > 0)
                {
                    m_disposalRequested = true;
                    return;
                }

                m_isDisposed = true;
                m_subscriptionOwnership = SubscriptionOwnership.Released;
                if (Generation?.TryGetGeneration(out NodeManagerGeneration? generation) == true)
                {
                    generation!.MonitoredItems.TryRemove(this, out _);
                }
                OnReportingStopped();
                UpdateUnresolvedOwnership();
            }

            DisposeQueueHandlers();
        }

        /// <summary>
        /// Releases the queues after disposal has forbidden further source deliveries.
        /// </summary>
        private protected abstract void DisposeQueueHandlers();

        /// <summary>
        /// Writes the queues the restore of the item staged to their storage. Called
        /// once every stored subscription was restored and the store was told so, so
        /// it does not throw: a queue that fails is logged, and the others are still
        /// committed.
        /// </summary>
        internal void CommitQueueRestore()
        {
            lock (m_lock)
            {
                if (!m_queueRestoreStaged)
                {
                    return;
                }
                m_queueRestoreStaged = false;
            }
            ForEachRestorableQueue(static queue => queue.CommitRestore());
        }

        /// <summary>
        /// Keeps the stored contents of the queues of the item when they are
        /// disposed, and drops what the restore staged. Used when an aborted restore
        /// releases the item: the stored contents are needed when the restore is
        /// retried.
        /// </summary>
        internal void AbortQueueRestore()
        {
            lock (m_lock)
            {
                m_queueRestoreStaged = false;
            }
            ForEachRestorableQueue(static queue => queue.AbortRestore());
        }

        /// <summary>
        /// Applies the action to each restorable queue of the item while holding the
        /// item lock, so that it is serialized with the changes of the queues. A queue
        /// whose action throws is logged and does not keep the action from the others.
        /// </summary>
        private protected void ForEachRestorableQueue(Action<IRestorableMonitoredItemQueue> action)
        {
            var queues = new List<IRestorableMonitoredItemQueue>(4);
            lock (m_lock)
            {
                AddRestorableQueues(queues);
                foreach (IRestorableMonitoredItemQueue queue in queues)
                {
                    try
                    {
                        action(queue);
                    }
                    catch (Exception ex)
                    {
                        m_logger.FailedToCompleteQueueRestoreForMonitoredItem(ex, Id, SubscriptionId);
                    }
                }
            }
        }

        /// <summary>
        /// Adds the restorable queues of the item.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private protected abstract void AddRestorableQueues(List<IRestorableMonitoredItemQueue> queues);

        /// <summary>
        /// Adds a restorable queue once.
        /// </summary>
        private protected static void AddRestorableQueue(
            List<IRestorableMonitoredItemQueue> queues,
            IRestorableMonitoredItemQueue? queue)
        {
            if (queue != null && !queues.Exists(existing => ReferenceEquals(existing, queue)))
            {
                queues.Add(queue);
            }
        }

        /// <inheritdoc/>
        public abstract IEventMonitoredItem? EventItem { get; }

        /// <inheritdoc/>
        public abstract ISampledDataChangeMonitoredItem? DataChangeItem { get; }

        /// <inheritdoc/>
        public abstract bool Publish(
            OperationContext context,
            Queue<MonitoredItemNotification> dataChanges,
            Queue<DiagnosticInfo> dataChangeDiagnostics,
            Queue<QueuedEvent> events,
            uint maxNotificationsPerPublish,
            ILogger logger);

        /// <summary>
        /// The number of notifications in the queue of the item.
        /// </summary>
        public abstract int ItemsInQueue { get; }

        /// <summary>
        /// Modifies the attributes for monitored item.
        /// </summary>
        public abstract ServiceResult? ModifyAttributes(
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            uint clientHandle,
            MonitoringFilter? originalFilter,
            MonitoringFilter? filterToUse,
            Range? range,
            double samplingInterval,
            uint queueSize,
            bool discardOldest);

        /// <summary>
        /// Reports the new item and creates its queue.
        /// </summary>
        private protected void CompleteCreate()
        {
            // report change to item state.
            ServerUtils.ReportCreateMonitoredItem(
                NodeId,
                Id,
                m_samplingInterval,
                QueueSize,
                m_discardOldest,
                FilterToUse!,
                MonitoringMode);

            InitializeQueue();
        }

        /// <summary>
        /// Creates, resizes or releases the queue of the item for its monitoring mode and
        /// queue size.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c> or is the constructor.</remarks>
        private protected abstract void InitializeQueue();

        /// <summary>
        /// Drops the queued notifications and the last value of the item.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private protected abstract void ClearQueues();

        /// <summary>
        /// Queues the Bad_NodeIdUnknown status of a lost source. Only a data change item
        /// reports it; a disabled item queues nothing.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private protected virtual void QueueNodeIdUnknown()
        {
            m_pendingDeletedSourceStatus = false;
        }

        /// <summary>
        /// Fails a pending final-value publication because the source was lost.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private protected virtual void OnSourceLost(StatusCode statusCode)
        {
        }

        /// <summary>
        /// Allows a final value to be published again after the item was bound to a new source.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private protected virtual void OnSourceBound()
        {
        }

        /// <summary>
        /// Called when the owning subscription, and with it the subscriber, is assigned.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private protected virtual void OnSubscriptionAssigned()
        {
        }

        /// <summary>
        /// Completes a pending final-value publication because the item stopped reporting.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private protected virtual void OnReportingStopped()
        {
        }

        /// <summary>
        /// Forgets the last reported value when the item leaves the disabled mode.
        /// </summary>
        /// <remarks>The caller holds <c>m_lock</c>.</remarks>
        private protected virtual void ResetLastValue()
        {
        }

        NodeManagerGenerationReference? IMonitoredItemGenerationBinding.Generation => Generation;

        bool IMonitoredItemGenerationBinding.IsBoundToGeneration(NodeManagerGeneration generation)
        {
            return IsBoundToGeneration(generation);
        }

        void IMonitoredItemGenerationBinding.CompleteReadiness(NodeManagerGeneration generation)
        {
            CompleteReadiness(generation);
        }

        void IMonitoredItemGenerationBinding.EnsureNotificationAuthorization()
        {
            EnsureNotificationAuthorization();
        }

        void IMonitoredItemGenerationBinding.CommitQueueRestore()
        {
            CommitQueueRestore();
        }

        void IMonitoredItemGenerationBinding.AbortQueueRestore()
        {
            AbortQueueRestore();
        }

        (ServiceResult? Error, MonitoringFilterResult? FilterResult) IMonitoredItemGenerationBinding.ModifyUnresolvedAttributes(
            OperationContext context,
            TimestampsToReturn timestampsToReturn,
            MonitoredItemModifyRequest request,
            ServerConfiguration configuration)
        {
            return ModifyUnresolvedAttributes(context, timestampsToReturn, request, configuration);
        }

        bool IMonitoredItemGenerationBinding.TryMarkDeletedSource(
            NodeManagerGenerationReference generation,
            MonitoredNode2 owner,
            MonitoredNode2.NodeBinding binding,
            uint itemId,
            bool isEvent,
            out long sourceRevision,
            out NodeManagerGenerationReference? sourceGeneration)
        {
            return TryMarkDeletedSource(
                generation, owner, binding, itemId, isEvent, out sourceRevision, out sourceGeneration);
        }

        void IMonitoredItemGenerationBinding.QueueDeletedSourceStatus(
            long sourceRevision,
            NodeManagerGenerationReference? sourceGeneration,
            MonitoredNode2 owner,
            MonitoredNode2.NodeBinding binding)
        {
            QueueDeletedSourceStatus(sourceRevision, sourceGeneration, owner, binding);
        }

        bool IMonitoredItemGenerationBinding.TryBindSource(
            long sourceRevision,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            NodeManagerGeneration sourceGeneration,
            out long boundRevision)
        {
            return TryBindSource(sourceRevision, nodeManager, managerHandle, sourceGeneration, out boundRevision);
        }

        /// <summary>
        /// Distinguishes an item awaiting its first subscription claim from a permanently removed item.
        /// </summary>
        private enum SubscriptionOwnership : byte
        {
            /// <summary>The item has not yet been added to a subscription.</summary>
            Unclaimed,

            /// <summary>The subscription owns this item's generation binding.</summary>
            Bound,

            /// <summary>The item has left its subscription or has been disposed.</summary>
            Released
        }

        private protected readonly Lock m_lock = new();

        /// <summary>The epoch of this item's queued values, events, and aggregate state.</summary>
        private protected NotificationEpoch m_notificationEpoch;
        private protected bool m_queueRestoreStaged;

        /// <summary>
        /// The filter applied when a monitored item has none: no deadband, StatusValue trigger.
        /// Shared and never modified.
        /// </summary>
        private static readonly DataChangeFilter s_defaultDataChangeFilter = new()
        {
            DeadbandType = (uint)DeadbandType.None,
            DeadbandValue = 0.0
        };

        /// <summary>
        /// One logger per logger factory, shared by every item: creating a logger
        /// per item allocated a wrapper per item and cost CPU during creation.
        /// </summary>
        private static readonly ConditionalWeakTable<ILoggerFactory, ILogger> s_loggers = new();

        private protected readonly ILogger m_logger;
        private protected bool m_isDisposed;
        private protected int m_deferredDisposalCount;
        private protected bool m_disposalRequested;

        /// <summary>The subscription's ownership of this item's generation binding.</summary>
        private SubscriptionOwnership m_subscriptionOwnership;

        /// <summary>The stable slot owning this item, including while its node is unavailable.</summary>
        private protected NodeManagerSlot m_slot = null!;

        /// <summary>Whether invalidation permanently forbids this item's adoption.</summary>
        private protected bool m_isTerminal;

        private protected readonly TimeProvider m_timeProvider;
        private protected IServerInternal m_server;
        private protected IAsyncNodeManager? m_nodeManager;

        /// <summary>Changes only when a native source binding is installed, never when sampling or queuing.</summary>
        private protected long m_sourceRevision;
        private protected long m_settingsRevision;

        /// <summary>Weakly identifies the last released source for retrying its unfinished cleanup.</summary>
        private protected NodeManagerGenerationReference? m_releasedGeneration;
        private protected bool m_pendingDeletedSourceStatus;
        private protected TimestampsToReturn m_timestampsToReturn;
        private protected IMonitoringFilter? m_filterToUse;
        private protected double m_samplingInterval;
        private protected bool m_discardOldest;
        private protected int m_sourceSamplingInterval;
        private protected long m_nextSamplingTime;
        private protected readonly IMonitoredItemQueueFactory m_monitoredItemQueueFactory;
        private protected readonly ISubscriptionStore m_subscriptionStore;
        private protected bool m_readyToPublish;
        private protected bool m_readyToTrigger;
        private protected ISubscription? m_subscription;
        private protected int m_readySignal;
        private protected ServiceResult? m_samplingError;
        private protected bool m_triggered;
        private protected bool m_resendData;
        private protected bool m_isDeleted;
    }

    /// <summary>
    /// Source-generated log messages for MonitoredItem.
    /// </summary>
    internal static partial class MonitoredItemLog
    {
        /// <summary>
        /// Logs rejection of a durable item when the registered queue factory lacks durable support.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 0, Level = LogLevel.Error,
            Message = "Durable subscription was created but no MonitoredItemQueueFactory that supports durable " +
                "queues was registered, monitored item with id {Id} could not be created, " +
                "SubscriptionId={SubscriptionId}")]
        public static partial void DurableSubscriptionWasCreateButNoMonitoredItemQueueFactory(
            this ILogger logger,
            uint id,
            uint subscriptionId);

        /// <summary>
        /// Traces a monitored item being marked for triggered publication.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 1, Level = LogLevel.Trace,
            Message = "SetTriggered[{Id}], SubscriptionId={SubscriptionId}")]
        public static partial void SetTriggeredId(this ILogger logger, uint id, uint subscriptionId);

        /// <summary>
        /// Traces a monitored item's monitoring-mode transition.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 2, Level = LogLevel.Trace,
            Message = "MONITORING MODE[{MonitoredItemId}] {Previous} -> {New}, SubscriptionId={SubscriptionId}")]
        public static partial void MONITORINGMODEMonitoredItemIdPreviousNew(
            this ILogger logger,
            uint monitoredItemId,
            MonitoringMode previous,
            MonitoringMode @new,
            uint subscriptionId);

        /// <summary>
        /// Traces a raw value received by a monitored item.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 3, Level = LogLevel.Trace,
            Message = "RECEIVED VALUE[{MonitoredItemId}] Value={Value}, SubscriptionId={SubscriptionId}")]
        public static partial void RECEIVEDVALUEMonitoredItemIdValueValue(
            this ILogger logger,
            uint monitoredItemId,
            Variant value,
            uint subscriptionId);

        /// <summary>
        /// Traces a sample rejected by aggregate processing because its timestamp is out of order.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 4, Level = LogLevel.Trace,
            Message = "Value received out of order: {SourceTimestamp}, ServerHandle={MonitoredItemId}, " +
                "SubscriptionId={SubscriptionId}")]
        public static partial void ValueReceivedOutOfOrderSourceTimestampServerHandle(
            this ILogger logger,
            string? sourceTimestamp,
            uint monitoredItemId,
            uint subscriptionId);

        /// <summary>
        /// Traces a queued value together with its status and overflow indication.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 5, Level = LogLevel.Trace,
            Message = "QUEUE VALUE[{MonitoredItemId}]: Value={Value} CODE={Code}<{Code:X8}> OVERFLOW={Overflow}, " +
                "SubscriptionId={SubscriptionId}")]
        public static partial void QUEUEVALUEMonitoredItemIdValueValueCODECode(
            this ILogger logger,
            uint monitoredItemId,
            Variant value,
            uint code,
            bool overflow,
            uint subscriptionId);

        /// <summary>
        /// Traces the queue size when a monitored item publishes notifications.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 6, Level = LogLevel.Trace,
            Message = "MONITORED ITEM: Publish(QueueSize={QueueSize}), " +
                "SubscriptionId={SubscriptionId}, MonitoredItemId={MonitoredItemId}")]
        public static partial void MONITOREDITEMPublishQueueSizeQueueSize(
            this ILogger logger,
            int queueSize,
            uint subscriptionId,
            uint monitoredItemId);

        /// <summary>
        /// Emits the compatibility trace for a monitored item's publication-readiness state.
        /// </summary>
        [LoggerMessage(
            EventId = ServerCompatibilityEventIds.MonitoredItemReady,
            EventName = "MonitoredItemReady",
            Level = LogLevel.Trace,
            Message = "IsReadyToPublish[{Id}] {State}")]
        public static partial void CompatibilityMonitoredItemReady(
            this ILogger logger,
            uint id,
            string state);

        /// <summary>
        /// Logs a failure to restore a monitored item's persisted data-change queue.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 7, Level = LogLevel.Error,
            Message = "Failed to restore queue for monitored item with id {MonitoredItemId}," +
                " SubscriptionId={SubscriptionId}")]
        public static partial void FailedToRestoreQueueForMonitoredItem(
            this ILogger logger,
            Exception ex,
            uint monitoredItemId,
            uint subscriptionId);

        /// <summary>
        /// Logs a failure to restore a monitored item's persisted event queue.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 8, Level = LogLevel.Error,
            Message = "Failed to restore queue for monitored item with id {Id}," +
                " SubscriptionId={SubscriptionId}")]
        public static partial void FailedToRestoreQueueForMonitoredItem2(
            this ILogger logger,
            Exception ex,
            uint id,
            uint subscriptionId);

        /// <summary>
        /// Logs a restored queue that failed to complete or abort its staged restore.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.MonitoredItem + 9, Level = LogLevel.Error,
            Message = "Failed to complete the restore of the queue of monitored item with id {MonitoredItemId}," +
                " SubscriptionId={SubscriptionId}")]
        public static partial void FailedToCompleteQueueRestoreForMonitoredItem(
            this ILogger logger,
            Exception ex,
            uint monitoredItemId,
            uint subscriptionId);
    }
}
