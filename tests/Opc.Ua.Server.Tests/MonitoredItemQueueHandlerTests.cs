// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Regression tests for the in-memory monitored item queues and their handlers.
    /// </summary>
    [TestFixture]
    [Category("MonitoredItem")]
    [Parallelizable]
    public class MonitoredItemQueueHandlerTests
    {
        private static readonly int[] s_composedEventValues = [10, 11, 12, 13, 20];
        private static readonly int[] s_firstTransformedEventValue = [11];
        private static readonly int[] s_lastTransformedEventValue = [4];

        [Test]
        public void EventQueueDuplicateCheckScansNewestEntries()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queue = new EventMonitoredItemQueue(false, 1, telemetry);
            queue.SetQueueSize(5000, true);

            for (int i = 0; i < 1500; i++)
            {
                queue.Enqueue(new QueuedEvent(new EventFieldList
                {
                    EventFields = [new Variant(i)]
                }, new AuditSessionEventState(null)));
            }

            var newest = new AuditSessionEventState(null);
            queue.Enqueue(new QueuedEvent(new EventFieldList { EventFields = [new Variant(true)] }, newest));

            Assert.That(queue.IsEventContainedInQueue(newest), Is.True);
            Assert.That(
                queue.IsEventContainedInQueue(new AuditSessionEventState(null)),
                Is.False);
        }

        [Test]
        public void EventQueueDuplicateCheckFollowsTheNewestEntries()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queue = new EventMonitoredItemQueue(false, 1, telemetry);
            queue.SetQueueSize(2000, true);
            var handles = new List<AuditSessionEventState>();
            for (int i = 0; i < 1200; i++)
            {
                var handle = new AuditSessionEventState(null);
                handles.Add(handle);
                // a trailing filtered retain event is queued with a wrapper of its instance.
                object queuedHandle = i % 3 == 0 ? new FilteredRetainTarget(handle) : handle;
                queue.Enqueue(new QueuedEvent(new EventFieldList { EventFields = [new Variant(i)] }, queuedHandle));
            }

            // only the newest 1000 entries are checked.
            Assert.That(queue.IsEventContainedInQueue(handles[199]), Is.False);
            Assert.That(queue.IsEventContainedInQueue(handles[200]), Is.True);
            Assert.That(queue.IsEventContainedInQueue(handles[201]), Is.True);
            Assert.That(queue.IsEventContainedInQueue(handles[1199]), Is.True);

            // an instance queued twice stays a duplicate until both entries are gone.
            queue.Enqueue(new QueuedEvent(new EventFieldList { EventFields = [new Variant(-1)] }, handles[1199]));
            for (int i = 0; i < 1000; i++)
            {
                Assert.That(queue.Dequeue(out _), Is.True);
            }
            Assert.That(queue.ItemsInQueue, Is.EqualTo(201));
            Assert.That(queue.IsEventContainedInQueue(handles[999]), Is.False);
            Assert.That(queue.IsEventContainedInQueue(handles[1000]), Is.True);
            Assert.That(queue.Dequeue(out QueuedEvent last), Is.True);
            Assert.That(last.EventFields[0].GetInt32(), Is.EqualTo(1000));
            for (int i = 0; i < 199; i++)
            {
                Assert.That(queue.Dequeue(out _), Is.True);
            }
            Assert.That(queue.IsEventContainedInQueue(handles[1199]), Is.True);
            Assert.That(queue.Dequeue(out _), Is.True);
            Assert.That(queue.ItemsInQueue, Is.Zero);
            Assert.That(queue.IsEventContainedInQueue(handles[1199]), Is.False);

            // a shrink counts the remaining entries again.
            for (int i = 0; i < 10; i++)
            {
                queue.Enqueue(new QueuedEvent(new EventFieldList { EventFields = [new Variant(i)] }, handles[i]));
            }
            queue.SetQueueSize(4, false);
            Assert.That(queue.IsEventContainedInQueue(handles[3]), Is.True);
            Assert.That(queue.IsEventContainedInQueue(handles[4]), Is.False);
            queue.Enqueue(new QueuedEvent(new EventFieldList { EventFields = [new Variant(20)] }, handles[20]));
            Assert.That(queue.IsEventContainedInQueue(handles[0]), Is.False);
            Assert.That(queue.IsEventContainedInQueue(handles[20]), Is.True);
        }

        [Test]
        public void EventQueueDuplicateCheckSeesEntriesAddedByDerivedQueue()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queue = new DirectlyFilledEventQueue(telemetry);
            queue.SetQueueSize(10, true);
            var queued = new AuditSessionEventState(null);
            queue.Enqueue(new QueuedEvent(new EventFieldList { EventFields = [new Variant(1)] }, queued));

            var added = new AuditSessionEventState(null);
            queue.AddDirectly(new QueuedEvent(new EventFieldList { EventFields = [new Variant(2)] }, added));
            Assert.That(queue.IsEventContainedInQueue(added), Is.True);
            Assert.That(queue.IsEventContainedInQueue(queued), Is.True);

            // a queue changed directly stays consistent through further queue operations.
            queue.AddDirectly(new QueuedEvent(new EventFieldList { EventFields = [new Variant(3)] }, added));
            queue.Enqueue(new QueuedEvent(new EventFieldList { EventFields = [new Variant(4)] }, queued));
            Assert.That(queue.Dequeue(out _), Is.True);
            Assert.That(queue.Dequeue(out _), Is.True);
            Assert.That(queue.IsEventContainedInQueue(added), Is.True);
            Assert.That(queue.IsEventContainedInQueue(queued), Is.True);
            Assert.That(queue.Dequeue(out _), Is.True);
            Assert.That(queue.IsEventContainedInQueue(added), Is.False);

            // an entry replaced in place leaves the count unchanged.
            var replacement = new AuditSessionEventState(null);
            queue.ReplaceNewest(new QueuedEvent(new EventFieldList { EventFields = [new Variant(5)] }, replacement));
            Assert.That(queue.IsEventContainedInQueue(replacement), Is.True);
            Assert.That(queue.IsEventContainedInQueue(queued), Is.False);
        }

        [Test]
        public void EventQueueReleasesEventsAfterResizeAndDrain()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queue = new EventMonitoredItemQueue(false, 1, telemetry);
            queue.SetQueueSize(10, true);
            WeakReference released = EnqueueUnreferencedEvent(queue);

            queue.SetQueueSize(10, true);
            DequeueAndDrop(queue);
            Assert.That(queue.ItemsInQueue, Is.Zero);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.That(released.IsAlive, Is.False);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference EnqueueUnreferencedEvent(EventMonitoredItemQueue queue)
        {
            var handle = new AuditSessionEventState(null);
            queue.Enqueue(new QueuedEvent(new EventFieldList { EventFields = [new Variant(1)] }, handle));
            Assert.That(queue.IsEventContainedInQueue(handle), Is.True);
            return new WeakReference(handle);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DequeueAndDrop(EventMonitoredItemQueue queue)
        {
            Assert.That(queue.Dequeue(out _), Is.True);
        }

        private sealed class DirectlyFilledEventQueue : EventMonitoredItemQueue
        {
            public DirectlyFilledEventQueue(ITelemetryContext telemetry)
                : base(false, 1, telemetry)
            {
            }

            public void AddDirectly(QueuedEvent value)
            {
                m_events.Add(value);
            }

            public void ReplaceNewest(QueuedEvent value)
            {
                m_events[m_events.Count - 1] = value;
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void EventQueueKeepsOrderAcrossDequeueCompactionAndShrink(bool discardOldest)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queue = new EventMonitoredItemQueue(false, 1, telemetry);
            queue.SetQueueSize(100, true);
            var handles = new List<AuditSessionEventState>();

            void Enqueue(int value)
            {
                var handle = new AuditSessionEventState(null);
                handles.Add(handle);
                queue.Enqueue(new QueuedEvent(new EventFieldList { EventFields = [new Variant(value)] }, handle));
            }

            int Dequeue()
            {
                Assert.That(queue.Dequeue(out QueuedEvent fields), Is.True);
                return fields.EventFields[0].GetInt32();
            }

            // 150 events into a queue of 100 discard the oldest 50.
            for (int i = 0; i < 150; i++)
            {
                Enqueue(i);
            }
            Assert.That(queue.ItemsInQueue, Is.EqualTo(100));
            Assert.That(queue.IsEventContainedInQueue(handles[49]), Is.False);
            Assert.That(queue.IsEventContainedInQueue(handles[50]), Is.True);

            // dequeue across the compaction threshold, interleaved with new events.
            int expected = 50;
            for (int i = 0; i < 70; i++)
            {
                Assert.That(Dequeue(), Is.EqualTo(expected++));
                if (i % 2 == 0)
                {
                    Enqueue(150 + (i / 2));
                }
            }
            Assert.That(queue.ItemsInQueue, Is.EqualTo(65));
            Assert.That(queue.IsEventContainedInQueue(handles[119]), Is.False);
            Assert.That(queue.IsEventContainedInQueue(handles[120]), Is.True);
            Assert.That(queue.IsEventContainedInQueue(handles[handles.Count - 1]), Is.True);

            // shrinking keeps the oldest or newest of the queued events.
            queue.SetQueueSize(10, discardOldest);
            Assert.That(queue.ItemsInQueue, Is.EqualTo(10));
            int first = discardOldest ? 175 : 120;
            for (int i = 0; i < 10; i++)
            {
                Assert.That(Dequeue(), Is.EqualTo(first + i));
            }
            Assert.That(queue.Dequeue(out _), Is.False);
            Assert.That(queue.ItemsInQueue, Is.Zero);
            Assert.That(queue.IsEventContainedInQueue(handles[handles.Count - 1]), Is.False);

            Enqueue(1000);
            Assert.That(Dequeue(), Is.EqualTo(1000));
        }

        [Test]
        public void EventOverflowKeepsPositionWhenNotDiscardingOldest()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            int discarded = 0;
            int overflowEvents = 0;
            using var handler = new EventQueueHandler(
                false,
                new MonitoredItemQueueFactory(telemetry),
                1,
                telemetry,
                () => discarded++,
                () => overflowEvents++);
            handler.SetQueueSize(3, false);

            EventFieldList e1 = NewEvent(1);
            EventFieldList e2 = NewEvent(2);
            EventFieldList e3 = NewEvent(3);
            EventFieldList e5 = NewEvent(5);
            handler.QueueEvent(e1);
            handler.QueueEvent(e2);
            handler.QueueEvent(e3);

            // e4 is lost.
            Assert.That(handler.SetQueueOverflowIfFull(), Is.True);
            Assert.That(handler.Overflow, Is.True);

            var notifications = new Queue<QueuedEvent>();
            Assert.That(handler.Publish(null!, notifications, 2), Is.EqualTo(2u));
            Assert.That(notifications.Select(n => n.Fields), Is.EqualTo(new[] { e1, e2 }));
            Assert.That(handler.Overflow, Is.True);

            // e5 arrives after the loss and must be published after the overflow event.
            Assert.That(handler.SetQueueOverflowIfFull(), Is.False);
            handler.QueueEvent(e5);

            notifications.Clear();
            Assert.That(handler.Publish(null!, notifications, 2), Is.EqualTo(1u));
            Assert.That(notifications.Select(n => n.Fields), Is.EqualTo(new[] { e3 }));
            // the caller appends the overflow event here, as there is room left.
            Assert.That(handler.Overflow, Is.False);

            notifications.Clear();
            Assert.That(handler.Publish(null!, notifications, 2), Is.EqualTo(1u));
            Assert.That(notifications.Select(n => n.Fields), Is.EqualTo(new[] { e5 }));

            Assert.That(discarded, Is.EqualTo(1));
            Assert.That(overflowEvents, Is.EqualTo(1));
        }

        [Test]
        public void EventOverflowAtPublishLimitIsKeptForNextPublish()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var handler = new EventQueueHandler(
                false,
                new MonitoredItemQueueFactory(telemetry),
                1,
                telemetry);
            handler.SetQueueSize(2, false);
            handler.QueueEvent(NewEvent(1));
            handler.QueueEvent(NewEvent(2));
            Assert.That(handler.SetQueueOverflowIfFull(), Is.True);

            var notifications = new Queue<QueuedEvent>();
            Assert.That(handler.Publish(null!, notifications, 2), Is.EqualTo(2u));
            // the overflow event did not fit, so it is still pending.
            Assert.That(handler.Overflow, Is.True);

            notifications.Clear();
            Assert.That(handler.Publish(null!, notifications, 2), Is.Zero);
            Assert.That(handler.Overflow, Is.False);
        }

        [Test]
        public void EventOverflowGeneratesOneOverflowEventPerLoss()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            int discarded = 0;
            int overflowEvents = 0;
            using var handler = new EventQueueHandler(
                false,
                new MonitoredItemQueueFactory(telemetry),
                1,
                telemetry,
                () => discarded++,
                () => overflowEvents++);
            handler.SetQueueSize(2, true);

            for (int i = 0; i < 5; i++)
            {
                handler.QueueEvent(NewEvent(i));
            }

            Assert.That(discarded, Is.EqualTo(3));
            Assert.That(overflowEvents, Is.EqualTo(1));
            Assert.That(handler.Overflow, Is.True);

            var notifications = new Queue<QueuedEvent>();
            handler.Publish(null!, notifications, 10);
            Assert.That(handler.Overflow, Is.False);

            handler.QueueEvent(NewEvent(5));
            handler.QueueEvent(NewEvent(6));
            handler.QueueEvent(NewEvent(7));

            Assert.That(discarded, Is.EqualTo(4));
            Assert.That(overflowEvents, Is.EqualTo(2));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void EventQueueShrinkSignalsOverflow(bool discardOldest)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            int discarded = 0;
            int overflowEvents = 0;
            using var handler = new EventQueueHandler(
                false,
                new MonitoredItemQueueFactory(telemetry),
                1,
                telemetry,
                () => discarded++,
                () => overflowEvents++);
            handler.SetQueueSize(10, discardOldest);
            for (int i = 0; i < 10; i++)
            {
                handler.QueueEvent(NewEvent(i));
            }

            Assert.That(handler.Overflow, Is.False);

            handler.SetQueueSize(4, discardOldest);

            Assert.That(handler.ItemsInQueue, Is.EqualTo(4));
            Assert.That(handler.Overflow, Is.True);
            Assert.That(discarded, Is.EqualTo(6));
            Assert.That(overflowEvents, Is.EqualTo(1));

            var notifications = new Queue<QueuedEvent>();
            Assert.That(handler.Publish(null!, notifications, 10), Is.EqualTo(4u));
            Assert.That(handler.Overflow, Is.False);
        }

        [Test]
        public void MonitoredItemPublishesOverflowEventAtPositionOfLoss()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using EventMonitoredItem monitoredItem = CreateEventMonitoredItem(telemetry, 3, false);

            var e1 = new AuditUrlMismatchEventState(null);
            var e2 = new AuditUrlMismatchEventState(null);
            var e3 = new AuditUrlMismatchEventState(null);
            var e4 = new AuditUrlMismatchEventState(null);
            var e5 = new AuditUrlMismatchEventState(null);
            monitoredItem.AsEvent().QueueEvent(e1);
            monitoredItem.AsEvent().QueueEvent(e2);
            monitoredItem.AsEvent().QueueEvent(e3);
            monitoredItem.AsEvent().QueueEvent(e4);

            var published = new List<object?>();
            var notifications = new Queue<QueuedEvent>();
            monitoredItem.AsEvent().Publish(new OperationContext(monitoredItem), notifications, 2);
            published.AddRange(notifications.Select(n => n.Handle));

            monitoredItem.AsEvent().QueueEvent(e5);

            for (int i = 0; i < 3; i++)
            {
                notifications.Clear();
                monitoredItem.AsEvent().Publish(new OperationContext(monitoredItem), notifications, 2);
                published.AddRange(notifications.Select(n => n.Handle));
            }

            Assert.That(published, Has.Count.EqualTo(5));
            Assert.That(published[0], Is.SameAs(e1));
            Assert.That(published[1], Is.SameAs(e2));
            Assert.That(published[2], Is.SameAs(e3));
            Assert.That(published[3], Is.AssignableTo<EventQueueOverflowEventState>());
            Assert.That(published[4], Is.SameAs(e5));
        }

        [Test]
        public void DataChangeOverflowBitSurvivesQueueRestoreWhenNotDiscardingOldest()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var queue = new DataChangeMonitoredItemQueue(false, 1, telemetry);

            using (var handler = new DataChangeQueueHandler(queue, false, 0, telemetry))
            {
                handler.SetQueueSize(2, false, DiagnosticsMasks.All);
                handler.QueueValue(new DataValue(new Variant(1)), ServiceResult.Good);
                handler.QueueValue(new DataValue(new Variant(2)), ServiceResult.Good);
                // the queue is full: 3 replaces 2 and reports the loss.
                Assert.That(
                    handler.QueueValue(new DataValue(new Variant(3)), ServiceResult.Good),
                    Is.True);
            }

            // a server restart hands the persisted queue to a new handler.
            var restored = new DataChangeMonitoredItemQueue(false, 1, telemetry);
            restored.ResetQueue(2, true);
            while (queue.Dequeue(out DataValue value, out ServiceResult error))
            {
                restored.Enqueue(value, error);
            }

            using var restoredHandler = new DataChangeQueueHandler(restored, false, 0, telemetry);
            Assert.That(restoredHandler.PublishSingleValue(out DataValue first, out _), Is.True);
            Assert.That(first.WrappedValue, Is.EqualTo(new Variant(1)));
            Assert.That(first.StatusCode.Overflow, Is.False);
            Assert.That(restoredHandler.PublishSingleValue(out DataValue second, out _), Is.True);
            Assert.That(second.WrappedValue, Is.EqualTo(new Variant(3)));
            Assert.That(second.StatusCode.Overflow, Is.True);
        }

        /// <summary>
        /// The buffer grows with the queued values: the queue reports the size it was
        /// given, keeps the order while it grows around a wrapped start, and discards the
        /// oldest value only once that size is reached.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void DataChangeQueueGrowsUpToQueueSizeAndKeepsOrder(bool queueErrors)
        {
            const int kQueueSize = 100;
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queue = new BufferObservingDataChangeQueue(telemetry);
            queue.ResetQueue(kQueueSize, queueErrors);
            Assert.That(queue.QueueSize, Is.EqualTo((uint)kQueueSize));
            Assert.That(queue.ItemsInQueue, Is.Zero);

            // the buffers are not allocated at the queue size.
            Assert.That(queue.ValueCapacity, Is.EqualTo(4));
            Assert.That(queue.ErrorCapacity, Is.EqualTo(queueErrors ? 4 : -1));

            // move the start off zero so that the first growth copies a wrapped buffer.
            int next = 0;
            for (int ii = 0; ii < 3; ii++)
            {
                queue.Enqueue(new DataValue(new Variant(next++)), new ServiceResult(StatusCodes.BadNoData));
            }
            int expected = 0;
            for (int ii = 0; ii < 2; ii++)
            {
                Assert.That(queue.Dequeue(out DataValue head, out _), Is.True);
                Assert.That(head.WrappedValue, Is.EqualTo(new Variant(expected++)));
            }

            // fill the queue, then overflow it by ten values.
            while (queue.ItemsInQueue < kQueueSize)
            {
                int capacity = queue.ValueCapacity;
                bool full = queue.ItemsInQueue == capacity;
                queue.Enqueue(new DataValue(new Variant(next++)), new ServiceResult(StatusCodes.BadNoData));

                // the buffers grow only when they are full, and never past the queue size.
                Assert.That(
                    queue.ValueCapacity,
                    Is.EqualTo(full ? Math.Min(kQueueSize, capacity * 2) : capacity));
                Assert.That(queue.ErrorCapacity, Is.EqualTo(queueErrors ? queue.ValueCapacity : -1));
            }
            Assert.That(queue.ValueCapacity, Is.EqualTo(kQueueSize));
            Assert.That(queue.QueueSize, Is.EqualTo((uint)kQueueSize));
            Assert.That(queue.TryPeekOldestValue(out DataValue oldest), Is.True);
            Assert.That(oldest.WrappedValue, Is.EqualTo(new Variant(expected)));
            for (int ii = 0; ii < 10; ii++)
            {
                queue.Enqueue(new DataValue(new Variant(next++)), new ServiceResult(StatusCodes.BadNoData));
            }
            expected += 10;
            Assert.That(queue.ItemsInQueue, Is.EqualTo(kQueueSize));
            Assert.That(queue.ValueCapacity, Is.EqualTo(kQueueSize));
            Assert.That(queue.ErrorCapacity, Is.EqualTo(queueErrors ? kQueueSize : -1));
            Assert.That(queue.TryPeekLastValue(out DataValue last), Is.True);
            Assert.That(last.WrappedValue, Is.EqualTo(new Variant(next - 1)));

            while (queue.Dequeue(out DataValue value, out ServiceResult error))
            {
                Assert.That(value.WrappedValue, Is.EqualTo(new Variant(expected++)));
                if (queueErrors)
                {
                    Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadNoData));
                }
                else
                {
                    Assert.That(error, Is.Null);
                }
            }
            Assert.That(expected, Is.EqualTo(next));
        }

        /// <summary>
        /// A restored queue is handed over while the host clock is still below the sampling
        /// interval. The first live sample after the restore must be queued behind the
        /// restored value instead of overwriting it.
        /// </summary>
        [Test]
        public void RestoredQueueKeepsValueWhenClockIsBelowSamplingInterval()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var clock = new MillisecondClock(500);
            var restored = new DataChangeMonitoredItemQueue(false, 1, telemetry);
            restored.ResetQueue(2, true);
            restored.Enqueue(new DataValue(new Variant(7)), ServiceResult.Good);

            using var handler = new DataChangeQueueHandler(
                restored, true, 1_000_000, telemetry, timeProvider: clock);
            handler.QueueValue(new DataValue(new Variant(2)), ServiceResult.Good);

            Assert.That(handler.ItemsInQueue, Is.EqualTo(2));
            Assert.That(handler.PublishSingleValue(out DataValue first, out _), Is.True);
            Assert.That(first.WrappedValue, Is.EqualTo(new Variant(7)));
            Assert.That(handler.PublishSingleValue(out DataValue second, out _), Is.True);
            Assert.That(second.WrappedValue, Is.EqualTo(new Variant(2)));
        }

        /// <summary>
        /// The policy travels with the surviving sample through overflow, replacement and resize.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void QueueResizingRetainsEachSamplesOmissionPolicy(bool discardOldest)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var queue = new DataChangeMonitoredItemQueue(false, 1, telemetry);
            using var handler = new DataChangeQueueHandler(queue, discardOldest, 0, telemetry);
            handler.SetQueueSize(2, discardOldest, DiagnosticsMasks.None);
            handler.QueueValue(new DataValue(1), ServiceResult.Good, optional: false);
            handler.QueueValue(new DataValue(2), ServiceResult.Good, optional: true);
            handler.QueueValue(new DataValue(3), ServiceResult.Good, optional: false);
            handler.SetQueueSize(4, discardOldest, DiagnosticsMasks.None);

            Assert.That(handler.PublishSingleValue(out DataValue first, out _), Is.True);
            Assert.That(first.WrappedValue.GetInt32(), Is.EqualTo(discardOldest ? 2 : 1));
            Assert.That(handler.LastDequeuedWasOptional, Is.EqualTo(discardOldest));
            Assert.That(handler.PublishSingleValue(out DataValue last, out _), Is.True);
            Assert.That(last.WrappedValue.GetInt32(), Is.EqualTo(3));
            Assert.That(handler.LastDequeuedWasOptional, Is.False);
        }

        /// <summary>
        /// A fresh handler coalesces a second sample relative to the first sample, not to
        /// timestamp zero, even when the host clock is still below the sampling interval.
        /// </summary>
        [Test]
        public void FreshHandlerCoalescesRelativeToFirstSampleWhenClockIsBelowInterval()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var clock = new MillisecondClock(100);
            var queue = new DataChangeMonitoredItemQueue(false, 1, telemetry);

            using var handler = new DataChangeQueueHandler(queue, false, 0, telemetry, timeProvider: clock);
            handler.SetQueueSize(4, true, DiagnosticsMasks.All);
            handler.SetSamplingInterval(1000);

            handler.QueueValue(new DataValue(new Variant(1)), ServiceResult.Good);
            clock.Advance(999);
            handler.QueueValue(new DataValue(new Variant(2)), ServiceResult.Good);
            Assert.That(handler.ItemsInQueue, Is.EqualTo(1));

            clock.Advance(1);
            handler.QueueValue(new DataValue(new Variant(3)), ServiceResult.Good);
            Assert.That(handler.ItemsInQueue, Is.EqualTo(2));

            Assert.That(handler.PublishSingleValue(out DataValue first, out _), Is.True);
            Assert.That(first.WrappedValue, Is.EqualTo(new Variant(2)));
            Assert.That(handler.PublishSingleValue(out DataValue second, out _), Is.True);
            Assert.That(second.WrappedValue, Is.EqualTo(new Variant(3)));
        }

        /// <summary>
        /// Changing the sampling interval after the first sample rebases the next sample time
        /// from the last sample onto the new interval.
        /// </summary>
        [TestCase(0)]
        [TestCase(10_000)]
        public void SamplingIntervalChangeRebasesNextSampleTimeAfterFirstSample(long start)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var clock = new MillisecondClock(start);
            var queue = new DataChangeMonitoredItemQueue(false, 1, telemetry);

            using var handler = new DataChangeQueueHandler(queue, false, 0, telemetry, timeProvider: clock);
            handler.SetQueueSize(4, true, DiagnosticsMasks.All);
            handler.SetSamplingInterval(1000);
            handler.QueueValue(new DataValue(new Variant(1)), ServiceResult.Good);

            handler.SetSamplingInterval(200);
            clock.Advance(199);
            handler.QueueValue(new DataValue(new Variant(2)), ServiceResult.Good);
            Assert.That(handler.ItemsInQueue, Is.EqualTo(1));

            clock.Advance(1);
            handler.QueueValue(new DataValue(new Variant(3)), ServiceResult.Good);
            Assert.That(handler.ItemsInQueue, Is.EqualTo(2));

            handler.SetSamplingInterval(0);
            handler.QueueValue(new DataValue(new Variant(4)), ServiceResult.Good);
            Assert.That(handler.ItemsInQueue, Is.EqualTo(3));
        }

        /// <summary>
        /// A monotonic clock with a millisecond frequency that starts at a chosen timestamp.
        /// </summary>
        /// <summary>
        /// Exposes the length of the buffers of a data change queue.
        /// </summary>
        private sealed class BufferObservingDataChangeQueue : DataChangeMonitoredItemQueue
        {
            public BufferObservingDataChangeQueue(ITelemetryContext telemetry)
                : base(false, 1, telemetry)
            {
            }

            public int ValueCapacity => m_values?.Length ?? -1;

            public int ErrorCapacity => m_errors?.Length ?? -1;
        }

        private sealed class MillisecondClock : TimeProvider
        {
            public MillisecondClock(long start)
            {
                m_now = start;
            }

            public override long TimestampFrequency => 1000;

            public override long GetTimestamp()
            {
                return m_now;
            }

            public void Advance(long milliseconds)
            {
                m_now += milliseconds;
            }

            private long m_now;
        }

        /// <summary>
        /// A durable queue transiently returns no event while it restores a persisted batch.
        /// Queued events are brought in line with a modification when they are published, so
        /// such a queue can neither reorder them nor leave some in the old layout.
        /// </summary>
        [Test]
        public void EventTransformKeepsOrderWhenDequeueFailsTransiently()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queue = new FlakyEventQueue(telemetry);
            queue.SetQueueSize(10, true);
            using var handler = new EventQueueHandler(queue, true, telemetry);
            for (int i = 0; i < 4; i++)
            {
                handler.QueueEvent(NewEvent(i));
            }

            queue.FailEveryOtherDequeue = true;
            handler.TransformQueuedEvents(fields => NewEvent(fields.EventFields[0].GetInt32() + 10));
            handler.QueueEvent(NewEvent(20));

            var notifications = new Queue<QueuedEvent>();
            for (int attempt = 0; attempt < 20 && handler.ItemsInQueue > 0; attempt++)
            {
                handler.Publish(null!, notifications, 10);
            }

            Assert.That(
                notifications.Select(n => n.EventFields[0].GetInt32()),
                Is.EqualTo(s_composedEventValues));
            Assert.That(handler.Overflow, Is.False);
        }

        /// <summary>
        /// Transforms of successive modifications compose for the events queued before the
        /// first one, and an event the transform drops is reported by an overflow event at
        /// its position (discardOldest FALSE).
        /// </summary>
        [Test]
        public void EventTransformsComposeAndReportDroppedEventsInPlace()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queue = new EventMonitoredItemQueue(false, 1, telemetry);
            queue.SetQueueSize(10, false);
            using var handler = new EventQueueHandler(queue, false, telemetry);
            handler.QueueEvent(NewEvent(1));
            handler.QueueEvent(NewEvent(2));
            handler.TransformQueuedEvents(fields => NewEvent(fields.EventFields[0].GetInt32() * 10));
            handler.QueueEvent(NewEvent(3));
            handler.TransformQueuedEvents(fields =>
                fields.EventFields[0].GetInt32() == 20 ? null : NewEvent(fields.EventFields[0].GetInt32() + 1));

            var notifications = new Queue<QueuedEvent>();
            handler.Publish(null!, notifications, 10, out bool overflowEventDue);

            // 1 -> 10 -> 11 is published, 2 -> 20 is dropped, the overflow event follows 11.
            Assert.That(notifications.Select(n => n.EventFields[0].GetInt32()), Is.EqualTo(s_firstTransformedEventValue));
            Assert.That(overflowEventDue, Is.True);

            notifications.Clear();
            handler.Publish(null!, notifications, 10, out overflowEventDue);
            Assert.That(notifications.Select(n => n.EventFields[0].GetInt32()), Is.EqualTo(s_lastTransformedEventValue));
            Assert.That(overflowEventDue, Is.False);
            Assert.That(handler.Overflow, Is.False);
        }

        /// <summary>
        /// The transforms of many modifications are applied one after the other when the
        /// event is published: the stack depth at the first transform does not grow with
        /// their number, and every transform is applied in order.
        /// </summary>
        [Test]
        public void EventTransformsOfManyModificationsDoNotAddStackDepth()
        {
            Assert.That(MeasurePublishStackDepth(4000, out int value4000), Is.LessThanOrEqualTo(
                MeasurePublishStackDepth(10, out int value10) + 4));
            Assert.That(value10, Is.EqualTo(10));
            Assert.That(value4000, Is.EqualTo(4000));

            static int MeasurePublishStackDepth(int transforms, out int value)
            {
                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                using var queue = new EventMonitoredItemQueue(false, 1, telemetry);
                queue.SetQueueSize(10, true);
                using var handler = new EventQueueHandler(queue, true, telemetry);
                handler.QueueEvent(NewEvent(0));

                int frames = 0;
                handler.TransformQueuedEvents(fields =>
                {
                    frames = new StackTrace(false).FrameCount;
                    return NewEvent(fields.EventFields[0].GetInt32() + 1);
                });
                for (int ii = 1; ii < transforms; ii++)
                {
                    handler.TransformQueuedEvents(fields => NewEvent(fields.EventFields[0].GetInt32() + 1));
                }

                var notifications = new Queue<QueuedEvent>();
                handler.Publish(null!, notifications, 10);
                value = notifications.Single().EventFields[0].GetInt32();
                return frames;
            }
        }

        /// <summary>
        /// With discardOldest FALSE the overflow event follows the events queued before the
        /// loss. A dequeue that transiently fails must not hand it out ahead of them.
        /// </summary>
        [Test]
        public void EventOverflowStaysBehindTransientlyFailingDequeue()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var queue = new FlakyEventQueue(telemetry);
            queue.SetQueueSize(2, false);
            using var handler = new EventQueueHandler(queue, false, telemetry);
            handler.QueueEvent(NewEvent(1));
            handler.QueueEvent(NewEvent(2));
            Assert.That(handler.SetQueueOverflowIfFull(), Is.True);

            queue.FailedDequeues = 1;
            var notifications = new Queue<QueuedEvent>();
            Assert.That(handler.Publish(null!, notifications, 10, out bool due), Is.Zero);
            Assert.That(due, Is.False, "the events queued before the loss are still queued");
            Assert.That(handler.Overflow, Is.True);

            Assert.That(handler.Publish(null!, notifications, 10, out due), Is.EqualTo(2u));
            Assert.That(due, Is.True);
            Assert.That(handler.Overflow, Is.False);
        }

        private static EventFieldList NewEvent(int value)
        {
            return new EventFieldList { EventFields = [new Variant(value)] };
        }

        /// <summary>
        /// An in-memory event queue whose dequeue fails on demand, the way a durable queue
        /// does while it restores a persisted batch.
        /// </summary>
        private sealed class FlakyEventQueue : EventMonitoredItemQueue
        {
            public FlakyEventQueue(ITelemetryContext telemetry)
                : base(false, 1, telemetry)
            {
            }

            public int FailedDequeues { get; set; }

            public bool FailEveryOtherDequeue { get; set; }

            public override bool Dequeue(out QueuedEvent value)
            {
                if (FailedDequeues > 0)
                {
                    FailedDequeues--;
                    value = default;
                    return false;
                }

                if (FailEveryOtherDequeue)
                {
                    m_failNext = !m_failNext;
                    if (m_failNext)
                    {
                        value = default;
                        return false;
                    }
                }

                return base.Dequeue(out value);
            }

            private bool m_failNext;
        }

        private static EventMonitoredItem CreateEventMonitoredItem(
            ITelemetryContext telemetry,
            uint queueSize,
            bool discardOldest)
        {
            var filter = new EventFilter();
            var serverMock = new Mock<IServerInternal>().WithServerDefaults();
            serverMock.Setup(s => s.Telemetry).Returns(telemetry);
            serverMock.Setup(s => s.MonitoredItemQueueFactory)
                .Returns(new MonitoredItemQueueFactory(telemetry));
            serverMock.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            serverMock.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));

            return TestMonitoredItems.CreateEvent(
                serverMock.Object,
                new Mock<IAsyncNodeManager>().Object,
                null!,
                1,
                2,
                new ReadValueId(),
                DiagnosticsMasks.All,
                TimestampsToReturn.Server,
                MonitoringMode.Reporting,
                3,
                filter,
                filter,
                null,
                1000.0,
                queueSize,
                discardOldest,
                1000,
                false);
        }
    }
}
