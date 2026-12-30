// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A monitored item that samples an attribute of a node and reports its data changes.
    /// </summary>
    public sealed partial class DataChangeMonitoredItem : MonitoredItem, ISampledDataChangeMonitoredItem
    {
        /// <summary>
        /// Initializes a new data change monitored item.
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
        /// <exception cref="ArgumentException">The filter is an <see cref="EventFilter"/>.</exception>
        public DataChangeMonitoredItem(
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
            : this(
                server,
                nodeManager,
                managerHandle,
                subscriptionId,
                id,
                itemToMonitor,
                diagnosticsMasks,
                timestampsToReturn,
                monitoringMode,
                clientHandle,
                originalFilter,
                filterToUse,
                range,
                samplingInterval,
                queueSize,
                discardOldest,
                sourceSamplingInterval,
                createDurable,
                timeProvider,
                null)
        {
        }

        /// <summary>
        /// Initializes an item with a source generation resolved before native registration.
        /// </summary>
        internal DataChangeMonitoredItem(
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
            bool createDurable,
            TimeProvider? timeProvider,
            NodeManagerGeneration? sourceGeneration)
            : base(
                server,
                nodeManager,
                managerHandle,
                subscriptionId,
                id,
                itemToMonitor,
                diagnosticsMasks,
                timestampsToReturn,
                monitoringMode,
                clientHandle,
                RejectEventFilter(originalFilter),
                RejectEventFilter(filterToUse),
                samplingInterval,
                queueSize,
                discardOldest,
                sourceSamplingInterval,
                createDurable,
                timeProvider,
                sourceGeneration,
                MonitoredItemTypeMask.DataChange)
        {
            m_indexRange = itemToMonitor.IndexRange;
            m_parsedIndexRange = ParseIndexRange(itemToMonitor.IndexRange);
            DataEncoding = itemToMonitor.DataEncoding;
            AlwaysReportUpdates = false;
            CaptureResponsePolicy();

            if (filterToUse is ServerAggregateFilter aggregateFilter)
            {
                m_filterToUse = new AggregationFilterHandler(
                    m_server.AggregateManager,
                    aggregateFilter,
                    QueueProcessedValue,
                    primeInitialValue: true);
            }

            if (range != null)
            {
                m_range = range.High - range.Low;
            }

            CompleteCreate();
        }

        /// <summary>
        /// Restores a data change monitored item after a restart.
        /// </summary>
        /// <param name="server">The server owning the persisted queues.</param>
        /// <param name="nodeManager">The node manager owning the source.</param>
        /// <param name="managerHandle">The source handle.</param>
        /// <param name="storedMonitoredItem">The persisted item state.</param>
        /// <param name="timeProvider">The optional time provider.</param>
        public DataChangeMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider = null)
            : this(
                server, storedMonitoredItem, timeProvider,
                nodeManager ?? throw new ArgumentNullException(nameof(nodeManager)), managerHandle, null)
        {
        }

        /// <summary>
        /// Restores an item with a source generation resolved before native registration.
        /// </summary>
        internal DataChangeMonitoredItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeHandle managerHandle,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider,
            NodeManagerGeneration sourceGeneration)
            : this(server, storedMonitoredItem, timeProvider, nodeManager, managerHandle, sourceGeneration)
        {
        }

        /// <summary>
        /// Restores an unresolved item without creating a synthetic manager binding.
        /// </summary>
        /// <param name="server">The server owning the persisted queues.</param>
        /// <param name="storedMonitoredItem">The persisted item state.</param>
        /// <param name="timeProvider">The optional time provider.</param>
        internal DataChangeMonitoredItem(
            IServerInternal server,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider = null)
            : this(server, storedMonitoredItem, timeProvider, null, null, null)
        {
        }

        /// <summary>
        /// Restores persisted queues with an optional real source binding.
        /// </summary>
        private DataChangeMonitoredItem(
            IServerInternal server,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider,
            IAsyncNodeManager? nodeManager,
            NodeHandle? managerHandle,
            NodeManagerGeneration? sourceGeneration)
            : base(
                server, RequireDataChangeItem(storedMonitoredItem), timeProvider,
                nodeManager, managerHandle, sourceGeneration)
        {
            m_indexRange = storedMonitoredItem.IndexRange;
            m_parsedIndexRange = storedMonitoredItem.ParsedIndexRange;
            DataEncoding = storedMonitoredItem.Encoding;
            m_range = storedMonitoredItem.Range;
            m_restoredDataChangeQueue = storedMonitoredItem.RestoredDataChangeQueue;
            AlwaysReportUpdates = storedMonitoredItem.AlwaysReportUpdates;
            m_lastError = storedMonitoredItem.LastError;
            m_lastValue = storedMonitoredItem.LastValue;
            CaptureResponsePolicy();

            if (storedMonitoredItem.FilterToUse is ServerAggregateFilter aggregateFilter)
            {
                m_filterToUse = new AggregationFilterHandler(
                    m_server.AggregateManager,
                    aggregateFilter,
                    QueueProcessedValue,
                    primeInitialValue: false);
            }

            RestoreQueue();
            CompleteRestore(ItemsInQueue);
        }

        /// <summary>
        /// A data change item restores only a stored data change item.
        /// </summary>
        private static IStoredMonitoredItem RequireDataChangeItem(IStoredMonitoredItem storedMonitoredItem)
        {
            if ((storedMonitoredItem.TypeMask & MonitoredItemTypeMask.Events) != 0)
            {
                throw new ArgumentException(
                    "The stored item is an event item; restore it as an EventMonitoredItem.",
                    nameof(storedMonitoredItem));
            }
            return storedMonitoredItem;
        }

        /// <summary>
        /// A data change item never takes an event filter: the kind of an item is fixed when
        /// it is created.
        /// </summary>
        private static MonitoringFilter? RejectEventFilter(MonitoringFilter? filter)
        {
            if (filter is EventFilter)
            {
                throw new ArgumentException(
                    "A data change monitored item cannot use an EventFilter; create an EventMonitoredItem.",
                    nameof(filter));
            }
            return filter;
        }

        /// <inheritdoc/>
        public override IEventMonitoredItem? EventItem => null;

        /// <inheritdoc/>
        public override ISampledDataChangeMonitoredItem DataChangeItem => this;

        /// <summary>
        /// Whether the bound Value may be omitted from a Publish response on overflow.
        /// </summary>
        internal bool OmitValueOnResponseOverflow { get; private set; }

        /// <inheritdoc/>
        public override bool Publish(
            OperationContext context,
            Queue<MonitoredItemNotification> dataChanges,
            Queue<DiagnosticInfo> dataChangeDiagnostics,
            Queue<QueuedEvent> events,
            uint maxNotificationsPerPublish,
            ILogger logger)
        {
            return Publish(context, dataChanges, dataChangeDiagnostics, maxNotificationsPerPublish, logger);
        }

        /// <inheritdoc/>
        public override int ItemsInQueue
        {
            get
            {
                lock (m_lock)
                {
                    return m_dataChangeQueueHandler?.ItemsInQueue ?? 0;
                }
            }
        }

        /// <inheritdoc/>
        public override ServiceResult? ModifyAttributes(
            DiagnosticsMasks diagnosticsMasks,
            TimestampsToReturn timestampsToReturn,
            uint clientHandle,
            MonitoringFilter? originalFilter,
            MonitoringFilter? filterToUse,
            Range? range,
            double samplingInterval,
            uint queueSize,
            bool discardOldest)
        {
            // the kind of an item is fixed when it is created.
            if (originalFilter is EventFilter || filterToUse is EventFilter)
            {
                return StatusCodes.BadFilterNotAllowed;
            }

            lock (m_lock)
            {
                MonitoringFilter? previousFilterToUse = FilterToUse;
                AggregationFilterHandler? aggregateFilter = AggregateFilter;
                if (aggregateFilter == null && filterToUse is ServerAggregateFilter)
                {
                    aggregateFilter = new AggregationFilterHandler(
                        m_server.AggregateManager,
                        QueueProcessedValue,
                        previousFilterToUse);
                }
                AggregationFilterHandler.Modification? aggregateChange = aggregateFilter?.PrepareChange(filterToUse);

                m_settingsRevision++;
                DiagnosticsMasks = diagnosticsMasks;
                m_timestampsToReturn = timestampsToReturn;
                ClientHandle = clientHandle;
                m_discardOldest = discardOldest;

                Filter = originalFilter;

                if (range != null)
                {
                    m_range = range.High - range.Low;
                }

                SetSamplingInterval(samplingInterval);
                QueueSize = queueSize;

                aggregateFilter?.CommitChange(filterToUse, aggregateChange);
                if (aggregateChange != null)
                {
                    m_pendingAnnotationCounts = null;
                }
                m_filterToUse = (IMonitoringFilter?)aggregateFilter ?? filterToUse;
                if (aggregateFilter != null)
                {
                    m_valuePublication?.Fail(StatusCodes.BadNotSupported);
                }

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

                // the queue or filter change may take back a ready to report signalled earlier.
                InvalidateReadiness();

                return null;
            }
        }

        /// <inheritdoc/>
        public override IStoredMonitoredItem ToStorableMonitoredItem()
        {
            lock (m_lock)
            {
                StoredMonitoredItem stored = CreateStoredMonitoredItem();
                stored.AlwaysReportUpdates = AlwaysReportUpdates;
                stored.Encoding = DataEncoding;
                stored.IndexRange = m_indexRange!;
                stored.ParsedIndexRange = m_parsedIndexRange;
                stored.LastError = m_lastError!;
                stored.LastValue = m_lastValue;
                stored.Range = m_range;
                return stored;
            }
        }

        private protected override void InitializeQueue()
        {
            switch (MonitoringMode)
            {
                case MonitoringMode.Reporting:
                case MonitoringMode.Sampling:
                    // check if queuing is disabled.
                    if (QueueSize == 0)
                    {
                        QueueSize = 1;
                    }

                    if (QueueSize <= 1)
                    {
                        m_dataChangeQueueHandler?.Dispose();
                        m_dataChangeQueueHandler = null;
                        break; // queueing is disabled
                    }

                    bool queueLastValue = false;

                    if (m_dataChangeQueueHandler == null)
                    {
                        m_dataChangeQueueHandler = new DataChangeQueueHandler(
                            Id,
                            IsDurable,
                            m_monitoredItemQueueFactory,
                            m_server.Telemetry,
                            QueueOverflowHandler);
                        queueLastValue = true;
                    }

                    m_dataChangeQueueHandler.SetQueueSize(
                        QueueSize,
                        m_discardOldest,
                        DiagnosticsMasks);
                    m_dataChangeQueueHandler.SetSamplingInterval(m_samplingInterval);

                    // seed the new queue only with a value that is still waiting to be
                    // published. m_lastValue is kept after publishing for the change
                    // filter, so re-queueing it then would report it a second time.
                    if (queueLastValue && m_readyToPublish && !m_lastValue.IsNull)
                    {
                        if (m_finalValuePending)
                        {
                            m_dataChangeQueueHandler.QueueRequiredValue(m_lastValue, m_lastError!);
                        }
                        else
                        {
                            m_dataChangeQueueHandler.QueueValue(m_lastValue, m_lastError!, m_lastValueOptional);
                        }
                    }
                    break;
                case MonitoringMode.Disabled:
                    m_pendingAnnotationCounts = null;
                    m_dataChangeQueueHandler?.Dispose();
                    m_dataChangeQueueHandler = null;
                    break;
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected MonitoringMode {MonitoringMode}");
            }
        }

        /// <summary>
        /// Restores the queue of the item from the subscription store.
        /// </summary>
        private void RestoreQueue()
        {
            // Only the restore of the subscription manager stages the queues, because it
            // completes or aborts them once every stored subscription was restored.
            m_queueRestoreStaged = RestoredQueueStaging.IsRequested;
            switch (MonitoringMode)
            {
                case MonitoringMode.Reporting:
                case MonitoringMode.Sampling:
                    // check if queuing is disabled.
                    if (QueueSize == 0)
                    {
                        QueueSize = 1;
                    }

                    if (QueueSize <= 1)
                    {
                        break; // queueing is disabled
                    }
                    IDataChangeMonitoredItemQueue? restoredQueue = m_restoredDataChangeQueue;
                    if (restoredQueue == null)
                    {
                        try
                        {
                            restoredQueue = m_subscriptionStore.RestoreDataChangeMonitoredItemQueue(
                                Id);
                        }
                        catch (Exception ex)
                        {
                            m_logger.FailedToRestoreQueueForMonitoredItem(ex, Id, SubscriptionId);
                        }
                    }

                    if (restoredQueue != null)
                    {
                        // the queue keeps its stored contents until the restore completes.
                        if (m_queueRestoreStaged)
                        {
                            (restoredQueue as IRestorableMonitoredItemQueue)?.BeginRestore();
                        }

                        // initialize with existing queue
                        m_dataChangeQueueHandler = new DataChangeQueueHandler(
                            restoredQueue,
                            m_discardOldest,
                            m_samplingInterval,
                            m_server.Telemetry,
                            QueueOverflowHandler);
                    }
                    else
                    {
                        // create new queue
                        m_dataChangeQueueHandler = new DataChangeQueueHandler(
                            Id,
                            IsDurable,
                            m_monitoredItemQueueFactory,
                            m_server.Telemetry,
                            QueueOverflowHandler);
                        if (m_queueRestoreStaged)
                        {
                            m_dataChangeQueueHandler.RestorableQueue?.BeginRestore();
                        }

                        m_dataChangeQueueHandler.SetQueueSize(
                            QueueSize,
                            m_discardOldest,
                            DiagnosticsMasks);
                        m_dataChangeQueueHandler.SetSamplingInterval(m_samplingInterval);
                    }
                    break;
                case MonitoringMode.Disabled:
                    break;
                default:
                    throw ServiceResultException.Unexpected(
                        $"Unexpected MonitoringMode {MonitoringMode}");
            }
        }

        private protected override void ClearQueues()
        {
            m_dataChangeQueueHandler?.Clear();
            m_pendingAnnotationCounts = null;
            m_valuePublication?.Complete(published: false);
            m_valuePublication = null;
            m_finalValuePending = false;
            m_lastValue = default;
            m_lastError = null;
        }

        private protected override void DisposeQueueHandlers()
        {
            DataChangeQueueHandler? dataChangeQueueHandler;
            lock (m_lock)
            {
                dataChangeQueueHandler = m_dataChangeQueueHandler;
            }

            dataChangeQueueHandler?.Dispose();
        }

        private protected override void AddRestorableQueues(List<IRestorableMonitoredItemQueue> queues)
        {
            AddRestorableQueue(queues, m_dataChangeQueueHandler?.RestorableQueue);
            AddRestorableQueue(queues, m_restoredDataChangeQueue as IRestorableMonitoredItemQueue);
        }

        private protected override void OnSourceLost(StatusCode statusCode)
        {
            OmitValueOnResponseOverflow = false;
            m_valuePublication?.Fail(statusCode);
        }

        private protected override void OnSourceBound()
        {
            CaptureResponsePolicy();
            m_finalValuePublished = false;
            StartAnnotationRead();
        }

        private void CaptureResponsePolicy()
        {
            OmitValueOnResponseOverflow = AttributeId == Attributes.Value &&
                ManagerHandle?.Node is BaseVariableState { OmitValueOnResponseOverflow: true };
        }

        private protected override void OnSubscriptionAssigned()
        {
            StartAnnotationRead();
        }

        private protected override void OnReportingStopped()
        {
            m_valuePublication?.Complete(published: false);
        }

        private protected override void ResetLastValue()
        {
            m_lastError = null;
            m_lastValue = default;
            // the item needs a first value again, as a new one does.
            MarkSourceRead(0);
        }

        /// <summary>
        /// Sets a flag indicating that the semantics for the monitored node have changed.
        /// </summary>
        /// <remarks>
        /// The StatusCode for next value reported by the monitored item will have the SemanticsChanged bit set.
        /// </remarks>
        public void SetSemanticsChanged()
        {
            m_semanticsChanged = true;
        }

        /// <summary>
        /// Sets a flag indicating that the structure of the monitored node has changed.
        /// </summary>
        /// <remarks>
        /// The StatusCode for next value reported by the monitored item will have the StructureChanged bit set.
        /// </remarks>
        public void SetStructureChanged()
        {
            m_structureChanged = true;
        }

        /// <summary>
        /// The data change filter used by the monitored item.
        /// </summary>
        public DataChangeFilter? DataChangeFilter => Filter as DataChangeFilter;

        /// <summary>
        /// The minimum sampling interval for the item.
        /// </summary>
        public double MinimumSamplingInterval => m_sourceSamplingInterval;

        /// <summary>
        /// The index range requested by the monitored item.
        /// </summary>
        public NumericRange IndexRange => m_parsedIndexRange;

        /// <summary>
        /// The data encoding requested by the monitored item.
        /// </summary>
        public QualifiedName DataEncoding { get; private set; }

        /// <summary>
        /// Whether the monitored item should report a value without checking if it was changed.
        /// </summary>
        public bool AlwaysReportUpdates { get; set; }

        /// <summary>
        /// Returns a description of the item being monitored. The parsed index range is
        /// <see cref="IndexRange"/> and the handle is <see cref="MonitoredItem.ManagerHandle"/>.
        /// </summary>
        public ReadValueId GetReadValueId()
        {
            lock (m_lock)
            {
                return new ReadValueId
                {
                    NodeId = NodeId,
                    AttributeId = AttributeId,
                    IndexRange = m_indexRange,
                    DataEncoding = DataEncoding
                };
            }
        }

        /// <summary>
        /// Parses the index range of the item to monitor, which the node manager validated
        /// before it created the item; an invalid range yields the empty range.
        /// </summary>
        private static NumericRange ParseIndexRange(string? indexRange)
        {
            if (string.IsNullOrEmpty(indexRange) ||
                ServiceResult.IsBad(NumericRange.Validate(indexRange!, out NumericRange range)))
            {
                return default;
            }
            return range;
        }

        /// <summary>
        /// The <see cref="MinimumSamplingInterval"/> of an item whose source is polled and does not tell how
        /// fast it may be; 0 stands for a source that reports the changes itself.
        /// </summary>
        internal const int PolledSourceInterval = 1;

        /// <summary>
        /// The shortest interval in milliseconds the polled source of the item tells it supports, or 0 when it
        /// does not tell one. The <see cref="MinimumSamplingInterval"/> counts in whole milliseconds and cannot
        /// tell an interval of 1 or less from none.
        /// </summary>
        internal double DeclaredMinimumInterval => Volatile.Read(ref m_declaredMinimumInterval);

        /// <summary>
        /// When the source was last asked for the value of this item, as a timestamp, or 0 when it never was.
        /// The item keeps it when it is polled at another rate from now on.
        /// </summary>
        internal long LastSourceRead => Volatile.Read(ref m_lastSourceRead);

        /// <summary>
        /// Remembers when the source is asked for the value of this item.
        /// </summary>
        internal void MarkSourceRead(long timestamp)
        {
            Volatile.Write(ref m_lastSourceRead, timestamp);
        }

        /// <summary>
        /// Continues with a source that is polled at the given interval, whatever the previous one did, and
        /// queues the value that was read for the user of the context.
        /// </summary>
        /// <param name="context">The context the source was asked with.</param>
        /// <param name="range">The EURange a deadband in percent refers to, if the filter needs it.</param>
        /// <param name="samplingInterval">The interval at which the source is polled.</param>
        /// <param name="minimumInterval">The shortest interval the source supports, if it tells one.</param>
        /// <param name="value">The value.</param>
        /// <param name="error">The error that belongs to the value.</param>
        /// <param name="ignoreFilters">Whether the value is queued also when the filter would skip it.</param>
        /// <returns>
        /// <c>false</c> when the item belongs to another user by now, who may see neither the value nor the
        /// range. The item has no polled source then, until the source was asked again for the new user.
        /// </returns>
        internal bool TryContinue(
            OperationContext context,
            Range? range,
            double samplingInterval,
            double minimumInterval,
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters)
        {
            lock (m_lock)
            {
                double previousRange = m_range;
                RangeSubscriber? previousSubscriber = m_rangeSubscriber;
                if (m_isDisposed || TryAdmitLocked(context))
                {
                    SetRangeLocked(context, range);
                    m_sourceSamplingInterval = ToPolledSourceInterval(minimumInterval);
                    SetDeclaredMinimumInterval(minimumInterval);
                    SetSamplingInterval(samplingInterval);
                    m_dataChangeQueueHandler?.SetSamplingInterval(m_samplingInterval);
                    if (QueueValueIfCurrent(context, in value, error, ignoreFilters))
                    {
                        return true;
                    }
                }
                m_range = previousRange;
                m_rangeSubscriber = previousSubscriber;
                m_sourceSamplingInterval = 0;
                SetDeclaredMinimumInterval(0);
                return false;
            }
        }

        /// <summary>
        /// Whether the filter of the item needs no EURange, or has the one that was read for the subscriber of
        /// the context. Another session, user or secure channel may not be allowed to read it.
        /// </summary>
        /// <param name="context">The context of the subscriber.</param>
        /// <param name="filter">The filter that needs the EURange, when the item does not have it.</param>
        internal bool HasRangeFor(OperationContext context, [NotNullWhen(false)] out DataChangeFilter? filter)
        {
            lock (m_lock)
            {
                filter = FilterToUse as DataChangeFilter;
                return filter is not { DeadbandType: (uint)DeadbandType.Percent } ||
                    m_rangeSubscriber?.IsSubscriberOf(context) == true;
            }
        }

        /// <summary>
        /// Takes over the EURange that was read for the subscriber of a context, unless another source serves
        /// the item by now.
        /// </summary>
        /// <param name="context">The context the EURange was read with.</param>
        /// <param name="range">The EURange, or null when the filter does not need it.</param>
        /// <param name="sourceRevision">The source the EURange was read from.</param>
        internal void SetRange(OperationContext context, Range? range, long sourceRevision)
        {
            lock (m_lock)
            {
                if (m_sourceRevision == sourceRevision)
                {
                    SetRangeLocked(context, range);
                }
            }
        }

        private void SetRangeLocked(OperationContext context, Range? range)
        {
            if (range != null)
            {
                m_range = range.High - range.Low;
                m_rangeSubscriber = new RangeSubscriber(context);
            }
        }

        private void SetDeclaredMinimumInterval(double minimumInterval)
        {
            Volatile.Write(
                ref m_declaredMinimumInterval, minimumInterval > 0 ? Math.Min(minimumInterval, int.MaxValue) : 0);
        }

        /// <summary>
        /// Changes the shortest interval the source supports, unless the source reports its changes itself.
        /// </summary>
        internal void SetMinimumSamplingInterval(double minimumInterval)
        {
            lock (m_lock)
            {
                if (m_sourceSamplingInterval != 0)
                {
                    m_sourceSamplingInterval = ToPolledSourceInterval(minimumInterval);
                    SetDeclaredMinimumInterval(minimumInterval);
                }
            }
        }

        /// <summary>
        /// The <see cref="MinimumSamplingInterval"/> of an item whose source is polled.
        /// </summary>
        /// <param name="minimumInterval">The shortest interval the source supports, if it tells one.</param>
        internal static int ToPolledSourceInterval(double minimumInterval)
        {
            return minimumInterval > PolledSourceInterval
                ? (int)Math.Min(Math.Ceiling(minimumInterval), int.MaxValue)
                : PolledSourceInterval;
        }

        /// <summary>
        /// Prepares an aggregate calculator before the node manager commits a monitored-item modification.
        /// </summary>
        internal AggregationFilterHandler.Modification? PrepareAggregateModification(ServerAggregateFilter filter)
        {
            lock (m_lock)
            {
                AggregationFilterHandler aggregateFilter = AggregateFilter ??
                    new AggregationFilterHandler(m_server.AggregateManager, QueueProcessedValue, FilterToUse);
                AggregationFilterHandler.Modification? preparation = aggregateFilter.PrepareModification(filter);
                m_filterToUse = aggregateFilter;
                return preparation;
            }
        }

        /// <summary>
        /// Cancels an uncommitted aggregate preparation without disturbing a newer modification.
        /// </summary>
        internal void CancelPreparedAggregateModification(AggregationFilterHandler.Modification preparation)
        {
            lock (m_lock)
            {
                AggregateFilter?.CancelModification(preparation);
            }
        }

        /// <summary>
        /// Adds an event to the queue.
        /// </summary>
        public void QueueValue(in DataValue value, ServiceResult? error)
        {
            QueueValue(in value, error, false);
        }

        /// <summary>
        /// Updates the queue with a data value or an error.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public void QueueValue(in DataValue value, ServiceResult? error, bool ignoreFilters)
        {
            QueueValueCore(
                in value,
                error,
                ignoreFilters,
                initialValue: TakeAdmittedInitialValue(),
                sourceEmission: TakeAdmittedSourceEmission());
        }

        /// <summary>
        /// Admits a value only if the identity used to authorize its read still owns this item.
        /// </summary>
        /// <param name="context">The context the value was read with.</param>
        /// <param name="value">The value.</param>
        /// <param name="error">The error that belongs to the value.</param>
        /// <param name="ignoreFilters">Whether the value is queued also when the filter would skip it.</param>
        /// <param name="initialValue">Whether it is the first value of the item.</param>
        /// <param name="sourceEmission">The admission of the source, if the caller holds one.</param>
        /// <param name="sampleTime">
        /// The timestamp from which on the source was asked, or 0 when the order of the values does not depend
        /// on it. A value is dropped when the item has one whose source was asked later.
        /// </param>
        /// <returns>
        /// <c>false</c> when the identity changed: the value is not queued and needs a new
        /// authorization.
        /// </returns>
        internal bool QueueValueIfCurrent(
            OperationContext context,
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters = false,
            bool initialValue = false,
            NodeManagerEventSources.SourceEmissionAdmission? sourceEmission = null,
            long sampleTime = 0)
        {
            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    return true;
                }
                if (!TryAdmitLocked(context))
                {
                    return false;
                }
                if (sampleTime != 0)
                {
                    if (sampleTime < m_lastSampleTime)
                    {
                        return true;
                    }
                    m_lastSampleTime = sampleTime;
                }
                QueueAdmittedValue(value, error, ignoreFilters, initialValue, sourceEmission);
                if (!NotificationAuthorization.IsCurrent(context.Session, context.NotificationAuthorization))
                {
                    ClearQueuedNotifications();
                    return false;
                }
                return true;
            }
        }

        /// <summary>
        /// Whether the identity a value was authorized for still owns this item. An item that is not
        /// part of its subscription yet belongs to that identity from now on.
        /// </summary>
        private bool TryAdmitLocked(OperationContext context)
        {
            ISession? session = Session ?? context.Session;
            if (!ReferenceEquals(context.Session, session) ||
                !NotificationAuthorization.IsCurrent(session, context.NotificationAuthorization))
            {
                return false;
            }
            if (m_subscription == null)
            {
                if (m_notificationEpoch.IsStale)
                {
                    ClearQueuedNotifications();
                }
                m_notificationEpoch = new NotificationEpoch(session, context.NotificationAuthorization);
            }
            return true;
        }

        private void QueueAdmittedValue(
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters,
            bool initialValue,
            NodeManagerEventSources.SourceEmissionAdmission? sourceEmission)
        {
            NodeManagerEventSources.SourceEmissionAdmission? previous = m_admittedSourceEmission;
            bool previousInitialValue = m_admittedInitialValue;
            m_admittedSourceEmission = sourceEmission;
            m_admittedInitialValue = initialValue;
            try
            {
                QueueValue(in value, error, ignoreFilters);
            }
            finally
            {
                m_admittedSourceEmission = previous;
                m_admittedInitialValue = previousInitialValue;
            }
        }

        private bool TakeAdmittedInitialValue()
        {
            if (!m_lock.IsHeldByCurrentThread)
            {
                return false;
            }
            bool admitted = m_admittedInitialValue;
            m_admittedInitialValue = false;
            return admitted;
        }

        private NodeManagerEventSources.SourceEmissionAdmission? TakeAdmittedSourceEmission()
        {
            if (!m_lock.IsHeldByCurrentThread)
            {
                return null;
            }
            NodeManagerEventSources.SourceEmissionAdmission? admitted = m_admittedSourceEmission;
            m_admittedSourceEmission = null;
            return admitted;
        }

        /// <inheritdoc/>
        public void QueueInitialValue(
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters)
        {
            QueueValueCore(in value, error, ignoreFilters, initialValue: true);
        }

        /// <inheritdoc/>
        public ServiceResult CompleteInitialValue()
        {
            lock (m_lock)
            {
                return AggregateFilter?.CompleteInitialValue(QueueBufferedValue) ?? ServiceResult.Good;
            }
        }

        private void QueueValueCore(
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters,
            bool initialValue,
            NodeManagerEventSources.SourceEmissionAdmission? sourceEmission = null)
        {
            bool capturedSourceEmission = sourceEmission.HasValue;
            NodeManagerEventSources.SourceEmissionAdmission? emission = null;
            bool admitted = capturedSourceEmission;
            if (!admitted)
            {
                admitted = NodeManagerEventSources.TryCaptureItemEmission(
                    m_server,
                    NodeManager,
                    Generation,
                    out emission);
            }
            using var emissionLease = emission;
            if (!admitted)
            {
                return;
            }
            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    return;
                }
                if ((sourceEmission ?? emission) is { Generation: var generation } &&
                    !IsBoundToGeneration(generation) &&
                    !(capturedSourceEmission && Generation is null && ReferenceEquals(m_slot, generation.Slot)))
                {
                    return;
                }
                EnsureNotificationAuthorizationLocked();

                // check monitoring mode.
                if (MonitoringMode == MonitoringMode.Disabled ||
                    (m_finalValuePublished && (m_isDisposed || m_isDeleted || Generation is null || m_isTerminal)) ||
                    (!capturedSourceEmission &&
                        !CanQueueSourceEmission() &&
                        !IsBadNodeIdUnknown(value, error)))
                {
                    return;
                }

                // A terminal observation is pinned until its real Publish response is built.
                // Older asynchronous reads and report-by-exception work cannot replace it.
                if (m_valuePublication != null)
                {
                    return;
                }

                if (!initialValue &&
                    AggregateFilter?.TryBufferLiveValue(value, error, ignoreFilters) == true)
                {
                    return;
                }

                QueueValueLocked(
                    value,
                    error,
                    ignoreFilters,
                    initialValue: initialValue);
                if (m_isDeleted &&
                    m_server.TryGetSourceGenerationRouting() is { } sourceRouting &&
                    !sourceRouting.EventSources.IsSourceEmissionAllowed(NodeManager))
                {
                    QueueNodeIdUnknown();
                }
            }
        }

        private void QueueBufferedValue(in DataValue value, ServiceResult? error, bool ignoreFilters)
        {
            QueueValueLocked(value, error, ignoreFilters, initialValue: false);
        }

        private void QueueProcessedValue(in DataValue value)
        {
            if (TryQueueAnnotationCount(value))
            {
                return;
            }

            AddValueToQueue(value, null!);
        }

        private void QueueValueLocked(
            in DataValue value,
            ServiceResult? error,
            bool ignoreFilters,
            bool initialValue)
        {
            DataValue current = value;

            // make a shallow copy of the value.
            if (!current.IsNull)
            {
                m_logger.RECEIVEDVALUEMonitoredItemIdValueValue(
                    Id,
                    current.WrappedValue,
                    SubscriptionId);

                current = current.Copy();

                // ensure the data value matches the error status code.
                if (error != null && error.StatusCode.Code != 0)
                {
                    current = current.WithStatus(error.StatusCode);
                }
            }

            // create empty value if none provided.
            if (ServiceResult.IsBad(error) && current.IsNull)
            {
                DateTime utcNow = m_timeProvider.GetUtcNow().UtcDateTime;
                current = new DataValue(
                    Variant.Null,
                    error!.StatusCode,
                    utcNow,
                    utcNow);
            }

            // this should never happen.
            if (current.IsNull)
            {
                return;
            }

            // a sample whose StatusCode is Bad is data for the aggregate calculator (it counts for
            // PercentBad, DurationBad and the status of the interval, Part 13 §3.1.7); a sampling
            // error (unknown node, access denied, a failed read) is reported as it is.
            bool aggregateBadSample = ServiceResult.IsBad(error) &&
                AggregateFilter != null &&
                AggregationFilterHandler.IsBadSample(value, error);

            if (initialValue && ServiceResult.IsBad(error) && !aggregateBadSample)
            {
                ServerUtils.ReportQueuedValue(NodeId, Id, current);
                AddRequiredValueToQueue(
                    current,
                    error!,
                    replaceExisting: false);
                return;
            }

            // apply aggregate filter.
            if ((aggregateBadSample || !ServiceResult.IsBad(error)) &&
                AggregateFilter is { } aggregateFilter &&
                aggregateFilter.TryQueueValue(current, initialValue, out bool accepted))
            {
                if (!accepted &&
                    m_logger.IsEnabled(LogLevel.Trace))
                {
                    m_logger.ValueReceivedOutOfOrderSourceTimestampServerHandle(
                        current.SourceTimestamp
                            .ToLocalTime()
                            .ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                        Id,
                        SubscriptionId);
                }

                return;
            }

            // apply filter to incoming item.
            if (!ignoreFilters && !AlwaysReportUpdates && !ApplyFilter(current, error!))
            {
                ServerUtils.ReportFilteredValue(NodeId, Id, current);
                return;
            }

            ServerUtils.ReportQueuedValue(NodeId, Id, current);

            // add the value to the queue.
            AddValueToQueue(current, error!);
        }

        private void AddRequiredValueToQueue(
            DataValue value,
            ServiceResult error,
            bool replaceExisting)
        {
            if (QueueSize > 1)
            {
                m_dataChangeQueueHandler?.QueueRequiredValue(
                    value,
                    error,
                    replaceExisting);
            }
            m_lastValue = value;
            m_lastValueOptional = false;
            m_lastError = error;
            m_readyToPublish = true;
            m_readyToTrigger = true;
            SignalReady();
        }

        /// <summary>
        /// Adds a value to the queue.
        /// </summary>
        private void AddValueToQueue(in DataValue value, ServiceResult error, bool isSample = true)
        {
            bool overflow = false;
            if (QueueSize > 1)
            {
                overflow = isSample
                    ? m_dataChangeQueueHandler!.QueueValue(value, error, OmitValueOnResponseOverflow)
                    : m_dataChangeQueueHandler!.QueueUnsampledValue(value, error, OmitValueOnResponseOverflow);
            }

            // every notification triggers the linked items, including the first one after
            // leaving DISABLED. A notification queued before the first triggering link was
            // created must not trigger (Part 4, 5.13.1.6); SetTriggering discards the flag
            // when it creates that link.
            m_readyToTrigger = true;

            // save last value received.
            m_lastValue = value;
            m_lastValueOptional = OmitValueOnResponseOverflow;
            m_lastError = error;
            m_readyToPublish = true;
            SignalReady();

            m_logger.QUEUEVALUEMonitoredItemIdValueValueCODECode(
                Id,
                m_lastValue.WrappedValue,
                m_lastValue.StatusCodeValue,
                overflow,
                SubscriptionId);
        }

        /// <summary>
        /// Used to check whether the item is ready to sample.
        /// </summary>
        public bool SamplingIntervalExpired()
        {
            lock (m_lock)
            {
                return TimeToNextSample <= 0;
            }
        }

        /// <summary>
        /// Publishes all available data change notifications.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        public bool Publish(
            OperationContext context,
            Queue<MonitoredItemNotification> notifications,
            Queue<DiagnosticInfo> diagnostics,
            uint maxNotificationsPerPublish,
            ILogger logger)
        {
            return PublishBatch(context, notifications, diagnostics, maxNotificationsPerPublish, null);
        }

        /// <summary>
        /// Associates optional payloads with their notification positions under the item lock.
        /// </summary>
        internal bool PublishBatch(
            OperationContext context,
            Queue<MonitoredItemNotification> notifications,
            Queue<DiagnosticInfo> diagnostics,
            uint maxNotificationsPerPublish,
            NotificationBatch? batch)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            if (notifications == null)
            {
                throw new ArgumentNullException(nameof(notifications));
            }

            if (diagnostics == null)
            {
                throw new ArgumentNullException(nameof(diagnostics));
            }

            lock (m_lock)
            {
                EnsureNotificationAuthorizationLocked();

                // a disabled item reports nothing, not even a pending resend.
                if (IsReadinessPending())
                {
                    return false;
                }
                if (MonitoringMode == MonitoringMode.Disabled)
                {
                    m_resendData = false;
                    return false;
                }

                if (maxNotificationsPerPublish == 0)
                {
                    return IsReadyToPublish || m_resendData;
                }

                if (!IsReadyToPublish)
                {
                    if (!m_resendData)
                    {
                        return false;
                    }
                }
                else
                {
                    AggregateFilter?.Publish(DateTime.UtcNow);

                    IncrementSampleTime();

                    // the interval that ended waits for its annotations; there is nothing to report yet.
                    if (m_pendingAnnotationCounts != null && !m_readyToPublish && !m_resendData)
                    {
                        return false;
                    }
                }

                // check if queueing enabled.
                if (m_dataChangeQueueHandler != null &&
                    (!m_resendData || m_dataChangeQueueHandler.ItemsInQueue != 0))
                {
                    uint notificationCount = 0;
                    while (
                        notificationCount < maxNotificationsPerPublish &&
                        m_dataChangeQueueHandler.PublishSingleValue(
                            out DataValue value,
                            out ServiceResult error,
                            out bool required))
                    {
                        PublishObservedValue(context, notifications, diagnostics, value, error, required);
                        if (m_dataChangeQueueHandler.LastDequeuedWasOptional && !required)
                        {
                            batch?.MarkOptional(notifications.Count - 1);
                        }

                        notificationCount++;

                        if (m_resendData)
                        {
                            break;
                        }
                    }
                }
                // publish last value if no queuing or no items are queued
                else
                {
                    m_logger.DequeueValue(
                        m_lastValue.WrappedValue,
                        m_lastValue.StatusCodeValue,
                        m_lastValue.StatusCode.Overflow,
                        Id);
                    PublishObservedValue(
                        context, notifications, diagnostics, m_lastValue, m_lastError!, m_finalValuePending);
                    if (m_lastValueOptional)
                    {
                        batch?.MarkOptional(notifications.Count - 1);
                    }
                }

                bool moreValuesToPublish = m_dataChangeQueueHandler?.ItemsInQueue > 0;

                // reset state variables.
                m_readyToPublish = moreValuesToPublish;
                m_readyToTrigger = moreValuesToPublish;
                m_resendData = false;
                m_triggered = false;

                return moreValuesToPublish;
            }
        }

        /// <summary>
        /// Publishes a single data change notification.
        /// </summary>
        /// <param name="context">The context of the Publish request.</param>
        /// <param name="notifications">The queue the notification is added to.</param>
        /// <param name="diagnostics">The queue the diagnostic info is added to.</param>
        /// <param name="value">The value to publish.</param>
        /// <param name="error">The error that belongs to the value.</param>
        private bool Publish(
            OperationContext context,
            Queue<MonitoredItemNotification> notifications,
            Queue<DiagnosticInfo> diagnostics,
            DataValue value,
            ServiceResult error)
        {
            // set semantics changed bit.
            if (m_semanticsChanged)
            {
                value = value.WithStatus(value.StatusCode.SetSemanticsChanged(true));

                if (error != null)
                {
                    error = new ServiceResult(
                        error.NamespaceUri,
                        error.StatusCode.SetSemanticsChanged(true),
                        error.LocalizedText,
                        error.AdditionalInfo,
                        error.InnerResult);
                }

                m_semanticsChanged = false;
            }

            // set structure changed bit.
            if (m_structureChanged)
            {
                value = value.WithStatus(value.StatusCode.SetStructureChanged(true));

                if (error != null)
                {
                    error = new ServiceResult(
                        error.NamespaceUri,
                        error.StatusCode.SetStructureChanged(true),
                        error.LocalizedText,
                        error.AdditionalInfo,
                        error.InnerResult);
                }

                m_structureChanged = false;
            }

            // select the translation the session prefers for a localized text value
            // (Part 4 5.4); the queued value keeps all its translations.
            if (ResourceManager.CanTranslateValue(value.WrappedValue) &&
                m_server.TryGetResourceManager() is { } resourceManager)
            {
                value = value.WithWrappedValue(
                    resourceManager.TranslateValue(context.PreferredLocales, value.WrappedValue));
            }

            // apply timestamp filter.
            if (m_timestampsToReturn is not TimestampsToReturn.Server and not TimestampsToReturn.Both)
            {
                value = value.WithServerTimestamp(DateTimeUtc.MinValue);
            }

            if (m_timestampsToReturn is not TimestampsToReturn.Source and not TimestampsToReturn.Both)
            {
                value = value.WithSourceTimestamp(DateTimeUtc.MinValue);
            }

            // a value type: the queue and the message's array hold it inline, no allocation.
            ServerUtils.ReportPublishValue(NodeId, Id, value);
            notifications.Enqueue(new MonitoredItemNotification
            {
                ClientHandle = ClientHandle,
                Value = value
            });
            if (m_publishingFinalValue)
            {
                m_valuePublication?.TrackNotification(notifications);
            }

            // update diagnostic info.
            DiagnosticInfo? diagnosticInfo = null;

            if ((DiagnosticsMasks & DiagnosticsMasks.OperationAll) != 0)
            {
                diagnosticInfo = ServerUtils.CreateDiagnosticInfo(m_server, context, error!, m_logger);
            }

            diagnostics.Enqueue(diagnosticInfo!);

            return false;
        }

        /// <summary>
        /// The number of milliseconds until the next sample.
        /// </summary>
        public int TimeToNextSample
        {
            get
            {
                lock (m_lock)
                {
                    if (MonitoringMode == MonitoringMode.Disabled)
                    {
                        return int.MaxValue;
                    }

                    // node manager responsible for ensuring correct sampling.
                    if (m_sourceSamplingInterval > 0)
                    {
                        return 0;
                    }

                    long now = m_timeProvider.GetTimestampMilliseconds();

                    if (m_nextSamplingTime <= now)
                    {
                        return 0;
                    }

                    return (int)(m_nextSamplingTime - now);
                }
            }
        }

        private protected override void QueueNodeIdUnknown()
        {
            base.QueueNodeIdUnknown();
            // a disabled item queues nothing (Part 4, 5.13.4.1); m_isDeleted is kept and
            // the notification is queued when the item leaves DISABLED.
            if (MonitoringMode == MonitoringMode.Disabled)
            {
                return;
            }

            DataValue value = CreateNodeIdUnknownValue();
            var error = new ServiceResult(StatusCodes.BadNodeIdUnknown);

            AddRequiredValueToQueue(
                value,
                error,
                replaceExisting: true);
        }

        private DataValue CreateNodeIdUnknownValue()
        {
            DateTime utcNow = m_timeProvider.GetUtcNow().UtcDateTime;
            return new DataValue(
                Variant.Null,
                StatusCodes.BadNodeIdUnknown,
                utcNow,
                utcNow);
        }

        private static bool IsBadNodeIdUnknown(in DataValue value, ServiceResult? error)
        {
            if (error?.StatusCode.Code == StatusCodes.BadNodeIdUnknown.Code)
            {
                return true;
            }

            return !value.IsNull && value.StatusCodeValue == StatusCodes.BadNodeIdUnknown.Code;
        }

        /// <summary>
        /// Applies the filter to value to determine if the new value should be kept.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="value"/> is the default/null DataValue.</exception>
        private bool ApplyFilter(in DataValue value, ServiceResult error)
        {
            if (value.IsNull)
            {
                throw new ArgumentException("value cannot be null/default", nameof(value));
            }

            return ValueChanged(
                value,
                error,
                m_lastValue,
                m_lastError!,
                (FilterToUse as DataChangeFilter)!,
                m_range);
        }

        /// <summary>
        /// This item's source-emission admission, carried through the value queue calls while its lock is held.
        /// </summary>
        private NodeManagerEventSources.SourceEmissionAdmission? m_admittedSourceEmission;

        /// <summary>
        /// Indicates that the current value queue call carries an initial value.
        /// </summary>
        private bool m_admittedInitialValue;

        private string? m_indexRange;
        private NumericRange m_parsedIndexRange;
        private double m_range;
        private RangeSubscriber? m_rangeSubscriber;
        private double m_declaredMinimumInterval;
        private long m_lastSourceRead;
        private long m_lastSampleTime;
        private DataValue m_lastValue;
        private bool m_lastValueOptional;
        private ServiceResult? m_lastError;
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
            Justification = "Disposed by DisposeQueueHandlers, which the base Dispose calls once disposal is final.")]
        private DataChangeQueueHandler? m_dataChangeQueueHandler;
        private readonly IDataChangeMonitoredItemQueue? m_restoredDataChangeQueue;
        private bool m_semanticsChanged;
        private bool m_structureChanged;

        /// <summary>
        /// The subscriber a source was asked for: its session as long as the grants stay the same, and its secure
        /// channel, or the owner of an item that belongs to no session.
        /// </summary>
        private sealed class RangeSubscriber(OperationContext context)
        {
            public bool IsSubscriberOf(OperationContext other)
            {
                return ReferenceEquals(m_authorization, other.NotificationAuthorization) &&
                    (m_authorization != null || ReferenceEquals(m_identity, other.UserIdentity)) &&
                    m_secureChannelId == GetSecureChannelId(other);
            }

            private static string GetSecureChannelId(OperationContext context)
            {
                return context.ChannelContext?.SecureChannelId ?? string.Empty;
            }

            private readonly NotificationAuthorization? m_authorization = context.NotificationAuthorization;
            private readonly IUserIdentity? m_identity = context.UserIdentity;
            private readonly string m_secureChannelId = GetSecureChannelId(context);
        }
    }
}
