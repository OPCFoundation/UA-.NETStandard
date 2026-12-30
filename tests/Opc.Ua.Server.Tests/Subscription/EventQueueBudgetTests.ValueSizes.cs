// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The memory charged for a queued event follows the size of its values.
    /// </summary>
    public sealed partial class EventQueueBudgetTests
    {
        /// <summary>
        /// The memory charged for condition events with a comment covers what they hold.
        /// </summary>
        [TestCase(0, 0, true)]
        [TestCase(100, 0, true)]
        [TestCase(4_000, 0, true)]
        [TestCase(65_535, 0, true)]
        [TestCase(65_535, 65_535, true)]
        [TestCase(65_535, 65_535, false)]
        public async Task ConditionCommentsAreChargedWithTheirSizeAsync(
            int textLength, int localeLength, bool selectComment)
        {
            const int count = 200;
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration
            {
                MaxEventQueueMemoryPerSubscription = 0,
                MaxEventQueueMemory = 0
            })).ConfigureAwait(false);
            EventMonitoredItem item = AddItem(subscription, 10, 10_000, true);
            if (selectComment)
            {
                SelectFields(item, s_conditionFields);
            }
            TestAlarm alarm = CreateAlarm(item);
            AddComment(alarm, 10, 10);
            Publish(item);

            for (int ii = 0; ii < count; ii++)
            {
                AddComment(alarm, textLength, localeLength);
            }
            long charged = subscription.EventQueueBudget.Reserved;

            Assert.That(item.ItemsInQueue, Is.EqualTo(count));
            // Every event holds its own copy of the strings. The rest of the charge is the fixed
            // cost, a few small values and the part of the last block that is not used yet.
            long strings = 2L * (textLength + localeLength);
            Assert.That(charged / count, Is.InRange(strings, strings + 4096));
        }

        /// <summary>
        /// The limit of a subscription bounds what the events really hold, and the events that
        /// do not fit are reported as an overflow.
        /// </summary>
        [Test]
        public async Task LargeCommentsDoNotExceedTheLimitAsync()
        {
            const long limit = 8 * 1024 * 1024;
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration
            {
                MaxEventQueueMemoryPerSubscription = limit
            })).ConfigureAwait(false);
            EventMonitoredItem item = AddItem(subscription, 1, 10_000, false);
            TestAlarm alarm = CreateAlarm(item);
            AddComment(alarm, 10, 10);
            Publish(item);

            for (int ii = 0; ii < 300; ii++)
            {
                AddComment(alarm, 65_535, 65_535);
            }

            Assert.That(item.ItemsInQueue, Is.InRange(25, 32));
            Assert.That(item.ItemsInQueue * 4L * 65_535, Is.LessThanOrEqualTo(limit));
            // A client that lost condition events is asked to refresh as well.
            Assert.That(Publish(item), Has.Some.InstanceOf<EventQueueOverflowEventState>());
            Assert.That(subscription.EventQueueBudget.Reserved, Is.LessThanOrEqualTo(EventQueueLease.kMinBlock));
        }

        /// <summary>
        /// Events with small values are charged the fixed cost only.
        /// </summary>
        [Test]
        public async Task SmallValuesAreChargedTheFixedCostAsync()
        {
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            EventMonitoredItem item = AddItem(subscription, 1, 10_000, true);
            SelectFields(item, s_conditionFields);
            TestAlarm alarm = CreateAlarm(item);
            AddComment(alarm, 100, 5);
            item.QueueEvent(new AuditUrlMismatchEventState(null));

            Assert.That(item.ItemsInQueue, Is.EqualTo(2));
            Assert.That(GetLease(item).Used, Is.EqualTo(2 * EventQueueLease.GetCost(s_conditionFields.Length)));
        }

        /// <summary>
        /// A value of the instance is charged once, however often it is selected. The copies
        /// made for an index range are charged for each clause.
        /// </summary>
        [Test]
        public async Task SelectedValuesAreChargedOnceUnlessTheyAreCopiesAsync()
        {
            const int text = 20_000;
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            EventMonitoredItem item = AddItem(subscription, 1, 10_000, true);
            SelectFields(item, [.. Enumerable.Repeat(BrowseNames.ClientUserId, 50)]);
            TestAlarm alarm = CreateAlarm(item);
            alarm.ClientUserIdOverride = new string('u', text);

            AddComment(alarm, 10, 5);
            long shared = GetLease(item).Used - EventQueueLease.GetCost(50);
            Assert.That(shared, Is.InRange((2 * text) - 1024, (2 * text) + 1024));

            item.ClearQueuedNotifications();
            SelectFields(item, "0:9999", [.. Enumerable.Repeat(BrowseNames.ClientUserId, 50)]);
            AddComment(alarm, 10, 5);
            long copied = GetLease(item).Used - EventQueueLease.GetCost(50) - shared;
            Assert.That(copied, Is.InRange(50 * 20_000, 50 * 21_000));
        }

        /// <summary>
        /// Items that share the evaluation of an event are charged like an item on its own.
        /// </summary>
        [Test]
        public async Task SharedEvaluationIsChargedLikeASingleItemAsync()
        {
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            EventMonitoredItem[] items = [.. Enumerable.Range(0, 3)
                .Select(_ => AddItem(subscription, 4, 10_000, true))];
            var instance = new AuditUrlMismatchEventState(null);
            instance.Initialize(
                m_serverMock.Object.DefaultSystemContext, null, EventSeverity.Low, new LocalizedText(new string('m', 5000)));

            items[0].QueueEvent(instance);
            var evaluation = new EventMonitoredItem.SharedEventEvaluation();
            items[1].QueueSharedEvent(instance, items[1].GetSharedEventFilterKey()!, evaluation);
            items[2].QueueSharedEvent(instance, items[2].GetSharedEventFilterKey()!, evaluation);

            Assert.That(GetLease(items[0]).Used, Is.GreaterThan(10_000));
            Assert.That(items.Select(item => GetLease(item).Used), Is.All.EqualTo(GetLease(items[0]).Used));
        }

        /// <summary>
        /// Events queued before the item is assigned are charged with their own sizes.
        /// </summary>
        [Test]
        public async Task LargeEventsQueuedBeforeTheAssignmentAreChargedAsync([Values] bool discardOldest)
        {
            const int count = 10;
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration
            {
                MaxEventQueueMemoryPerSubscription = 100_000
            })).ConfigureAwait(false);

            // one of the events, the oldest or the newest, takes most of the budget.
            EventMonitoredItem item = AddItem(
                subscription,
                1,
                1000,
                discardOldest,
                beforeAssignment: item =>
                {
                    for (int ii = 0; ii < count; ii++)
                    {
                        item.QueueEvent(NewEvent(ii == (discardOldest ? 0 : count - 1) ? 90_000 : 10, 1));
                    }
                });

            Assert.That(item.ItemsInQueue, Is.EqualTo(count - 1));
            Assert.That(GetLease(item).Used, Is.EqualTo((count - 1) * EventQueueLease.GetCost(1)));
            Assert.That(Publish(item), Has.Count.EqualTo(count));
        }

        /// <summary>
        /// The memory charged is always the sum of the queued events, whichever way events of
        /// different sizes enter and leave the queue.
        /// </summary>
        [Test]
        public void ChargeFollowsTheQueuedEvents([Values(1, 2, 3)] int seed, [Values] bool discardOldest)
        {
            const long limit = 2_000_000;
            var random = new Random(seed);
            var server = new EventQueueBudget(limit);
            var budget = new EventQueueBudget(limit, server);
            var queue = new EventQueueHandler(false, m_queueFactory, 1, m_serverMock.Object.Telemetry);
            queue.SetQueueSize(100, discardOldest);
            queue.UseBudget(budget, m_serverMock.Object.DefaultSystemContext);
            using var context = new OperationContext(m_session, DiagnosticsMasks.None);
            var model = new List<long>();
            uint size = 100;

            for (int ii = 0; ii < 3000; ii++)
            {
                switch (random.Next(40))
                {
                    case 0:
                        var published = new Queue<QueuedEvent>();
                        queue.Publish(context, published, (uint)random.Next(1, 60));
                        model.RemoveRange(0, published.Count);
                        break;
                    case 1:
                        size = (uint)random.Next(1, 150);
                        queue.SetQueueSize(size, discardOldest);
                        int removed = model.Count - queue.ItemsInQueue;
                        model.RemoveRange(discardOldest ? 0 : queue.ItemsInQueue, removed);
                        break;
                    case 2 when random.Next(10) == 0:
                        queue.Clear();
                        model.Clear();
                        break;
                    default:
                        if (queue.SetQueueOverflowIfFull())
                        {
                            break;
                        }
                        int length = random.Next(3) == 0 ? random.Next(100_000) : random.Next(100);
                        QueuedEvent queued = NewEvent(length, random.Next(1, 20));
                        int before = queue.ItemsInQueue;
                        queue.QueueEvent(queued);
                        long cost = EventQueueLease.GetCost(queued.WithValueSize(
                            EventValueSize.Measure(m_serverMock.Object.DefaultSystemContext, queued.Handle, queued.EventFields)));
                        model.Add(cost);
                        if (discardOldest)
                        {
                            model.RemoveRange(0, model.Count - queue.ItemsInQueue);
                        }
                        else if (queue.ItemsInQueue == before)
                        {
                            model.RemoveAt(model.Count - 1);
                        }
                        break;
                }

                Assert.That(queue.ItemsInQueue, Is.EqualTo(model.Count));
                Assert.That(GetLease(queue).Used, Is.EqualTo(model.Sum()));
                Assert.That(budget.Reserved, Is.InRange(model.Sum(), limit));
            }

            queue.Dispose();
            Assert.That(budget.Reserved, Is.Zero);
            budget.Close();
            Assert.That(server.Reserved, Is.Zero);
        }

        /// <summary>
        /// The memory returned for an event is what was charged for it, also when the
        /// application changed the event after it was queued.
        /// </summary>
        [Test]
        public async Task ChangedEventReturnsWhatWasChargedAsync()
        {
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            EventMonitoredItem item = AddItem(subscription, 1, 10, true);
            BaseEventState[] events = [NewInstance(50_000), NewInstance(10)];
            item.QueueEvent(events[0]);
            item.QueueEvent(events[1]);

            events[0].Message!.Value = new LocalizedText("small");
            events[1].Message!.Value = new LocalizedText(new string('m', 70_000));
            using var context = new OperationContext(m_session, DiagnosticsMasks.None);
            item.Publish(context, new Queue<QueuedEvent>(), 1);

            Assert.That(GetLease(item).Used, Is.EqualTo(EventQueueLease.GetCost(1)));

            BaseEventState NewInstance(int length)
            {
                var e = new BaseEventState(null);
                e.Initialize(
                    m_serverMock.Object.DefaultSystemContext,
                    null,
                    EventSeverity.Low,
                    new LocalizedText(new string('m', length)));
                return e;
            }
        }

        /// <summary>
        /// An event that is larger than the whole budget is discarded without making room for it.
        /// </summary>
        [Test]
        public void EventLargerThanTheBudgetKeepsTheQueuedEvents([Values(3u, 10u)] uint queueSize)
        {
            var budget = new EventQueueBudget(100_000, new EventQueueBudget(80_000), 10_000);
            using var queue = new EventQueueHandler(false, m_queueFactory, 1, m_serverMock.Object.Telemetry);
            queue.SetQueueSize(queueSize, true);
            queue.UseBudget(budget, m_serverMock.Object.DefaultSystemContext);
            for (int ii = 0; ii < 3; ii++)
            {
                queue.QueueEvent(NewEvent(10, 1));
            }

            queue.QueueEvent(NewEvent(45_000, 1));

            Assert.That(queue.ItemsInQueue, Is.EqualTo(3));
            Assert.That(queue.Overflow, Is.True);
            Assert.That(GetLease(queue).Used, Is.EqualTo(3 * EventQueueLease.GetCost(1)));

            queue.QueueEvent(NewEvent(43_000, 1));
            Assert.That(queue.ItemsInQueue, Is.EqualTo(1), "This one fits when the others make room.");
            Assert.That(GetLease(queue).Used, Is.GreaterThan(80_000));
        }

        /// <summary>
        /// Index ranges of an array that the instance holds are views and do not copy it.
        /// </summary>
        [Test]
        public void ViewsOfAnArrayOfTheInstanceAreChargedOnce()
        {
            ArrayOf<int> values = new int[100_000].ToArrayOf();
            var instance = new ContextEventState(new Variant(values));
            Variant[] fields = [.. Enumerable.Range(0, 20).Select(ii => new Variant(values.Slice(ii, 10)))];

            int size = Measure(instance, fields);
            Assert.That(size, Is.InRange(400_000, 403_000));
            Assert.That(Measure(new FilteredRetainTarget(instance), fields), Is.EqualTo(size), "The wrapper is looked through.");

            Variant[] other = [new Variant(new int[100_000].ToArrayOf().Slice(5, 1))];
            Assert.That(Measure(instance, other), Is.InRange(799_000, 802_000));
        }

        /// <summary>
        /// Values are only measured for a queue that charges them.
        /// </summary>
        [Test]
        public async Task ItemWithoutBudgetDoesNotMeasureTheEventsAsync()
        {
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            var measured = new List<QueuedEvent>();
            EventMonitoredItem item = AddItem(subscription, 1, 10, true, beforeAssignment: item =>
            {
                var instance = new AuditUrlMismatchEventState(null);
                item.QueueSharedEvent(
                    instance, item.GetSharedEventFilterKey()!, new EventMonitoredItem.SharedEventEvaluation());
                using var context = new OperationContext(m_session, DiagnosticsMasks.None);
                var events = new Queue<QueuedEvent>();
                item.Publish(context, events, 10);
                measured.AddRange(events);
            });

            Assert.That(measured, Has.Count.EqualTo(1));
            Assert.That(measured[0].IsMeasured, Is.False);
            Assert.That(item.ItemsInQueue, Is.Zero);
        }

        private int Measure(object instance, Variant[] fields)
        {
            return EventValueSize.Measure(m_serverMock.Object.DefaultSystemContext, instance, fields);
        }

        /// <summary>
        /// An event that needs the context to return its children.
        /// </summary>
        private sealed class ContextEventState : BaseEventState
        {
            public ContextEventState(Variant value)
                : base(null)
            {
                m_value = new BaseDataVariableState(this) { Value = value };
            }

            public override void GetChildren(ISystemContext context, IList<BaseInstanceState> children)
            {
                Assert.That(context, Is.Not.Null);
                children.Add(m_value);
            }

            private readonly BaseDataVariableState m_value;
        }

        /// <summary>
        /// Deleting the subscription, as closing its session does, returns the memory of
        /// events with large values to the server.
        /// </summary>
        [Test]
        public async Task LargeEventsAreReturnedWhenTheSubscriptionIsDeletedAsync()
        {
            SubscriptionManager manager = CreateManager(new ServerConfiguration());
            Subscription subscription = await CreateSubscriptionAsync(manager).ConfigureAwait(false);
            EventMonitoredItem item = AddItem(subscription, 1, 1000, true);
            for (int ii = 0; ii < 20; ii++)
            {
                item.QueueEvent(NewEvent(100_000, 3));
            }
            var server = (EventQueueBudget)typeof(SubscriptionManager)
                .GetField("m_eventQueueBudget", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(manager)!;
            Assert.That(server.Reserved, Is.GreaterThan(20 * 200_000));

            using var context = new OperationContext(m_session, DiagnosticsMasks.None);
            await manager.DeleteSubscriptionAsync(context, subscription.Id, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(server.Reserved, Is.Zero);
        }

        private static QueuedEvent NewEvent(int length, int fieldCount)
        {
            var fields = new Variant[fieldCount];
            fields[0] = new Variant(new string('x', length));
            return new QueuedEvent(new EventFieldList { EventFields = fields });
        }

        private static EventQueueLease GetLease(EventMonitoredItem item)
        {
            return GetLease((EventQueueHandler)typeof(EventMonitoredItem)
                .GetField("m_eventQueueHandler", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(item)!);
        }

        private static EventQueueLease GetLease(EventQueueHandler queue)
        {
            return (EventQueueLease)typeof(EventQueueHandler)
                .GetField("m_lease", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(queue)!;
        }

        private static readonly string[] s_conditionFields =
        [
            BrowseNames.EventId, BrowseNames.EventType, BrowseNames.SourceNode, BrowseNames.SourceName,
            BrowseNames.Time, BrowseNames.Message, BrowseNames.Severity, BrowseNames.ConditionName,
            BrowseNames.Retain, BrowseNames.Comment
        ];

        private static void SelectFields(EventMonitoredItem item, params string[] names)
        {
            SelectFields(item, null, names);
        }

        private static void SelectFields(EventMonitoredItem item, string? indexRange, string[] names)
        {
            var filter = new EventFilter
            {
                SelectClauses = names.Select(name => new SimpleAttributeOperand
                {
                    BrowsePath = [new QualifiedName(name)],
                    AttributeId = Attributes.Value,
                    IndexRange = indexRange
                }).ToArray()
            };
            item.ModifyAttributes(
                DiagnosticsMasks.None, TimestampsToReturn.Both, item.ClientHandle,
                filter, filter, null, 0, 10_000, true);
        }

        private TestAlarm CreateAlarm(params EventMonitoredItem[] items)
        {
            ISystemContext context = m_serverMock.Object.DefaultSystemContext;
            var alarm = new TestAlarm { AutoReportStateChanges = true };
            alarm.Create(context, new NodeId(1), QualifiedName.From("Alarm"), default, true);
            alarm.SetEnableState(context, true);
            alarm.EventId!.Value = Uuid.NewUuid().ToByteString();
            alarm.SetAreEventsMonitored(context, true, false);
            alarm.OnReportEvent = (_, _, e) =>
            {
                if (e is InstanceStateSnapshot)
                {
                    foreach (EventMonitoredItem item in items)
                    {
                        item.QueueEvent(e);
                    }
                }
            };
            return alarm;
        }

        private void AddComment(TestAlarm alarm, int textLength, int localeLength)
        {
            var comment = new LocalizedText(new string('l', localeLength), new string('t', textLength));
            Assert.That(
                ServiceResult.IsGood(alarm.CallAddComment(m_serverMock.Object.DefaultSystemContext, comment)),
                Is.True);
        }

        /// <summary>
        /// Exposes the AddComment handler of the alarm.
        /// </summary>
        private sealed class TestAlarm : AlarmConditionState
        {
            public TestAlarm()
                : base(null)
            {
            }

            /// <summary>
            /// Replaces the user of the comments.
            /// </summary>
            public string? ClientUserIdOverride { get; set; }

            public override void SetComment(ISystemContext context, LocalizedText comment, string clientUserId)
            {
                base.SetComment(context, comment, ClientUserIdOverride ?? clientUserId);
            }

            public ServiceResult CallAddComment(ISystemContext context, LocalizedText comment)
            {
                return OnAddCommentCalled(context, new MethodState(this), NodeId, EventId!.Value, comment);
            }
        }
    }
}
