// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A monitored item that reports the events of a notifier through an <see cref="Ua.EventFilter"/>.
    /// </summary>
    public sealed partial class EventMonitoredItem : MonitoredItem, IEventMonitoredItem
    {
        /// <summary>
        /// Initializes a new event monitored item.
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
        /// <param name="originalFilter">The event filter requested by the client.</param>
        /// <param name="filterToUse">The validated event filter.</param>
        /// <param name="samplingInterval">The sampling interval used to initialize the instance.</param>
        /// <param name="queueSize">The queue size used to initialize the instance.</param>
        /// <param name="discardOldest">The discard-oldest flag used to initialize the instance.</param>
        /// <param name="createDurable">The create-durable flag used to initialize the instance.</param>
        /// <param name="timeProvider">The time provider used to initialize the instance.</param>
        /// <exception cref="ArgumentException">The filter is not an <see cref="Ua.EventFilter"/>.</exception>
        public EventMonitoredItem(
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
                samplingInterval,
                queueSize,
                discardOldest,
                createDurable,
                timeProvider,
                null)
        {
        }

        /// <summary>
        /// Initializes an item with a source generation resolved before native registration.
        /// </summary>
        internal EventMonitoredItem(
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
                RequireEventFilter(originalFilter),
                filterToUse,
                samplingInterval,
                queueSize,
                discardOldest,
                0,
                createDurable,
                timeProvider,
                sourceGeneration,
                GetTypeMask(itemToMonitor))
        {
            CompleteCreate();
        }

        /// <summary>
        /// Restores an event monitored item after a restart.
        /// </summary>
        /// <param name="server">The server owning the persisted queues.</param>
        /// <param name="nodeManager">The node manager owning the source.</param>
        /// <param name="managerHandle">The source handle.</param>
        /// <param name="storedMonitoredItem">The persisted item state.</param>
        /// <param name="timeProvider">The optional time provider.</param>
        public EventMonitoredItem(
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
        internal EventMonitoredItem(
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
        internal EventMonitoredItem(
            IServerInternal server,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider = null)
            : this(server, storedMonitoredItem, timeProvider, null, null, null)
        {
        }

        /// <summary>
        /// Restores persisted queues with an optional real source binding.
        /// </summary>
        private EventMonitoredItem(
            IServerInternal server,
            IStoredMonitoredItem storedMonitoredItem,
            TimeProvider? timeProvider,
            IAsyncNodeManager? nodeManager,
            NodeHandle? managerHandle,
            NodeManagerGeneration? sourceGeneration)
            : base(
                server, RequireEventItem(storedMonitoredItem), timeProvider,
                nodeManager, managerHandle, sourceGeneration)
        {
            m_restoredEventQueue = storedMonitoredItem.RestoredEventQueue;

            // without this the first transition out of filter scope after a restart is
            // dropped, because the item would not know the client had been told about the
            // condition.
            ArrayOf<string> filteredRetainConditionIds =
                storedMonitoredItem.FilteredRetainConditionIds;

            if (!filteredRetainConditionIds.IsEmpty)
            {
                m_filteredRetainConditionIds = [.. filteredRetainConditionIds];
            }

            RestoreQueue();
            CompleteRestore(ItemsInQueue);
        }

        /// <summary>
        /// An event item restores only a stored event item.
        /// </summary>
        private static IStoredMonitoredItem RequireEventItem(IStoredMonitoredItem storedMonitoredItem)
        {
            if ((storedMonitoredItem.TypeMask & MonitoredItemTypeMask.Events) == 0)
            {
                throw new ArgumentException(
                    "The stored item is a data change item; restore it as a DataChangeMonitoredItem.",
                    nameof(storedMonitoredItem));
            }
            return storedMonitoredItem;
        }

        /// <summary>
        /// An event item always takes an event filter: the kind of an item is fixed when it
        /// is created.
        /// </summary>
        private static MonitoringFilter RequireEventFilter(MonitoringFilter? filter)
        {
            if (filter is not Opc.Ua.EventFilter)
            {
                throw new ArgumentException(
                    "An event monitored item requires an EventFilter; create a DataChangeMonitoredItem.",
                    nameof(filter));
            }
            return filter;
        }

        /// <summary>
        /// The type mask of an event item: it monitors all events when it monitors the Server object.
        /// </summary>
        private static int GetTypeMask(ReadValueId itemToMonitor)
        {
            int typeMask = MonitoredItemTypeMask.Events;
            if (itemToMonitor.NodeId == Objects.Server)
            {
                typeMask |= MonitoredItemTypeMask.AllEvents;
            }
            return typeMask;
        }

        /// <inheritdoc/>
        public override IEventMonitoredItem EventItem => this;

        /// <inheritdoc/>
        public override ISampledDataChangeMonitoredItem? DataChangeItem => null;

        /// <inheritdoc/>
        public override bool Publish(
            OperationContext context,
            Queue<MonitoredItemNotification> dataChanges,
            Queue<DiagnosticInfo> dataChangeDiagnostics,
            Queue<QueuedEvent> events,
            uint maxNotificationsPerPublish,
            ILogger logger)
        {
            return Publish(context, events, maxNotificationsPerPublish);
        }

        /// <inheritdoc/>
        public override int ItemsInQueue
        {
            get
            {
                lock (m_lock)
                {
                    return m_eventQueueHandler?.ItemsInQueue ?? 0;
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
            if ((originalFilter != null && originalFilter is not Opc.Ua.EventFilter) ||
                (filterToUse != null && filterToUse is not Opc.Ua.EventFilter))
            {
                return StatusCodes.BadFilterNotAllowed;
            }

            lock (m_lock)
            {
                MonitoringFilter? previousFilterToUse = FilterToUse;
                uint previousClientHandle = ClientHandle;

                // the queued events are brought in line with the new select clauses and client
                // handle when they are published; registering that cannot fail.
                RebuildQueuedEventFields(
                    previousFilterToUse,
                    filterToUse,
                    previousClientHandle,
                    clientHandle);

                DiagnosticsMasks = diagnosticsMasks;
                m_timestampsToReturn = timestampsToReturn;
                ClientHandle = clientHandle;
                m_discardOldest = discardOldest;

                Filter = originalFilter;

                DiscardFilteredRetainStateOnWhereClauseChange(previousFilterToUse, filterToUse);

                SetSamplingInterval(samplingInterval);
                QueueSize = queueSize;

                m_filterToUse = filterToUse;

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
                stored.FilteredRetainConditionIds = m_filteredRetainConditionIds?.Count > 0
                    ? [.. m_filteredRetainConditionIds]
                    : ArrayOf<string>.Null;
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
                        QueueSize = 1000;
                    }

                    m_eventQueueHandler ??= new EventQueueHandler(
                        IsDurable,
                        m_monitoredItemQueueFactory,
                        Id,
                        m_server.Telemetry,
                        QueueOverflowHandler,
                        null);
                    m_eventQueueHandler.IsConditionEvent = IsConditionEvent;
                    m_eventQueueHandler.SetQueueSize(QueueSize, m_discardOldest);
                    break;
                case MonitoringMode.Disabled:
                    m_eventQueueHandler?.Dispose();
                    m_eventQueueHandler = null;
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
                        QueueSize = 1000;
                    }

                    IEventMonitoredItemQueue? restoredQueue = m_restoredEventQueue;
                    if (restoredQueue == null)
                    {
                        try
                        {
                            restoredQueue = m_subscriptionStore.RestoreEventMonitoredItemQueue(Id);
                        }
                        catch (Exception ex)
                        {
                            m_logger.FailedToRestoreQueueForMonitoredItem2(ex, Id, SubscriptionId);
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
                        m_eventQueueHandler = new EventQueueHandler(
                            restoredQueue,
                            m_discardOldest,
                            m_server.Telemetry,
                            QueueOverflowHandler,
                            null);
                        m_eventQueueHandler.IsConditionEvent = IsConditionEvent;

                        // the queue may have been persisted with a size that was
                        // revised since, e.g. a literal size of 1 before queueSize 1
                        // was mapped to the server minimum (Part 4 §7.21).
                        if (restoredQueue.QueueSize != QueueSize)
                        {
                            m_eventQueueHandler.SetQueueSize(QueueSize, m_discardOldest);
                        }
                    }
                    else
                    {
                        // create new queue
                        m_eventQueueHandler = new EventQueueHandler(
                            IsDurable,
                            m_monitoredItemQueueFactory,
                            Id,
                            m_server.Telemetry,
                            QueueOverflowHandler,
                            null);
                        m_eventQueueHandler.IsConditionEvent = IsConditionEvent;
                        if (m_queueRestoreStaged)
                        {
                            m_eventQueueHandler.RestorableQueue?.BeginRestore();
                        }
                        m_eventQueueHandler.SetQueueSize(QueueSize, m_discardOldest);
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
            m_eventQueueHandler?.Clear();
            m_filteredRetainConditionIds?.Clear();
        }

        private protected override void DisposeQueueHandlers()
        {
            EventQueueHandler? eventQueueHandler;
            lock (m_lock)
            {
                eventQueueHandler = m_eventQueueHandler;

                // nothing is queued any more once the item is disposed.
                eventQueueHandler?.ReleaseBudget();
            }

            eventQueueHandler?.Dispose();
        }

        private protected override void AddRestorableQueues(List<IRestorableMonitoredItemQueue> queues)
        {
            AddRestorableQueue(queues, m_eventQueueHandler?.RestorableQueue);
            AddRestorableQueue(queues, m_restoredEventQueue as IRestorableMonitoredItemQueue);
        }

        /// <summary>
        /// The event filter used by the monitored item.
        /// </summary>
        public EventFilter? EventFilter => Filter as EventFilter;

        /// <summary>
        /// Brings events that were queued before a modification in line with the new
        /// select clauses and client handle.
        /// </summary>
        /// <remarks>
        /// Event fields are resolved when the event is queued, but the client decodes every
        /// EventFieldList it receives after the modification with the new select clauses
        /// (Part 4, 7.25.3). Queued events are therefore resolved again from their filter
        /// target when they are published. An event without one (restored from a durable or
        /// redundant queue) keeps
        /// the values of the clauses selected before and reports the new ones as null; only
        /// an event none of whose fields is still selected is dropped, which is reported to
        /// the client as an event queue overflow.
        /// </remarks>
        private void RebuildQueuedEventFields(
            MonitoringFilter? previousFilter,
            MonitoringFilter? newFilter,
            uint previousClientHandle,
            uint clientHandle)
        {
            if (m_eventQueueHandler == null ||
                m_eventQueueHandler.ItemsInQueue == 0 ||
                newFilter is not Opc.Ua.EventFilter filter)
            {
                return;
            }

            ArrayOf<SimpleAttributeOperand> previousSelectClauses =
                (previousFilter as EventFilter)?.SelectClauses ?? default;
            bool selectClausesChanged = !AreSelectClausesEqual(
                previousSelectClauses,
                filter.SelectClauses);

            if (!selectClausesChanged)
            {
                if (previousClientHandle != clientHandle)
                {
                    m_eventQueueHandler.TransformQueuedEvents(new QueuedEventFieldsTransform(
                        this,
                        previousSelectClauses,
                        null,
                        null,
                        clientHandle));
                }

                return;
            }

            var context = new FilterContext(
                m_server.NamespaceUris,
                m_server.TypeTree,
                Session?.PreferredLocales!,
                m_server.Telemetry);

            m_eventQueueHandler.TransformQueuedEvents(new QueuedEventFieldsTransform(
                this,
                previousSelectClauses,
                filter,
                context,
                clientHandle));
        }

        /// <summary>
        /// The largest number of transforms a queued event of this item goes through when
        /// it is published.
        /// </summary>
        internal int PendingQueuedEventTransformSteps
        {
            get
            {
                lock (m_lock)
                {
                    return m_eventQueueHandler?.PendingTransformSteps ?? 0;
                }
            }
        }

        /// <summary>
        /// Brings a queued event in line with the select clauses and client handle of the
        /// item after one or more modifications.
        /// </summary>
        /// <remarks>
        /// Each modification supersedes the previous ones: an event with a filter target is
        /// resolved again with the latest select clauses, and one without is moved from the
        /// layout it was queued with onto the latest select clauses. Successive
        /// modifications therefore combine into one transform per segment of queued events,
        /// whatever their number.
        /// </remarks>
        private sealed class QueuedEventFieldsTransform : QueuedEventTransform
        {
            /// <summary>
            /// Creates the transform of one modification.
            /// </summary>
            /// <param name="owner">The item whose events are transformed.</param>
            /// <param name="previousSelectClauses">The select clauses the events were queued with.</param>
            /// <param name="filter">The new filter, or <c>null</c> when the select clauses
            /// are unchanged and only the client handle changes.</param>
            /// <param name="context">The context to resolve the new select clauses with.</param>
            /// <param name="clientHandle">The new client handle.</param>
            public QueuedEventFieldsTransform(
                EventMonitoredItem owner,
                ArrayOf<SimpleAttributeOperand> previousSelectClauses,
                EventFilter? filter,
                FilterContext? context,
                uint clientHandle)
            {
                m_owner = owner;
                m_previousSelectClauses = previousSelectClauses;
                m_filter = filter;
                m_context = context;
                m_clientHandle = clientHandle;
            }

            public override QueuedEvent? Apply(QueuedEvent fields)
            {
                if (m_filter == null)
                {
                    return fields.WithClientHandle(m_clientHandle);
                }

                if (fields.Handle is not IFilterTarget target)
                {
                    // where each new select clause was in the layout the event was queued
                    // with, for the events without a filter target, e.g. restored from a
                    // durable queue.
                    m_previousIndexes ??= MapSelectClauses(
                        m_previousSelectClauses,
                        m_filter.SelectClauses);
                    return ProjectEventFields(fields, m_previousIndexes, m_clientHandle);
                }

                // a trailing filtered retain event keeps its FilteredRetainTarget handle,
                // so the rebuilt fields report the same Retain override.
                return m_owner.GetEventFields(m_context!, m_filter, target).WithClientHandle(m_clientHandle);
            }

            public override QueuedEventTransform Then(QueuedEventTransform next)
            {
                if (next is not QueuedEventFieldsTransform later || !ReferenceEquals(later.m_owner, m_owner))
                {
                    return base.Then(next);
                }

                // the later modification decides the client handle and, when it changed
                // them, the select clauses; the events keep the layout they were queued with.
                return new QueuedEventFieldsTransform(
                    m_owner,
                    m_previousSelectClauses,
                    later.m_filter ?? m_filter,
                    later.m_filter != null ? later.m_context : m_context,
                    later.m_clientHandle);
            }

            private readonly EventMonitoredItem m_owner;
            private readonly ArrayOf<SimpleAttributeOperand> m_previousSelectClauses;
            private readonly EventFilter? m_filter;
            private readonly FilterContext? m_context;
            private readonly uint m_clientHandle;
            private int[]? m_previousIndexes;
        }

        /// <summary>
        /// Returns for every current select clause the index of the identical previous
        /// clause, or -1 when the clause is new.
        /// </summary>
        private static int[] MapSelectClauses(
            ArrayOf<SimpleAttributeOperand> previous,
            ArrayOf<SimpleAttributeOperand> current)
        {
            int[] previousIndexes = new int[current.Count];
            for (int ii = 0; ii < current.Count; ii++)
            {
                previousIndexes[ii] = -1;
                if (current[ii] == null)
                {
                    continue;
                }

                for (int jj = 0; jj < previous.Count; jj++)
                {
                    if (Utils.IsEqual(previous[jj], current[ii]))
                    {
                        previousIndexes[ii] = jj;
                        break;
                    }
                }
            }

            return previousIndexes;
        }

        /// <summary>
        /// Moves the fields of a queued event that cannot be resolved again onto the new
        /// select clauses: a field selected before keeps its value, a new one is null. An
        /// event none of whose fields is selected any more is dropped.
        /// </summary>
        private static QueuedEvent? ProjectEventFields(
            QueuedEvent fields,
            int[] previousIndexes,
            uint clientHandle)
        {
            var eventFields = new List<Variant>(previousIndexes.Length);
            bool anyMapped = false;
            foreach (int previousIndex in previousIndexes)
            {
                if (previousIndex >= 0 && previousIndex < fields.EventFields.Count)
                {
                    eventFields.Add(fields.EventFields[previousIndex]);
                    anyMapped = true;
                }
                else
                {
                    eventFields.Add(Variant.Null);
                }
            }

            if (!anyMapped)
            {
                return null;
            }

            return new QueuedEvent(new EventFieldList
            {
                ClientHandle = clientHandle,
                EventFields = eventFields
            });
        }

        private static bool AreSelectClausesEqual(
            ArrayOf<SimpleAttributeOperand> previous,
            ArrayOf<SimpleAttributeOperand> current)
        {
            if (previous.Count != current.Count)
            {
                return false;
            }

            for (int ii = 0; ii < previous.Count; ii++)
            {
                if (!Utils.IsEqual(previous[ii], current[ii]))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Admits an event only in the epoch that authorized its delivery.
        /// </summary>
        internal void QueueEventIfCurrent(
            ISession? session,
            NotificationAuthorization? authorization,
            IFilterTarget target,
            SharedEventFilterKey? key,
            SharedEventEvaluation? evaluation,
            NodeManagerGeneration? admittedGeneration = null,
            bool? bypassFilter = null)
        {
            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    return;
                }
                if (!ReferenceEquals(session, Session) ||
                    !NotificationAuthorization.IsCurrent(session, authorization))
                {
                    return;
                }
                if (evaluation != null)
                {
                    QueueSharedEvent(target, key!, evaluation, admittedGeneration);
                }
                else
                {
                    QueueAdmittedEvent(target, admittedGeneration, bypassFilter);
                }
                if (!NotificationAuthorization.IsCurrent(session, authorization))
                {
                    ClearQueuedNotifications();
                }
            }
        }

        /// <summary>
        /// Whether the item is monitoring all events produced by the server.
        /// </summary>
        public bool MonitoringAllEvents => NodeId == ObjectIds.Server;

        /// <summary>
        /// Returns which select clauses of <paramref name="filter"/> are rejected. They are
        /// determined once per filter, because a rejected clause stays unvalidated and
        /// validating it again for every event would repeat the failing (and possibly
        /// throwing) validation for every event the item receives. Clauses restored without
        /// validation are validated here.
        /// </summary>
        private bool[] GetRejectedSelectClauses(IFilterContext context, EventFilter filter)
        {
            RejectedSelectClauses? cached = m_rejectedSelectClauses;
            if (cached != null && ReferenceEquals(cached.Filter, filter))
            {
                return cached.Rejected;
            }

            ArrayOf<SimpleAttributeOperand> clauses = filter.SelectClauses;
            bool[] rejected = new bool[clauses.Count];
            for (int ii = 0; ii < rejected.Length; ii++)
            {
                SimpleAttributeOperand clause = clauses[ii];
                rejected[ii] = clause == null ||
                    (!clause.Validated && ServiceResult.IsBad(clause.Validate(context, 0)));
            }

            m_rejectedSelectClauses = new RejectedSelectClauses(filter, rejected);
            return rejected;
        }

        /// <summary>
        /// The rejected select clauses of one event filter.
        /// </summary>
        private sealed class RejectedSelectClauses
        {
            public RejectedSelectClauses(EventFilter filter, bool[] rejected)
            {
                Filter = filter;
                Rejected = rejected;
            }

            public EventFilter Filter { get; }

            public bool[] Rejected { get; }
        }

        /// <summary>
        /// Fetches the event fields from the event.
        /// </summary>
        private QueuedEvent GetEventFields(
            FilterContext context,
            EventFilter filter,
            IFilterTarget instance)
        {
            return CreateQueuedEvent(instance, EvaluateEventFields(context, filter, instance));
        }

        /// <summary>
        /// Creates the queued event of this item for event field values.
        /// </summary>
        /// <remarks>
        /// The fields are a value held in the queue of the item, so only the field values
        /// are allocated (and shared by a group of items, see SharedEventEvaluation).
        /// </remarks>
        private QueuedEvent CreateQueuedEvent(
            IFilterTarget instance,
            Variant[] eventFieldValues,
            SharedEventEvaluation? sharedEvaluation = null)
        {
            var fields = new EventFieldList
            {
                ClientHandle = ClientHandle,
                EventFields = eventFieldValues
            };
            object? stamp = null;
            EventManager? eventManager = m_server.TryGetEventManager();
            if (eventManager != null)
            {
                // with a shared evaluation the stamp depends only on the event and the shared
                // field values, so it is created once for the group.
                stamp = sharedEvaluation != null
                    ? eventManager.RegisterEventFields(
                        fields.EventFields,
                        instance,
                        sharedEvaluation.GetFieldsStamp(eventManager, instance, eventFieldValues))
                    : eventManager.RegisterEventFields(fields.EventFields, instance);
            }
            var queuedEvent = new QueuedEvent(fields, instance, stamp);
            return sharedEvaluation != null && m_eventQueueHandler?.HasBudget == true
                ? sharedEvaluation.WithValueSize(m_server.DefaultSystemContext, queuedEvent, eventFieldValues)
                : queuedEvent;
        }

        /// <summary>
        /// Reads the values of the select clauses from the event.
        /// </summary>
        private Variant[] EvaluateEventFields(
            FilterContext context,
            EventFilter filter,
            IFilterTarget instance)
        {
            // fetch the event fields.
            bool[] rejected = GetRejectedSelectClauses(context, filter);
            var eventFieldValues = new Variant[rejected.Length];
            for (int ii = 0; ii < rejected.Length; ii++)
            {
                // a select clause rejected in the EventFilterResult returns a null field
                // (Part 4 §7.22.3).
                if (rejected[ii])
                {
                    continue;
                }

                SimpleAttributeOperand clause = filter.SelectClauses[ii];

                // get the value of the attribute (apply localization).
                Variant value = instance.GetAttributeValue(
                    context,
                    clause.TypeDefinitionId,
                    clause.BrowsePath,
                    clause.AttributeId,
                    clause.ParsedIndexRange);

                // a missing value stays a null field.
                if (!value.IsNull)
                {
                    // Translate text values and supported structures without changing the source event.
                    if (ResourceManager.CanTranslateValue(value) &&
                        m_server.TryGetResourceManager() is { } resourceManager)
                    {
                        value = resourceManager.TranslateValue(context.PreferredLocales, value);
                    }

                    eventFieldValues[ii] = value;
                }
            }
            return eventFieldValues;
        }

        /// <summary>
        /// Returns the context to evaluate the event filter with. The context only carries
        /// the server tables and the preferred locales of the session, so it is created again
        /// only when the session replaces its locales (or the item moves to another session).
        /// </summary>
        private FilterContext GetEventFilterContext(out string[]? preferredLocales)
        {
            preferredLocales = Session?.PreferredLocales;
            EventFilterContext? cached = m_eventFilterContext;
            if (cached == null || !ReferenceEquals(cached.PreferredLocales, preferredLocales))
            {
                cached = new EventFilterContext(
                    preferredLocales,
                    new FilterContext(
                        m_server.NamespaceUris,
                        m_server.TypeTree,
                        preferredLocales!,
                        m_server.Telemetry));
                m_eventFilterContext = cached;
            }
            return cached.Context;
        }

        /// <summary>
        /// The event filter context and the locales it was created for.
        /// </summary>
        private sealed class EventFilterContext
        {
            public EventFilterContext(string[]? preferredLocales, FilterContext context)
            {
                PreferredLocales = preferredLocales;
                Context = context;
            }

            public string[]? PreferredLocales { get; }

            public FilterContext Context { get; }
        }

        /// <summary>
        /// Adds an event to the queue.
        /// </summary>
        public void QueueEvent(IFilterTarget instance)
        {
            QueueEvent(instance, false);
        }

        /// <summary>
        /// Adds an event to the queue.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="instance"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <param name="instance">The filter target.</param>
        /// <param name="bypassFilter">The bypass-filter flag supplied by the caller.</param>
        public void QueueEvent(IFilterTarget instance, bool bypassFilter)
        {
            QueueEventCore(instance, bypassFilter, TakeAdmittedSourceGeneration());
        }

        /// <summary>
        /// Queues an event through <see cref="QueueEvent(IFilterTarget, bool)"/> while carrying the source
        /// admission the caller already holds.
        /// </summary>
        private void QueueAdmittedEvent(
            IFilterTarget instance,
            NodeManagerGeneration? admittedGeneration,
            bool? bypassFilter = null)
        {
            NodeManagerGeneration? previous = m_admittedSourceGeneration;
            m_admittedSourceGeneration = admittedGeneration;
            try
            {
                if (bypassFilter is { } bypass)
                {
                    QueueEvent(instance, bypass);
                }
                else
                {
                    QueueEvent(instance);
                }
            }
            finally
            {
                m_admittedSourceGeneration = previous;
            }
        }

        /// <summary>
        /// Takes this item's locked delivery admission without lending it to another item or thread.
        /// </summary>
        private NodeManagerGeneration? TakeAdmittedSourceGeneration()
        {
            if (!m_lock.IsHeldByCurrentThread)
            {
                return null;
            }
            NodeManagerGeneration? admitted = m_admittedSourceGeneration;
            m_admittedSourceGeneration = null;
            return admitted;
        }

        private void QueueEventCore(
            IFilterTarget instance,
            bool bypassFilter,
            NodeManagerGeneration? admittedGeneration)
        {
            if (instance == null)
            {
                throw new ArgumentNullException(nameof(instance));
            }
            bool capturedSourceEmission = admittedGeneration is not null;
            NodeManagerEventSources.SourceEmissionAdmission? emission = null;
            bool admitted = capturedSourceEmission ||
                NodeManagerEventSources.TryCaptureSourceEmission(
                    m_server,
                    NodeManager,
                    out emission,
                    Generation,
                    isGlobalServerEventSink: MonitoringAllEvents);
            using NodeManagerEventSources.SourceEmissionAdmission? emissionLease = emission;
            if (!admitted)
            {
                return;
            }
            m_server.TryGetEventManager()?.AdmitEvent(m_server.DefaultSystemContext, instance);

            // the evaluation shared by the items with an equal filter, when the event
            // consumer offers one for this event.
            SharedEventEvaluation? sharedEvaluation = TakeSharedEvaluation(
                instance,
                out SharedEventFilterKey? sharedKey);

            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    return;
                }
                EnsureNotificationAuthorizationLocked();
                if (!CanUseEventSource(admittedGeneration) ||
                    (!capturedSourceEmission && !CanQueueSourceEmission()))
                {
                    return;
                }

                // can't do anything if queuing is disabled.
                if (m_eventQueueHandler == null)
                {
                    return;
                }

                //Check for duplicates and discard
                if (m_eventQueueHandler.IsEventContainedInQueue(instance))
                {
                    return;
                }

                FilterContext context = GetEventFilterContext(out string[]? preferredLocales);

                // event filter must be specified.
                if (FilterToUse is not Opc.Ua.EventFilter filter)
                {
                    throw new ServiceResultException(StatusCodes.BadInternalError);
                }

                // the shared evaluation was made for the filter and locales the event was
                // grouped by; an item modified since then evaluates the event itself.
                if (sharedKey == null || !sharedKey.Matches(filter, preferredLocales))
                {
                    sharedEvaluation = null;
                }

                // apply filter first: an event the where clause would have rejected was
                // never going to be queued, so it must not count as a queue overflow.
                bool overrideRetain = false;
                if (!bypassFilter)
                {
                    bool passedFilter = sharedEvaluation != null
                        ? sharedEvaluation.PassesWhereClause(context, filter, instance)
                        : filter.WhereClause.Evaluate(context, instance);
                    if (!ApplyFilteredRetain(filter, instance, passedFilter, out overrideRetain))
                    {
                        return;
                    }
                }

                // check for space in the queue only for events that passed the filter.
                if (m_eventQueueHandler.SetQueueOverflowIfFull())
                {
                    // the incoming event is lost (OPC 10000-9 5.11.4).
                    m_eventQueueHandler.TrackDiscardedEvent(instance);
                    return;
                }

                // check for memory before the fields are allocated.
                UseEventQueueBudget();
                if (!m_eventQueueHandler.TryReserveMemory(filter.SelectClauses.Count, instance))
                {
                    // the overflow has to be reported, even when nothing is queued.
                    SignalEventsAvailable();
                    return;
                }

                // fetch the event fields. The trailing filtered retain event reads them
                // through a wrapper that reports Retain = false to this client only. The
                // wrapper stays the handle of the queued event, so a later change of the
                // select clauses rebuilds its fields with the same Retain override. Its
                // fields are this item's own, the other fields are shared by the group.
                QueuedEvent fields;
                if (overrideRetain)
                {
                    fields = GetEventFields(context, filter, new FilteredRetainTarget(instance));
                }
                else if (sharedEvaluation != null)
                {
                    fields = CreateQueuedEvent(
                        instance,
                        sharedEvaluation.GetEventFields(this, context, filter, instance),
                        sharedEvaluation);
                }
                else
                {
                    fields = GetEventFields(context, filter, instance);
                }
                NodeManagerGeneration? previous = m_admittedSourceGeneration;
                m_admittedSourceGeneration = admittedGeneration ?? emission?.Generation;
                try
                {
                    QueueEvent(fields);
                }
                finally
                {
                    m_admittedSourceGeneration = previous;
                }
            }
        }

        /// <summary>
        /// Adds an event to the queue.
        /// </summary>
        /// <param name="fields">The queued event.</param>
        public void QueueEvent(QueuedEvent fields)
        {
            QueueEventFields(fields, TakeAdmittedSourceGeneration());
        }

        private void QueueEventFields(
            QueuedEvent fields,
            NodeManagerGeneration? admittedGeneration)
        {
            bool capturedSourceEmission = admittedGeneration is not null;
            NodeManagerEventSources.SourceEmissionAdmission? emission = null;
            bool admitted = capturedSourceEmission ||
                NodeManagerEventSources.TryCaptureSourceEmission(
                    m_server,
                    NodeManager,
                    out emission,
                    Generation,
                    isGlobalServerEventSink: MonitoringAllEvents);
            using NodeManagerEventSources.SourceEmissionAdmission? emissionLease = emission;
            if (!admitted)
            {
                return;
            }
            m_server.TryGetEventManager()?.AdmitEventFields(fields);
            lock (m_lock)
            {
                if (m_isDisposed)
                {
                    return;
                }
                EnsureNotificationAuthorizationLocked();
                if (!CanUseEventSource(admittedGeneration) ||
                    (!capturedSourceEmission && !CanQueueSourceEmission()))
                {
                    return;
                }
                UseEventQueueBudget();
                m_eventQueueHandler!.QueueEvent(fields);
                SignalEventsAvailable();
            }
        }

        /// <summary>
        /// The item receives events before it is assigned to its subscription. They are
        /// charged here, because no other event may follow.
        /// </summary>
        private protected override void OnSubscriptionAssigned()
        {
            if (!m_isDisposed && m_eventQueueHandler != null)
            {
                UseEventQueueBudget();
            }
        }

        /// <summary>
        /// Charges the queue to the budget of the subscription. This happens when the item is
        /// assigned to the subscription, or with the first event of a queue created later.
        /// </summary>
        private void UseEventQueueBudget()
        {
            if (!m_eventQueueHandler!.HasBudget && m_subscription is Subscription subscription)
            {
                m_eventQueueHandler.UseBudget(subscription.EventQueueBudget, m_server.DefaultSystemContext);
            }
        }

        /// <summary>
        /// Tells the subscription that the item has events, or the loss of events, to report.
        /// </summary>
        private void SignalEventsAvailable()
        {
            m_readyToPublish = true;
            m_readyToTrigger = true;
            SignalReady();
        }

        /// <summary>
        /// Returns true if the queued event handle is a Condition event.
        /// </summary>
        /// <remarks>
        /// Conditions report their events as an <see cref="InstanceStateSnapshot"/> of the
        /// <see cref="ConditionState"/>; other sources may queue the event state itself.
        /// The type tree identifies subtypes of ConditionType of any origin.
        /// </remarks>
        private bool IsConditionEvent(object? handle)
        {
            if (handle is FilteredRetainTarget wrapper)
            {
                handle = wrapper.Target;
            }

            if (handle is ConditionState ||
                (handle is InstanceStateSnapshot snapshot && snapshot.Handle is ConditionState))
            {
                return true;
            }

            if (handle is IFilterTarget target && m_server.TypeTree != null)
            {
                return target.IsTypeOf(GetEventFilterContext(out _), ObjectTypeIds.ConditionType);
            }

            return false;
        }

        /// <summary>
        /// Determines whether an event can be sent with SupportsFilteredRetain in consideration.
        /// </summary>
        /// <remarks>
        /// Filtered retain (OPC UA Part 9, B.1.4) lets a condition report one final event as it
        /// leaves the scope of this client's where clause, so the client sees Retain go false
        /// even though the condition itself is unchanged on the server. The item therefore
        /// remembers which conditions currently pass its where clause; a condition that drops
        /// out of that set is delivered once more and then forgotten.
        /// <para>
        /// The condition behind <paramref name="instance"/> is resolved from either an
        /// <see cref="InstanceStateSnapshot"/> - the shape <c>ReportEvent</c> produces - or a
        /// <see cref="ConditionState"/> handed over directly, which is what
        /// <c>ConditionState.ConditionRefresh</c> puts into the refresh event list. Any other
        /// <see cref="IFilterTarget"/> cannot be mapped onto a condition, so a server that
        /// queues its own filter targets falls back to plain where clause evaluation and
        /// filtered retain has no effect for those events.
        /// </para>
        /// <para>
        /// <paramref name="overrideRetain"/> is <c>true</c> only for the trailing event a
        /// condition produces as it leaves this client's where clause. Part 9, 5.5.2 requires
        /// that event to carry a client specific <c>Retain = false</c> whatever the server
        /// retains, so the caller has to substitute that value into the delivered fields
        /// without touching the shared filter target.
        /// </para>
        /// </remarks>
        internal bool CanSendFilteredAlarm(
            IFilterContext context,
            EventFilter filter,
            IFilterTarget instance,
            out bool overrideRetain)
        {
            bool passedFilter = filter.WhereClause.Evaluate(context, instance);
            return ApplyFilteredRetain(filter, instance, passedFilter, out overrideRetain);
        }

        /// <summary>
        /// Applies filtered retain to the where clause result of an event: see
        /// <see cref="CanSendFilteredAlarm"/>.
        /// </summary>
        private bool ApplyFilteredRetain(
            EventFilter filter,
            IFilterTarget instance,
            bool passedFilter,
            out bool overrideRetain)
        {
            overrideRetain = false;

            ConditionState? alarmCondition = GetFilteredRetainCondition(instance);

            if (alarmCondition == null || filter.SelectClauses.IsNull)
            {
                return passedFilter;
            }

            HashSet<string> conditionIds = GetFilteredRetainConditionIds();
            string key = GetFilteredRetainKey(alarmCondition);

            // the key is present exactly while the condition passed the where clause the
            // last time it was evaluated, so removing it here both consumes the entry for
            // the transition out of scope and clears the way for re-priming it below.
            bool wasInFilterScope = conditionIds.Remove(key);

            if (passedFilter)
            {
                // Archie - December 17 2024
                // Whether the condition should only be tracked while Retain is true is an
                // open question with the Part 9 editor; it is tracked in
                // https://github.com/OPCFoundation/UA-.NETStandard/issues/4370. Until that
                // is settled a condition is tracked whenever it passes the where clause,
                // which means it always produces one trailing event on the way out - even
                // if Retain was already false when it passed.
                conditionIds.Add(key);
                return true;
            }

            // out of scope now: send the trailing event if it was in scope before, and
            // tell this client that it no longer retains the condition.
            overrideRetain = wasInFilterScope;
            return wasInFilterScope;
        }

        /// <summary>
        /// Returns the condition that <paramref name="instance"/> reports on when that
        /// condition opted into filtered retain, otherwise <c>null</c>.
        /// </summary>
        private static ConditionState? GetFilteredRetainCondition(IFilterTarget instance)
        {
            ConditionState? condition = instance switch
            {
                InstanceStateSnapshot snapshot => snapshot.Handle as ConditionState,
                ConditionState state => state,
                _ => null
            };

            return condition?.SupportsFilteredRetain?.Value == true ? condition : null;
        }

        /// <summary>
        /// Builds the key a condition is tracked under.
        /// </summary>
        /// <remarks>
        /// A branch shares its parent's NodeId - branches are told apart by BranchId - so the
        /// NodeId alone would make a condition and all of its branches contend for a single
        /// entry, and one branch leaving filter scope would consume the entry another branch
        /// relies on.
        /// </remarks>
        private static string GetFilteredRetainKey(ConditionState condition)
        {
            return Utils.Format(
                "{0}|{1}",
                condition.NodeId,
                condition.BranchId?.Value ?? default);
        }

        private HashSet<string> GetFilteredRetainConditionIds()
        {
            return m_filteredRetainConditionIds ??= [];
        }

        /// <summary>
        /// Drops the filtered retain bookkeeping when the where clause it was derived from
        /// is replaced.
        /// </summary>
        /// <remarks>
        /// Every entry means "this condition passed the previous where clause". Keeping
        /// those across a ModifyMonitoredItems that changes the where clause would produce
        /// a trailing event against a filter that never saw the condition pass. The select
        /// clauses do not take part in the decision, since they only shape the fields of an
        /// event that is being sent anyway.
        /// <para>
        /// A monitoring mode change deliberately keeps the state. A disabled item does not
        /// evaluate events at all, so the entries still describe what the client was last
        /// told, and the trailing event is owed to it once reporting resumes.
        /// </para>
        /// </remarks>
        private void DiscardFilteredRetainStateOnWhereClauseChange(
            MonitoringFilter? previousFilter,
            MonitoringFilter? newFilter)
        {
            if (m_filteredRetainConditionIds == null ||
                m_filteredRetainConditionIds.Count == 0)
            {
                return;
            }

            ContentFilter? previousWhereClause = (previousFilter as EventFilter)?.WhereClause;
            ContentFilter? newWhereClause = (newFilter as EventFilter)?.WhereClause;

            if (!Utils.IsEqual(previousWhereClause, newWhereClause))
            {
                m_filteredRetainConditionIds.Clear();
            }
        }

        /// <summary>
        /// Publishes all available event notifications.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="context"/> is <c>null</c>.</exception>
        public bool Publish(
            OperationContext context,
            Queue<QueuedEvent> notifications,
            uint maxNotificationsPerPublish)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            if (notifications == null)
            {
                throw new ArgumentNullException(nameof(notifications));
            }

            lock (m_lock)
            {
                EnsureNotificationAuthorizationLocked();

                // only publish if reporting.
                if (!IsReadyToPublish)
                {
                    return false;
                }

                // go to the next sampling interval.
                IncrementSampleTime();

                bool moreValuesToPublish = false;
                // publish events.
                if (m_eventQueueHandler != null)
                {
                    m_logger.MONITOREDITEMPublishQueueSizeQueueSize(
                        notifications.Count,
                        SubscriptionId,
                        Id);

                    int notificationsBefore = notifications.Count;
                    uint maxNotifications = maxNotificationsPerPublish;

                    // with discardOldest TRUE the overflow event is placed at the beginning
                    // of the queue (Part 4 5.13.1.5).
                    if (m_discardOldest && m_eventQueueHandler.Overflow)
                    {
                        notifications.Enqueue(CreateEventQueueOverflowEventFields(context));
                        EventQueueOverflowReported();
                        maxNotificationsPerPublish--;
                    }

                    // once the overflow event went out in an earlier publish, keep a slot for the
                    // pending RefreshRequired, so new events cannot push it out of every publish.
                    if (m_eventQueueHandler.ConditionEventsLost &&
                        !m_eventQueueHandler.Overflow &&
                        maxNotificationsPerPublish > 0)
                    {
                        maxNotificationsPerPublish--;
                    }

                    m_eventQueueHandler.Publish(
                        context,
                        notifications,
                        maxNotificationsPerPublish,
                        out bool overflowEventDue);

                    // with discardOldest FALSE it follows the events queued before the loss.
                    if (overflowEventDue)
                    {
                        notifications.Enqueue(CreateEventQueueOverflowEventFields(context));
                        EventQueueOverflowReported();
                    }

                    // OPC 10000-9 5.11.4: if Condition events were lost, issue a
                    // RefreshRequired event "after the Event queue is no longer in an
                    // overflow state", i.e. once the overflow event was delivered. When the
                    // publish is full it follows with the next one.
                    if (m_eventQueueHandler.ConditionEventsLost &&
                        !m_eventQueueHandler.Overflow &&
                        notifications.Count - notificationsBefore < maxNotifications)
                    {
                        notifications.Enqueue(CreateInternalEventFields(
                            context,
                            new RefreshRequiredEventState(null),
                            "RefreshRequiredEventState",
                            "Condition events lost due to queue overflow, ConditionRefresh required."));
                        m_eventQueueHandler.ConditionEventsLost = false;
                    }

                    moreValuesToPublish =
                        m_eventQueueHandler.ItemsInQueue > 0 ||
                        m_eventQueueHandler.Overflow ||
                        m_eventQueueHandler.ConditionEventsLost;
                    m_logger.MONITOREDITEMPublishQueueSizeQueueSize(
                        notifications.Count,
                        SubscriptionId,
                        Id);
                }

                // reset state variables.
                m_readyToPublish = moreValuesToPublish;
                m_readyToTrigger = moreValuesToPublish;
                m_triggered = false;

                return moreValuesToPublish;
            }
        }

        /// <summary>
        /// Creates the fields of an EventQueueOverflowEventType event for this item.
        /// </summary>
        private QueuedEvent CreateEventQueueOverflowEventFields(OperationContext context)
        {
            return CreateInternalEventFields(
                context,
                new EventQueueOverflowEventState(null),
                "EventQueueOverflowEventState",
                "Events lost due to queue overflow.");
        }

        /// <summary>
        /// Creates the fields of an event the server raises for this item, such as
        /// EventQueueOverflow or RefreshRequired (SourceNode = Server).
        /// </summary>
        private QueuedEvent CreateInternalEventFields(
            OperationContext context,
            BaseEventState e,
            string key,
            string text)
        {
            var message = new TranslationInfo(key, "en-US", text);

            ISystemContext systemContext = new ServerSystemContext(m_server, context);

            e.Initialize(
                systemContext,
                null,
                EventSeverity.Low,
                new LocalizedText(message));

            e.SetChildValue(
                systemContext,
                BrowseNames.SourceNode,
                ObjectIds.Server,
                false);
            e.SetChildValue(systemContext, BrowseNames.SourceName, "Internal", false);

            // fetch the event fields. Internal events are raised only
            // when m_eventQueueHandler is active, which guarantees an
            // EventFilter has been configured for this monitored item.
            return GetEventFields(
                new FilterContext(
                    m_server.NamespaceUris,
                    m_server.TypeTree,
                    Session?.PreferredLocales!,
                    m_server.Telemetry),
                (EventFilter)FilterToUse!,
                e);
        }

        /// <summary>
        /// Checks a borrowed event source while the item lock protects its current binding.
        /// </summary>
        private bool CanUseEventSource(NodeManagerGeneration? generation)
        {
            if (generation is null)
            {
                return true;
            }

            return MonitoringAllEvents ||
                IsBoundToGeneration(generation) ||
                (Generation is null && ReferenceEquals(m_slot, generation.Slot));
        }

        /// <summary>
        /// Update the event queue overflow count once an EventQueueOverflowEventType
        /// event is reported to the client.
        /// </summary>
        private void EventQueueOverflowReported()
        {
            ((ISubscriptionPublishPipeline?)Subscription.Resolve(m_subscription))?.EventQueueOverflowHandler();
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
            Justification = "Disposed by DisposeQueueHandlers, which the base Dispose calls once disposal is final.")]
        private EventQueueHandler? m_eventQueueHandler;

        private readonly IEventMonitoredItemQueue? m_restoredEventQueue;
        private HashSet<string>? m_filteredRetainConditionIds;
        private RejectedSelectClauses? m_rejectedSelectClauses;
        private EventFilterContext? m_eventFilterContext;
    }
}
