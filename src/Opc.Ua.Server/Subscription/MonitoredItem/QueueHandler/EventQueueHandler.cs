// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Mangages an event queue for usage by a MonitoredItem
    /// </summary>
    public interface IEventQueueHandler : IDisposable
    {
        /// <summary>
        /// Sets the queue size.
        /// </summary>
        /// <param name="queueSize">The new queue size.</param>
        /// <param name="discardOldest">Whether to discard the oldest values if the queue overflows.</param>
        void SetQueueSize(uint queueSize, bool discardOldest);

        /// <summary>
        /// The number of Items in the queue
        /// </summary>
        int ItemsInQueue { get; }

        /// <summary>
        /// True if the queue is overflowing
        /// </summary>
        bool Overflow { get; }

        /// <summary>
        /// Checks the last 1k queue entries if the event is already in there
        /// </summary>
        bool IsEventContainedInQueue(IFilterTarget instance);

        /// <summary>
        /// true if queue is already full and discarding is not allowed
        /// </summary>
        bool SetQueueOverflowIfFull();

        /// <summary>
        /// Adds an event to the queue.
        /// </summary>
        void QueueEvent(QueuedEvent fields);

        /// <summary>
        /// Publish Events
        /// </summary>
        /// <param name="context">Context for the operation</param>
        /// <param name="notifications">Notifications to publish</param>
        /// <param name="maxNotificationsPerPublish">the maximum number of notifications to enqueue per call</param>
        /// <returns>the number of events that were added to the notification queue</returns>
        uint Publish(
            OperationContext context,
            Queue<QueuedEvent> notifications,
            uint maxNotificationsPerPublish);
    }

    /// <summary>
    /// Mangages an event queue for usage by a MonitoredItem
    /// </summary>
    public class EventQueueHandler : IEventQueueHandler
    {
        /// <summary>
        /// Creates a new Queue handler
        /// </summary>
        /// <param name="createDurable">create a durable queue</param>
        /// <param name="queueFactory">the factory for creating the factory for <see cref="IEventMonitoredItemQueue"/></param>
        /// <param name="monitoredItemId">the id of the monitoredItem associated with the queue</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        public EventQueueHandler(
            bool createDurable,
            IMonitoredItemQueueFactory queueFactory,
            uint monitoredItemId,
            ITelemetryContext telemetry)
            : this(createDurable, queueFactory, monitoredItemId, telemetry, null, null)
        {
        }

        /// <summary>
        /// Creates a new Queue handler
        /// </summary>
        /// <param name="createDurable">create a durable queue</param>
        /// <param name="queueFactory">the factory for creating the factory for <see cref="IEventMonitoredItemQueue"/></param>
        /// <param name="monitoredItemId">the id of the monitoredItem associated with the queue</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="discardedEventHandler">Invoked once for every event discarded because the queue is full.</param>
        /// <param name="overflowEventHandler">
        /// Invoked every time the loss of events requires a new EventQueueOverflowEventType event
        /// (Part 5 12.15 EventQueueOverflowCount).
        /// </param>
        public EventQueueHandler(
            bool createDurable,
            IMonitoredItemQueueFactory queueFactory,
            uint monitoredItemId,
            ITelemetryContext telemetry,
            Action? discardedEventHandler,
            Action? overflowEventHandler)
        {
            m_logger = telemetry.CreateLogger<EventQueueHandler>();
            m_eventQueue = queueFactory.CreateEventQueue(createDurable, monitoredItemId);
            m_discardOldest = false;
            m_discardedEventHandler = discardedEventHandler;
            m_overflowEventHandler = overflowEventHandler;
        }

        /// <summary>
        /// Create an EventQueueHandler from an existing queue
        /// Used for restore after a server restart
        /// </summary>
        public EventQueueHandler(
            IEventMonitoredItemQueue eventQueue,
            bool discardOldest,
            ITelemetryContext telemetry)
            : this(eventQueue, discardOldest, telemetry, null, null)
        {
        }

        /// <summary>
        /// Create an EventQueueHandler from an existing queue
        /// Used for restore after a server restart
        /// </summary>
        /// <param name="eventQueue">The queue to take over.</param>
        /// <param name="discardOldest">Whether to discard the oldest events if the queue overflows.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="discardedEventHandler">Invoked once for every event discarded because the queue is full.</param>
        /// <param name="overflowEventHandler">
        /// Invoked every time the loss of events requires a new EventQueueOverflowEventType event
        /// (Part 5 12.15 EventQueueOverflowCount).
        /// </param>
        public EventQueueHandler(
            IEventMonitoredItemQueue eventQueue,
            bool discardOldest,
            ITelemetryContext telemetry,
            Action? discardedEventHandler,
            Action? overflowEventHandler)
        {
            m_logger = telemetry.CreateLogger<EventQueueHandler>();
            m_eventQueue = eventQueue;
            m_discardOldest = discardOldest;
            m_discardedEventHandler = discardedEventHandler;
            m_overflowEventHandler = overflowEventHandler;
        }

        /// <summary>
        /// Sets the queue size.
        /// </summary>
        /// <param name="queueSize">The new queue size.</param>
        /// <param name="discardOldest">Whether to discard the oldest values if the queue overflows.</param>
        public void SetQueueSize(uint queueSize, bool discardOldest)
        {
            // move a pending overflow event to where the new discard policy places it.
            if (discardOldest && !m_discardOldest && m_overflowPositions.Count > 0)
            {
                m_overflowPositions.Clear();
                m_overflowAtStart = true;
            }
            else if (!discardOldest && m_discardOldest && m_overflowAtStart)
            {
                m_overflowAtStart = false;
                m_overflowPositions.Add(0);
            }

            m_discardOldest = discardOldest;

            long discarded = m_eventQueue.ItemsInQueue - (long)queueSize;
            m_eventQueue.SetQueueSize(queueSize, discardOldest);
            if (discarded > 0)
            {
                RemovePendingTransforms(discarded, discardOldest);
                if (m_lease != null)
                {
                    // the queue does not tell which events it removed.
                    int remaining = m_eventQueue.ItemsInQueue;
                    long cost = 0;
                    RotateQueue(remaining, fields =>
                    {
                        cost += EventQueueLease.GetCost(fields);
                        return fields;
                    });
                    m_lease.Truncate(remaining, cost);
                }
            }

            // shrinking the queue loses events, which is signalled like any other overflow
            // (Part 4 5.13.1.5).
            if (discarded > 0)
            {
                if (!discardOldest)
                {
                    // the newest events were removed, so were any overflow events behind them.
                    m_overflowPositions.RemoveAll(position => position > m_eventQueue.ItemsInQueue);
                }
                ReportDiscardedEvents(discarded);
            }
        }

        /// <summary>
        /// The number of Items in the queue
        /// </summary>
        public int ItemsInQueue => m_eventQueue.ItemsInQueue;

        /// <summary>
        /// Removes pending events and their associated queue metadata.
        /// </summary>
        internal void Clear()
        {
            while (m_eventQueue.Dequeue(out _))
            {
            }

            m_lease?.Settle(m_eventQueue.ItemsInQueue);
            m_pendingTransforms.Clear();
            m_overflowPositions.Clear();
            m_overflowAtStart = false;
            ConditionEventsLost = false;
        }

        /// <summary>
        /// True if the queue is overflowing, i.e. an EventQueueOverflowEventType event is pending.
        /// </summary>
        public bool Overflow => m_overflowAtStart || m_overflowPositions.Count > 0;

        /// <summary>
        /// Classifies the handle of an event as a Condition event.
        /// </summary>
        internal Func<object?, bool>? IsConditionEvent { get; set; }

        /// <summary>
        /// True if a Condition event was discarded because of a queue overflow and no
        /// RefreshRequired event was sent for it yet (OPC 10000-9 5.11.4).
        /// </summary>
        internal bool ConditionEventsLost { get; set; }

        /// <summary>
        /// Records an event that was discarded because the queue overflowed.
        /// </summary>
        internal void TrackDiscardedEvent(object? handle)
        {
            if (!ConditionEventsLost &&
                handle != null &&
                IsConditionEvent != null &&
                IsConditionEvent(handle))
            {
                ConditionEventsLost = true;
            }
        }

        /// <summary>
        /// Checks the last 1k queue entries if the event is already in there
        /// </summary>
        public bool IsEventContainedInQueue(IFilterTarget instance)
        {
            return m_eventQueue.IsEventContainedInQueue(instance);
        }

        /// <summary>
        /// true if queue is already full and discarding is not allowed
        /// </summary>
        public bool SetQueueOverflowIfFull()
        {
            if (m_eventQueue.ItemsInQueue >= m_eventQueue.QueueSize && !m_discardOldest)
            {
                // the incoming event is discarded.
                ReportDiscardedEvents(1);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Records that events were discarded and, for the first discarded event since the
        /// last overflow event, places a new EventQueueOverflowEventType event: at the beginning
        /// of the queue for discardOldest TRUE, else at the end of the queue as it is now
        /// (Part 4 5.13.1.5). Events queued later are published after it.
        /// </summary>
        /// <param name="count">The number of discarded events.</param>
        private void ReportDiscardedEvents(long count)
        {
            for (long ii = 0; ii < count; ii++)
            {
                m_discardedEventHandler?.Invoke();
            }

            if (m_discardOldest)
            {
                if (!m_overflowAtStart)
                {
                    m_overflowAtStart = true;
                    m_overflowEventHandler?.Invoke();
                }
                return;
            }

            int position = m_eventQueue.ItemsInQueue;
            if (m_overflowPositions.Count == 0 ||
                m_overflowPositions[m_overflowPositions.Count - 1] != position)
            {
                m_overflowPositions.Add(position);
                m_overflowEventHandler?.Invoke();
            }
        }

        /// <summary>
        /// Whether the memory of the queued events is charged to a budget.
        /// </summary>
        internal bool HasBudget => m_lease != null;

        /// <summary>
        /// Charges the memory of the queued events to <paramref name="budget"/> from now on,
        /// including the events queued already; those the budget has no room for are discarded.
        /// A durable queue is not charged: its factory decides how much of it is kept in memory.
        /// </summary>
        /// <param name="budget">The budget of the subscription.</param>
        /// <param name="context">The system context, used to visit the values of the events.</param>
        internal void UseBudget(EventQueueBudget budget, ISystemContext context)
        {
            if (m_lease != null || m_eventQueue.IsDurable)
            {
                return;
            }

            m_lease = new EventQueueLease(budget);
            m_systemContext = context;
            int queued = m_eventQueue.ItemsInQueue;
            if (queued > 0)
            {
                ChargeQueuedEvents(queued);
            }
        }

        /// <summary>
        /// Passes every event through the queue once, which keeps the order. An event is
        /// removed when <paramref name="visit"/> returns <c>null</c>.
        /// </summary>
        private void RotateQueue(int queued, Func<QueuedEvent, QueuedEvent?> visit)
        {
            for (int ii = 0; ii < queued && m_eventQueue.Dequeue(out QueuedEvent fields); ii++)
            {
                if (visit(fields) is { } kept)
                {
                    m_eventQueue.Enqueue(kept);
                }
            }
        }

        /// <summary>
        /// Returns the event with the size of its values.
        /// </summary>
        private QueuedEvent Measure(in QueuedEvent fields)
        {
            return fields.IsMeasured
                ? fields
                : fields.WithValueSize(EventValueSize.Measure(m_systemContext!, fields.Handle, fields.EventFields));
        }

        /// <summary>
        /// Charges the events queued before the queue had a budget. Without room for all of
        /// them the queue overflows: it keeps the newest events with discardOldest TRUE, else
        /// the oldest.
        /// </summary>
        private void ChargeQueuedEvents(int queued)
        {
            // an event that does not fit in the empty budget takes no other event with it.
            long total = 0;
            long[] costs = new long[queued];
            bool[] lost = new bool[queued];
            int lostCount = 0;
            int count = 0;
            RotateQueue(queued, fields =>
            {
                QueuedEvent measured = Measure(fields);
                long cost = EventQueueLease.GetCost(measured);
                if (m_lease!.Budget.CanHold(cost))
                {
                    total += cost;
                }
                else
                {
                    lost[count] = true;
                    lostCount++;
                }
                costs[count++] = cost;
                return measured;
            });

            int next = m_discardOldest ? 0 : queued - 1;
            while (lostCount < queued && !m_lease!.TryAddExisting(total))
            {
                while (lost[next])
                {
                    next += m_discardOldest ? 1 : -1;
                }
                lost[next] = true;
                lostCount++;
                total -= costs[next];
            }
            if (lostCount == 0)
            {
                return;
            }
            if (m_lease!.Budget.TryBeginExhaustionReport())
            {
                m_logger.EventQueueMemoryExhausted(m_eventQueue.MonitoredItemId, m_lease.Budget.Reserved);
            }

            int index = 0;
            RotateQueue(queued, fields =>
            {
                if (!lost[index++])
                {
                    return fields;
                }
                TrackDiscardedEvent(fields.Handle);
                return null;
            });
            RemovePendingTransforms(lost);
            if (m_discardOldest)
            {
                ReportDiscardedEvents(lostCount);
            }
            else
            {
                PlaceOverflowEvents(lost);
            }
        }

        /// <summary>
        /// Moves the pending overflow events with the events queued before them, and places one
        /// wherever events were lost.
        /// </summary>
        /// <param name="lost">Which of the events that were queued are lost.</param>
        private void PlaceOverflowEvents(bool[] lost)
        {
            int[] positions = [.. m_overflowPositions];
            m_overflowPositions.Clear();
            int next = 0;
            int kept = 0;
            for (int ii = 0; ii <= lost.Length; ii++)
            {
                for (; next < positions.Length && (positions[next] <= ii || ii == lost.Length); next++)
                {
                    Place(kept);
                }
                if (ii == lost.Length)
                {
                    break;
                }
                if (!lost[ii])
                {
                    kept++;
                    continue;
                }
                m_discardedEventHandler?.Invoke();
                if (Place(kept))
                {
                    m_overflowEventHandler?.Invoke();
                }
            }

            bool Place(int position)
            {
                if (m_overflowPositions.Count > 0 &&
                    m_overflowPositions[m_overflowPositions.Count - 1] == position)
                {
                    return false;
                }
                m_overflowPositions.Add(position);
                return true;
            }
        }

        /// <summary>
        /// Returns the memory charged for the queue to the budget. Called when the queue is
        /// not used any more.
        /// </summary>
        internal void ReleaseBudget()
        {
            m_lease?.ReleaseAll();
        }

        /// <summary>
        /// Makes sure that the budget has room for an event with <paramref name="fieldCount"/>
        /// fields, before they are selected. With discardOldest TRUE this is left to
        /// <see cref="QueueEvent"/>, because only the size of the values tells whether the
        /// oldest events have to make room. An exhausted budget is an overflow of this queue (Part 4 5.13.1.5): with
        /// discardOldest TRUE the oldest events make room, and when there are none, or with
        /// discardOldest FALSE, the incoming event is discarded. So is an event that does not
        /// fit in the empty budget, for which no other event makes room. The size of the values is
        /// charged by <see cref="QueueEvent"/>, once the fields are known.
        /// </summary>
        /// <param name="fieldCount">The number of fields of the incoming event.</param>
        /// <param name="handle">The instance of the incoming event.</param>
        /// <returns>False when the incoming event was discarded.</returns>
        internal bool TryReserveMemory(int fieldCount, object? handle)
        {
            // the event replaces the oldest one of a full queue when it is queued.
            return m_lease == null ||
                m_discardOldest ||
                m_eventQueue.ItemsInQueue >= m_eventQueue.QueueSize ||
                TryReserveMemory(EventQueueLease.GetCost(fieldCount), handle);
        }

        private bool TryReserveMemory(long cost, object? handle)
        {
            while (!m_lease!.TryReserve(cost))
            {
                if (m_lease.Budget.TryBeginExhaustionReport())
                {
                    m_logger.EventQueueMemoryExhausted(m_eventQueue.MonitoredItemId, m_lease.Budget.Reserved);
                }
                if (!m_discardOldest || !m_lease.Budget.CanHold(cost) || !DiscardOldestEvent())
                {
                    TrackDiscardedEvent(handle);
                    ReportDiscardedEvents(1);

                    // the discarded events may have been smaller than the incoming one: what
                    // they held is of no use here, but other queues can use it.
                    m_lease.Settle(m_eventQueue.ItemsInQueue);
                    return false;
                }
                ReportDiscardedEvents(1);
            }
            return true;
        }

        /// <summary>
        /// Removes the oldest queued event, which is lost.
        /// </summary>
        private bool DiscardOldestEvent()
        {
            if (!m_eventQueue.Dequeue(out QueuedEvent discarded))
            {
                return false;
            }
            m_lease?.Remove(EventQueueLease.GetCost(discarded));
            RemovePendingTransforms(1, true);
            TrackDiscardedEvent(discarded.Handle);
            return true;
        }

        /// <summary>
        /// The queue, when it supports a staged restore.
        /// </summary>
        internal IRestorableMonitoredItemQueue? RestorableQueue => m_eventQueue as IRestorableMonitoredItemQueue;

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
            if (disposing)
            {
                m_lease?.ReleaseAll();
                m_eventQueue?.Dispose();
            }
        }

        /// <summary>
        /// Adds an event to the queue, unless the memory budget is exhausted: see
        /// <see cref="TryReserveMemory(int, object)"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        public virtual void QueueEvent(QueuedEvent fields)
        {
            bool full = m_eventQueue.ItemsInQueue >= m_eventQueue.QueueSize;
            if (full && !m_discardOldest)
            {
                // the incoming event is lost.
                TrackDiscardedEvent(fields.Handle);
                ReportDiscardedEvents(1);
                throw new InvalidOperationException(
                    "Queue is full and no discarding of old values is allowed");
            }

            long cost = 0;
            if (m_lease != null)
            {
                fields = Measure(fields);
                cost = EventQueueLease.GetCost(fields);
            }

            // make space in the queue, unless the incoming event is too large for the budget.
            if (full && m_lease?.Budget.CanHold(cost) != false)
            {
                DiscardOldestEvent();
                ReportDiscardedEvents(1);
            }

            if (m_lease == null)
            {
                m_eventQueue.Enqueue(fields);
                return;
            }

            if (TryReserveMemory(cost, fields.Handle))
            {
                m_eventQueue.Enqueue(fields);
                m_lease.Add(cost);
            }
        }

        /// <summary>
        /// Publish Events
        /// </summary>
        /// <param name="context">System context</param>
        /// <param name="notifications">Notifications</param>
        /// <param name="maxNotificationsPerPublish">the maximum number of notifications to enqueue per call</param>
        public uint Publish(
            OperationContext context,
            Queue<QueuedEvent> notifications,
            uint maxNotificationsPerPublish)
        {
            return Publish(context, notifications, maxNotificationsPerPublish, out _);
        }

        /// <summary>
        /// Publish Events
        /// </summary>
        /// <param name="context">System context</param>
        /// <param name="notifications">Notifications</param>
        /// <param name="maxNotificationsPerPublish">the maximum number of notifications to enqueue per call</param>
        /// <param name="overflowEventDue">
        /// True when the caller appends an overflow event to the published events now: with
        /// discardOldest FALSE once every event queued before the loss was published, with
        /// discardOldest TRUE for an event lost while publishing (it precedes the events still
        /// queued).
        /// </param>
        internal uint Publish(
            OperationContext context,
            Queue<QueuedEvent> notifications,
            uint maxNotificationsPerPublish,
            out bool overflowEventDue)
        {
            overflowEventDue = false;

            // with discardOldest FALSE a pending overflow event keeps the position it was
            // placed at, so only the events queued before it are published ahead of it.
            long eventsBeforeOverflow = !m_discardOldest && m_overflowPositions.Count > 0
                ? m_overflowPositions[0]
                : long.MaxValue;

            uint notificationCount = 0;
            int consumed = 0;
            bool eventsDropped = false;
            while (notificationCount < maxNotificationsPerPublish &&
                consumed < eventsBeforeOverflow &&
                m_eventQueue.Dequeue(out QueuedEvent fields))
            {
                int position = consumed++;
                m_lease?.Remove(EventQueueLease.GetCost(fields));
                QueuedEvent? transformed = ApplyPendingTransform(fields);
                if (transformed == null)
                {
                    // the event cannot be expressed with the current select clauses: it is
                    // lost, which the client learns from an overflow event at its position.
                    m_discardedEventHandler?.Invoke();
                    TrackDiscardedEvent(fields.Handle);
                    eventsDropped = true;
                    if (!m_discardOldest)
                    {
                        if (m_overflowPositions.Count == 0 || m_overflowPositions[0] != position)
                        {
                            m_overflowPositions.Insert(0, position);
                            m_overflowEventHandler?.Invoke();
                        }

                        // the overflow event follows the events published before the loss.
                        eventsBeforeOverflow = consumed;
                    }
                    continue;
                }

                fields = transformed.Value;
                foreach (Variant field in fields.EventFields)
                {
                    StatusResult tmpStatus;
                    bool gotStatus = field.TryGetStructure(out tmpStatus!);
                    StatusResult? statusResult = gotStatus ? tmpStatus : null;
                    if (statusResult is { } status)
                    {
                        status.ApplyDiagnosticMasks(
                            context.DiagnosticsMask,
                            context.StringTable,
                            m_logger);
                    }
                }

                notifications.Enqueue(fields);
                notificationCount++;
            }

            m_lease?.Settle(m_eventQueue.ItemsInQueue);

            if (m_discardOldest)
            {
                // the caller placed the overflow event in front of the published events. An
                // event lost while publishing is reported in front of the events still queued:
                // appended now when it fits, else at the start of the next publish.
                m_overflowAtStart = false;
                if (eventsDropped)
                {
                    m_overflowEventHandler?.Invoke();
                    if (notificationCount < maxNotificationsPerPublish)
                    {
                        overflowEventDue = true;
                    }
                    else
                    {
                        m_overflowAtStart = true;
                    }
                }
            }
            else if (m_overflowPositions.Count > 0)
            {
                for (int ii = 0; ii < m_overflowPositions.Count; ii++)
                {
                    m_overflowPositions[ii] = Math.Max(
                        0,
                        m_overflowPositions[ii] - consumed);
                }

                // losses that end up at the same position are reported by one overflow event.
                for (int ii = m_overflowPositions.Count - 1; ii > 0; ii--)
                {
                    if (m_overflowPositions[ii] == m_overflowPositions[ii - 1])
                    {
                        m_overflowPositions.RemoveAt(ii);
                    }
                }

                // the caller appends the overflow event when it still fits into the publish
                // and the events queued before it have been published. A queue that
                // transiently returns no event (a durable queue restoring a batch) must not
                // move the overflow event ahead of the events that preceded the loss.
                if (notificationCount < maxNotificationsPerPublish &&
                    (m_overflowPositions[0] == 0 || m_eventQueue.ItemsInQueue == 0))
                {
                    m_overflowPositions.RemoveAt(0);
                    overflowEventDue = true;
                }
            }

            return notificationCount;
        }

        /// <summary>
        /// Brings every event queued now in line with a modification: <paramref name="transform"/>
        /// is applied to each of them when it is published. An event the transform cannot
        /// express any more (it returns <c>null</c>) is dropped at that point and reported
        /// with an overflow event at its position.
        /// </summary>
        /// <remarks>
        /// The queue is not drained: a durable queue may not hand back every queued event at
        /// once, and events taken out of a FIFO queue cannot be put back in front of the
        /// ones that stay, so a drain could reorder events (Part 4 5.13.1.5). Transforms of
        /// successive modifications are combined per segment of queued events with
        /// <see cref="QueuedEventTransform.Then"/>: they are applied one after the other,
        /// never by nested calls, and a transform that supersedes the previous ones
        /// replaces them.
        /// </remarks>
        /// <param name="transform">Produces the replacement for a queued event.</param>
        internal void TransformQueuedEvents(Func<QueuedEvent, QueuedEvent?> transform)
        {
            TransformQueuedEvents(new DelegateTransform(transform));
        }

        /// <summary>
        /// Brings every event queued now in line with a modification, see
        /// the delegate overload of <c>TransformQueuedEvents</c>.
        /// </summary>
        /// <param name="transform">Produces the replacement for a queued event.</param>
        internal void TransformQueuedEvents(QueuedEventTransform transform)
        {
            int covered = 0;
            foreach (PendingTransform pending in m_pendingTransforms)
            {
                pending.Transform = pending.Transform.Then(transform);
                covered += pending.Count;
            }

            int queued = m_eventQueue.ItemsInQueue;
            if (queued > covered)
            {
                m_pendingTransforms.Add(new PendingTransform(queued - covered, transform));
            }
        }

        /// <summary>
        /// The largest number of transforms a queued event goes through when it is published.
        /// </summary>
        internal int PendingTransformSteps
        {
            get
            {
                int steps = 0;
                foreach (PendingTransform pending in m_pendingTransforms)
                {
                    steps = Math.Max(steps, pending.Transform.StepCount);
                }
                return steps;
            }
        }

        /// <summary>
        /// Applies the pending transform of the oldest queued events to an event that was
        /// just dequeued for publishing.
        /// </summary>
        /// <returns>The event to publish, or <c>null</c> when it is dropped.</returns>
        private QueuedEvent? ApplyPendingTransform(QueuedEvent fields)
        {
            if (m_pendingTransforms.Count == 0)
            {
                return fields;
            }

            PendingTransform pending = m_pendingTransforms[0];
            if (--pending.Count == 0)
            {
                m_pendingTransforms.RemoveAt(0);
            }

            try
            {
                return pending.Transform.Apply(fields);
            }
            catch (Exception ex)
            {
                m_logger.QueuedEventTransformFailed(ex);
                return null;
            }
        }

        /// <summary>
        /// Accounts for queued events that left the queue without being published.
        /// </summary>
        /// <param name="count">The number of events removed from the queue.</param>
        /// <param name="oldest">True when the oldest events were removed, else the newest.</param>
        private void RemovePendingTransforms(long count, bool oldest)
        {
            if (oldest)
            {
                while (count > 0 && m_pendingTransforms.Count > 0)
                {
                    PendingTransform pending = m_pendingTransforms[0];
                    int removed = (int)Math.Min(count, pending.Count);
                    pending.Count -= removed;
                    count -= removed;
                    if (pending.Count == 0)
                    {
                        m_pendingTransforms.RemoveAt(0);
                    }
                }
                return;
            }

            // the newest events were removed: only the transforms of events still queued stay.
            int remaining = m_eventQueue.ItemsInQueue;
            for (int ii = 0; ii < m_pendingTransforms.Count; ii++)
            {
                PendingTransform pending = m_pendingTransforms[ii];
                if (remaining <= 0)
                {
                    m_pendingTransforms.RemoveRange(ii, m_pendingTransforms.Count - ii);
                    break;
                }
                pending.Count = Math.Min(pending.Count, remaining);
                remaining -= pending.Count;
            }
        }

        /// <summary>
        /// Accounts for events that were removed anywhere in the queue.
        /// </summary>
        /// <param name="removed">Which of the events that were queued are removed.</param>
        private void RemovePendingTransforms(bool[] removed)
        {
            int index = 0;
            foreach (PendingTransform pending in m_pendingTransforms)
            {
                for (int end = Math.Min(index + pending.Count, removed.Length); index < end; index++)
                {
                    if (removed[index])
                    {
                        pending.Count--;
                    }
                }
            }
            m_pendingTransforms.RemoveAll(pending => pending.Count == 0);
        }

        /// <summary>
        /// A transform that applies to a number of the oldest queued events.
        /// </summary>
        private sealed class PendingTransform
        {
            public PendingTransform(int count, QueuedEventTransform transform)
            {
                Count = count;
                Transform = transform;
            }

            public int Count { get; set; }

            public QueuedEventTransform Transform { get; set; }
        }

        /// <summary>
        /// A transform given as a delegate.
        /// </summary>
        private sealed class DelegateTransform : QueuedEventTransform
        {
            public DelegateTransform(Func<QueuedEvent, QueuedEvent?> transform)
            {
                m_transform = transform;
            }

            public override QueuedEvent? Apply(QueuedEvent fields)
            {
                return m_transform(fields);
            }

            private readonly Func<QueuedEvent, QueuedEvent?> m_transform;
        }

        private readonly List<PendingTransform> m_pendingTransforms = [];
        private bool m_discardOldest;
        private bool m_overflowAtStart;
        private readonly List<int> m_overflowPositions = [];
        private readonly Action? m_discardedEventHandler;
        private readonly Action? m_overflowEventHandler;
        private readonly IEventMonitoredItemQueue m_eventQueue;
        private readonly ILogger m_logger;
        private EventQueueLease? m_lease;
        private ISystemContext? m_systemContext;
    }

    /// <summary>
    /// Source-generated log messages for EventQueueHandler.
    /// </summary>
    internal static partial class EventQueueHandlerLog
    {
        /// <summary>
        /// Logs a queued event that could not be brought in line with a modified filter.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.EventQueueHandler + 0, Level = LogLevel.Warning,
            Message = "A queued event could not be brought in line with the modified event filter and is dropped.")]
        public static partial void QueuedEventTransformFailed(this ILogger logger, Exception exception);

        /// <summary>
        /// Logs that events are discarded because the memory for queued events is used up.
        /// </summary>
        [LoggerMessage(EventId = ServerEventIds.EventQueueHandler + 1, Level = LogLevel.Warning,
            Message = "The memory for queued events is used up, events are discarded. " +
                "MonitoredItemId={MonitoredItemId}, SubscriptionReservedBytes={ReservedBytes}")]
        public static partial void EventQueueMemoryExhausted(
            this ILogger logger,
            uint monitoredItemId,
            long reservedBytes);
    }
}
