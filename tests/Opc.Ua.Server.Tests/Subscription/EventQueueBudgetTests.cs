// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The memory held by queued events is bounded per subscription and for the server,
    /// whatever the number of items, their queue sizes and the number of refreshes.
    /// </summary>
    [TestFixture]
    [Category("Subscription")]
    [Parallelizable]
    public sealed class EventQueueBudgetTests
    {
        private const int kVariantSize = 24;

        private Mock<IServerInternal> m_serverMock;
        private MonitoredItemQueueFactory m_queueFactory;
        private Session m_session;
        private List<IDisposable> m_disposables;
        private uint m_nextItemId;

        [SetUp]
        public void SetUp()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            m_disposables = [];
            m_nextItemId = 0;
            m_queueFactory = new MonitoredItemQueueFactory(telemetry);
            m_serverMock = new Mock<IServerInternal>();
            var diagnostics = new Mock<IServerDiagnostics>();
            diagnostics
                .Setup(d => d.CreateSubscriptionDiagnosticsAsync(
                    It.IsAny<ServerSystemContext>(),
                    It.IsAny<SubscriptionDiagnosticsDataType>(),
                    It.IsAny<DiagnosticsUpdateHandler>()))
                .ReturnsAsync(new NodeId(1));
            var serverNodeManager = new Mock<IServerNodeManager>();
            serverNodeManager.Setup(d => d.Diagnostics).Returns(diagnostics.Object);
            serverNodeManager.Setup(d => d.Capabilities).Returns(new Mock<IServerCapabilitiesRegistry>().Object);

            var namespaceUris = new NamespaceTable();
            m_serverMock.Setup(s => s.Telemetry).Returns(telemetry);
            m_serverMock.Setup(s => s.ServerNodeManager).Returns(serverNodeManager.Object);
            m_serverMock.Setup(s => s.Diagnostics).Returns(diagnostics.Object);
            m_serverMock.Setup(s => s.NodeManager).Returns(new Mock<IMasterNodeManager>().Object);
            m_serverMock.Setup(s => s.MonitoredItemQueueFactory).Returns(m_queueFactory);
            m_serverMock.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            m_serverMock.Setup(s => s.ServerUris).Returns(new StringTable());
            m_serverMock.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            m_serverMock.Setup(s => s.Factory).Returns(new Mock<IEncodeableFactory>().Object);
            m_serverMock.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(m_serverMock.Object));

            m_session = TestSessions.Create(
                m_serverMock.Object,
                new UserIdentity(new AnonymousIdentityToken()),
                sessionId: new NodeId(Guid.NewGuid()),
                clientApplicationUri: "urn:localhost:opcfoundation.org:EventQueueBudgetTests");
        }

        [TearDown]
        public void TearDown()
        {
            for (int ii = m_disposables.Count - 1; ii >= 0; ii--)
            {
                m_disposables[ii].Dispose();
            }
            m_session.Dispose();
            m_queueFactory.Dispose();
        }

        /// <summary>
        /// Repeated refreshes of a subscription that is never published stop growing the
        /// queues of its items with the default configuration.
        /// </summary>
        [Test]
        public async Task RepeatedConditionRefreshWithoutPublishIsBoundedAsync()
        {
            const int selectClauses = 256;
            const int itemCount = 100;
            const int refreshCount = 60;
            const long limit = 64 * 1024 * 1024;

            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            var items = new List<EventMonitoredItem>();
            for (int ii = 0; ii < itemCount; ii++)
            {
                // the where clause makes every filter a different one.
                items.Add(AddItem(subscription, selectClauses, queueSize: 10_000, discardOldest: true, ii + 1));
            }

            for (int ii = 0; ii < refreshCount; ii++)
            {
                await subscription.ConditionRefreshAsync().ConfigureAwait(false);
            }

            long queued = items.Sum(item => (long)item.ItemsInQueue);
            Assert.That(queued, Is.GreaterThan(0));
            Assert.That(
                queued * selectClauses * kVariantSize,
                Is.LessThanOrEqualTo(limit),
                $"{queued} events queued");
        }

        /// <summary>
        /// The configured limits of a subscription and of the server are not exceeded, and
        /// the memory of deleted subscriptions is available again.
        /// </summary>
        [Test]
        public async Task ServerLimitIsSharedBySubscriptionsAndReturnedOnDeleteAsync()
        {
            const long serverLimit = 4 * 1024 * 1024;
            SubscriptionManager manager = CreateManager(new ServerConfiguration
            {
                MaxEventQueueMemoryPerSubscription = 3 * 1024 * 1024,
                MaxEventQueueMemory = serverLimit
            });
            long cost = EventQueueLease.GetCost(16);

            Subscription first = await CreateSubscriptionAsync(manager).ConfigureAwait(false);
            Subscription second = await CreateSubscriptionAsync(manager).ConfigureAwait(false);
            Subscription third = await CreateSubscriptionAsync(manager).ConfigureAwait(false);
            EventMonitoredItem firstItem = AddItem(first, 16, 10_000, true);
            EventMonitoredItem secondItem = AddItem(second, 16, 10_000, true);
            EventMonitoredItem thirdItem = AddItem(third, 16, 10_000, true);

            Fill(firstItem, 5000);
            Fill(secondItem, 5000);
            Fill(thirdItem, 5000);

            Assert.That(firstItem.ItemsInQueue * cost, Is.LessThanOrEqualTo(3 * 1024 * 1024));
            Assert.That(firstItem.ItemsInQueue * cost, Is.GreaterThan(2 * 1024 * 1024));
            Assert.That(
                (firstItem.ItemsInQueue + secondItem.ItemsInQueue) * cost,
                Is.LessThanOrEqualTo(serverLimit + (2 * 64 * 1024)));
            Assert.That(thirdItem.ItemsInQueue, Is.GreaterThan(10), "The guaranteed part is available.");

            using var context = new OperationContext(m_session, DiagnosticsMasks.None);
            await manager.DeleteSubscriptionAsync(context, first.Id, CancellationToken.None).ConfigureAwait(false);
            int before = thirdItem.ItemsInQueue;
            Fill(thirdItem, 1000);
            Assert.That(thirdItem.ItemsInQueue, Is.EqualTo(before + 1000));

            await manager.DeleteSubscriptionAsync(context, second.Id, CancellationToken.None).ConfigureAwait(false);
            await manager.DeleteSubscriptionAsync(context, third.Id, CancellationToken.None).ConfigureAwait(false);
            var budget = (EventQueueBudget)typeof(SubscriptionManager)
                .GetField("m_eventQueueBudget", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(manager)!;
            Assert.That(budget.Reserved, Is.Zero);
        }

        /// <summary>
        /// A subscription without queued events holds no memory of the server, so the others
        /// can use all of it while the subscription still exists.
        /// </summary>
        [Test]
        public async Task ServerMemoryIsReturnedWhenItemsAreRemovedAsync([Values] bool publish)
        {
            const long serverLimit = 256 * 1024;
            SubscriptionManager manager = CreateManager(new ServerConfiguration { MaxEventQueueMemory = serverLimit });
            Subscription idle = await CreateSubscriptionAsync(manager).ConfigureAwait(false);
            Subscription busy = await CreateSubscriptionAsync(manager).ConfigureAwait(false);
            EventMonitoredItem idleItem = AddItem(idle, 16, 10_000, true);
            EventMonitoredItem busyItem = AddItem(busy, 16, 10_000, true);
            long cost = EventQueueLease.GetCost(16);

            Fill(idleItem, 1000);
            Assert.That(idleItem.ItemsInQueue * cost, Is.GreaterThan(serverLimit));
            Fill(busyItem, 1000);
            Assert.That(busyItem.ItemsInQueue * cost, Is.LessThanOrEqualTo(64 * 1024));

            if (publish)
            {
                Publish(idleItem);
            }
            else
            {
                idleItem.Dispose();
            }

            Fill(busyItem, 1000);
            Assert.That(busyItem.ItemsInQueue * cost, Is.GreaterThan(serverLimit));
        }

        /// <summary>
        /// An exhausted budget is reported like a full queue: an overflow event at the start
        /// with discardOldest and after the queued events without it, also for an item that
        /// has nothing queued.
        /// </summary>
        [Test]
        public async Task ExhaustedBudgetIsReportedAsOverflowAsync([Values(true, false)] bool discardOldest)
        {
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration
            {
                MaxEventQueueMemoryPerSubscription = 20 * EventQueueLease.GetCost(16)
            })).ConfigureAwait(false);
            EventMonitoredItem full = AddItem(subscription, 16, 1000, discardOldest);
            EventMonitoredItem empty = AddItem(subscription, 16, 1000, discardOldest);

            BaseEventState[] events = Fill(full, 50);
            Assert.That(full.ItemsInQueue, Is.EqualTo(20));
            Fill(empty, 1);
            Assert.That(empty.ItemsInQueue, Is.Zero);
            Assert.That(empty.IsReadyToPublish, Is.True);

            List<object?> published = Publish(full);
            Assert.That(published, Has.Count.EqualTo(21));
            Assert.That(published[discardOldest ? 0 : 20], Is.InstanceOf<EventQueueOverflowEventState>());
            Assert.That(
                published.Where(handle => handle is not EventQueueOverflowEventState),
                Is.EqualTo(discardOldest ? events.Skip(30) : events.Take(20)));

            published = Publish(empty);
            Assert.That(published, Has.Count.EqualTo(1));
            Assert.That(published[0], Is.InstanceOf<EventQueueOverflowEventState>());

            // publishing returned the memory.
            Fill(empty, 20);
            Assert.That(Publish(empty), Has.Count.EqualTo(20));
            Assert.That(subscription.EventQueueBudget.Reserved, Is.LessThanOrEqualTo(2 * EventQueueLease.kMinBlock));
        }

        /// <summary>
        /// Publishing, shrinking, clearing and disabling a queue return its memory.
        /// </summary>
        [Test]
        public async Task MemoryIsReturnedWhenEventsLeaveTheQueueAsync()
        {
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            EventQueueBudget budget = subscription.EventQueueBudget;
            EventMonitoredItem item = AddItem(subscription, 16, 1000, true);
            long cost = EventQueueLease.GetCost(16);

            Fill(item, 500);
            Assert.That(budget.Reserved, Is.InRange(500 * cost, (500 * cost) + EventQueueLease.kMaxBlock));

            item.ModifyAttributes(
                DiagnosticsMasks.None, TimestampsToReturn.Both, 1,
                item.EventFilter, item.EventFilter, null, 0, 100, true);
            Assert.That(item.ItemsInQueue, Is.EqualTo(100));
            Assert.That(budget.Reserved, Is.InRange(100 * cost, (100 * cost) + EventQueueLease.kMaxBlock));

            item.ClearQueuedNotifications();
            Assert.That(budget.Reserved, Is.LessThanOrEqualTo(EventQueueLease.kMinBlock));

            Fill(item, 100);
            item.SetMonitoringMode(MonitoringMode.Disabled);
            Assert.That(budget.Reserved, Is.Zero);

            item.SetMonitoringMode(MonitoringMode.Reporting);
            Fill(item, 100);
            Assert.That(budget.Reserved, Is.GreaterThanOrEqualTo(100 * cost));
            item.Dispose();
            Assert.That(budget.Reserved, Is.Zero);
        }

        /// <summary>
        /// The refresh events of items with an equal filter share the field values, and each
        /// item still gets both events, although its where clause rejects them.
        /// </summary>
        [Test]
        public async Task RefreshEventsShareFieldsOfEqualFiltersAsync()
        {
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            EventMonitoredItem[] items =
            [
                AddItem(subscription, 8, 100, true, 1000),
                AddItem(subscription, 8, 100, true, 1000),
                AddItem(subscription, 4, 100, true, 1000)
            ];

            await subscription.ConditionRefreshAsync().ConfigureAwait(false);

            var published = new List<QueuedEvent[]>();
            foreach (EventMonitoredItem item in items)
            {
                var events = new Queue<QueuedEvent>();
                using var context = new OperationContext(m_session, DiagnosticsMasks.None);
                item.Publish(context, events, 100);
                published.Add([.. events]);
                Assert.That(events, Has.Count.EqualTo(2));
                Assert.That(published[^1][0].ClientHandle, Is.EqualTo(item.ClientHandle));
            }
            for (int ii = 0; ii < 2; ii++)
            {
                Assert.That(
                    published[0][ii].EventFields.Span == published[1][ii].EventFields.Span,
                    Is.True);
                Assert.That(published[2][ii].EventFields.Count, Is.EqualTo(4));
            }
        }

        /// <summary>
        /// A queued refresh event keeps its identity when the select clauses change before it
        /// is published, although the queue does not keep the event node.
        /// </summary>
        [Test]
        public async Task RefreshEventIsResolvedAgainAfterTheSelectClausesChangeAsync()
        {
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            EventMonitoredItem unchanged = AddItem(subscription, 1, 100, true);
            EventMonitoredItem modified = AddItem(subscription, 1, 100, true);
            await subscription.ConditionRefreshAsync().ConfigureAwait(false);

            string[] names =
            [
                BrowseNames.EventId, BrowseNames.EventType, BrowseNames.SourceNode, BrowseNames.SourceName,
                BrowseNames.Time, BrowseNames.Message, BrowseNames.Severity
            ];
            var filter = new EventFilter
            {
                SelectClauses = names.Select(name => new SimpleAttributeOperand
                {
                    TypeDefinitionId = ObjectTypeIds.BaseEventType,
                    BrowsePath = [new QualifiedName(name)],
                    AttributeId = Attributes.Value
                }).ToArray()
            };
            modified.ModifyAttributes(
                DiagnosticsMasks.None, TimestampsToReturn.Both, 7, filter, filter, null, 0, 100, true);

            using var context = new OperationContext(m_session, DiagnosticsMasks.None);
            var expected = new Queue<QueuedEvent>();
            var actual = new Queue<QueuedEvent>();
            unchanged.Publish(context, expected, 100);
            modified.Publish(context, actual, 100);

            Assert.That(actual, Has.Count.EqualTo(2));
            NodeId[] types = [ObjectTypeIds.RefreshStartEventType, ObjectTypeIds.RefreshEndEventType];
            for (int ii = 0; ii < 2; ii++)
            {
                ArrayOf<Variant> fields = actual.Dequeue().EventFields;
                Assert.That(fields[0], Is.EqualTo(expected.Dequeue().EventFields[0]));
                Assert.That(fields[1], Is.EqualTo(new Variant(types[ii])));
                Assert.That(fields[2], Is.EqualTo(new Variant(new NodeId(1))));
                Assert.That(fields[3], Is.EqualTo(new Variant($"Subscription/{subscription.Id}")));
                Assert.That(fields[4].IsNull, Is.False);
                Assert.That(fields[5].TryGetValue(out LocalizedText message), Is.True);
                Assert.That(message.Text, Does.Contain(ii == 0 ? "started" : "completed"));
                Assert.That(fields[6], Is.EqualTo(new Variant((ushort)EventSeverity.Low)));
            }
        }

        /// <summary>
        /// The events of a refresh do not use up the event identities of the server, also when
        /// they stay queued, so the events of other sources are still admitted.
        /// </summary>
        [Test]
        public async Task QueuedRefreshEventsDoNotUseUpEventIdentitiesAsync([Values] bool required)
        {
            const int capacity = 16;
            var eventManager = new EventManager(
                m_serverMock.Object, 10_000, 10_000, new EventIdentityAdmissionOptions { MaxEventIdentities = capacity });
            m_disposables.Add(eventManager);
            m_serverMock.Setup(server => server.EventManager).Returns(eventManager);
            if (required)
            {
                eventManager.ReserveEventIdentity(
                    Uuid.NewUuid().ToByteString(), new Mock<IEventIdentitySource>().Object).Dispose();
            }

            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            EventMonitoredItem item = AddItem(subscription, 1, 10_000, true);
            for (int ii = 0; ii < capacity; ii++)
            {
                await subscription.ConditionRefreshAsync().ConfigureAwait(false);
            }
            Assert.That(item.ItemsInQueue, Is.EqualTo(2 * capacity));

            var other = new BaseEventState(null);
            ISystemContext context = m_serverMock.Object.DefaultSystemContext;
            other.Initialize(context, null, EventSeverity.Low, new LocalizedText("event"));
            Assert.DoesNotThrow(() => eventManager.AdmitEvent(context, other));
            Assert.That(eventManager.EventIdentityAdmissionStatus, Is.EqualTo(StatusCodes.Good));

            using var operation = new OperationContext(m_session, DiagnosticsMasks.None);
            var published = new Queue<QueuedEvent>();
            item.Publish(operation, published, 100);
            Assert.That(published, Has.Count.EqualTo(2 * capacity));
            Assert.That(published.Select(queued => queued.AdmissionStamp), Is.All.Not.Null);
        }

        /// <summary>
        /// Another source cannot use the EventId of a refresh event, neither while the refresh
        /// event is queued nor later. Other EventIds of the same length are admitted.
        /// </summary>
        [Test]
        public async Task EventIdOfARefreshEventIsNotAdmittedForOtherSourcesAsync()
        {
            var eventManager = new EventManager(m_serverMock.Object, 10_000, 10_000);
            m_disposables.Add(eventManager);
            m_serverMock.Setup(server => server.EventManager).Returns(eventManager);
            IEventIdentitySource source = new Mock<IEventIdentitySource>().Object;
            eventManager.ReserveEventIdentity(ByteString.From(new byte[32]), source).Dispose();

            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration()))
                .ConfigureAwait(false);
            EventMonitoredItem item = AddItem(subscription, 1, 10, true);
            await subscription.ConditionRefreshAsync().ConfigureAwait(false);

            using var operation = new OperationContext(m_session, DiagnosticsMasks.None);
            var published = new Queue<QueuedEvent>();
            item.Publish(operation, published, 100);
            Assert.That(published, Has.Count.EqualTo(2));
            ISystemContext context = m_serverMock.Object.DefaultSystemContext;
            foreach (QueuedEvent queued in published)
            {
                Assert.That(queued.EventFields[0].TryGetValue(out ByteString eventId), Is.True);
                Assert.That(
                    () => eventManager.ReserveEventIdentity(eventId, source),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadSecurityChecksFailed));

                var copy = new BaseEventState(null);
                copy.Initialize(context, null, EventSeverity.Low, new LocalizedText("event"));
                copy.EventId!.Value = eventId;
                Assert.That(
                    () => eventManager.AdmitEvent(context, copy),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadSecurityChecksFailed));
            }
        }

        /// <summary>
        /// Concurrent reservations never exceed the limits, and everything is returned.
        /// </summary>
        [Test]
        public void ConcurrentLeasesStayWithinTheBudget()
        {
            const long limit = 2 * 1024 * 1024;
            var server = new EventQueueBudget(limit);
            EventQueueBudget[] budgets = [.. Enumerable.Range(0, 4)
                .Select(_ => new EventQueueBudget(limit, server, 64 * 1024))];
            long cost = EventQueueLease.GetCost(8);
            long used = 0;
            long highest = 0;

            Parallel.For(0, 16, index =>
            {
                var lease = new EventQueueLease(budgets[index % budgets.Length]);
                var random = new Random(index);
                int count = 0;
                for (int ii = 0; ii < 20_000; ii++)
                {
                    if (random.Next(5) != 0 && lease.TryReserve(cost))
                    {
                        lease.Add(cost);
                        count++;
                        long now = Interlocked.Add(ref used, cost);
                        long seen;
                        while (now > (seen = Volatile.Read(ref highest)) &&
                            Interlocked.CompareExchange(ref highest, now, seen) != seen)
                        {
                        }
                    }
                    else if (count > 0)
                    {
                        int removed = random.Next(count) + 1;
                        Interlocked.Add(ref used, -removed * cost);
                        for (int jj = 0; jj < removed; jj++)
                        {
                            lease.Remove(cost);
                        }
                        count -= removed;
                        lease.Settle(count);
                    }
                }
                Interlocked.Add(ref used, -count * cost);
                lease.ReleaseAll();
            });

            Assert.That(highest, Is.LessThanOrEqualTo(limit + (budgets.Length * 64 * 1024)));
            Assert.That(budgets.Select(budget => budget.Reserved), Is.All.Zero);
            foreach (EventQueueBudget budget in budgets)
            {
                budget.Close();
                Assert.That(budget.TryReserve(1), Is.False);
            }
            Assert.That(server.Reserved, Is.Zero);
        }

        /// <summary>
        /// A server budget that has less room than a whole block is used up to its limit, and
        /// everything drawn from it is returned.
        /// </summary>
        [TestCase(1)]
        [TestCase(128 * 1024)]
        [TestCase((256 * 1024) + 5000)]
        public void ServerBudgetIsUsedUpToItsLimit(int serverLimit)
        {
            const long guaranteed = 64 * 1024;
            const long step = 100;
            var server = new EventQueueBudget(serverLimit);
            var first = new EventQueueBudget(0, server, guaranteed);
            var second = new EventQueueBudget(0, server, guaranteed);

            foreach (EventQueueBudget budget in new[] { first, second })
            {
                while (budget.TryReserve(step))
                {
                }
                Assert.That(budget.Reserved, Is.InRange(guaranteed + serverLimit - step, guaranteed + serverLimit));
                Assert.That(server.Reserved, Is.LessThanOrEqualTo(serverLimit));

                budget.Release(budget.Reserved);
                Assert.That(server.Reserved, Is.Zero);
            }
        }

        /// <summary>
        /// A queue that discarded all its events for a larger one that does not fit either
        /// returns their memory, so other queues can use it.
        /// </summary>
        [Test]
        public void QueueEmptiedByALargerEventReturnsItsMemory()
        {
            long small = EventQueueLease.GetCost(1);
            var budget = new EventQueueBudget(4 * small);
            using var queue = new EventQueueHandler(false, m_queueFactory, 1, m_serverMock.Object.Telemetry);
            queue.SetQueueSize(10, true);
            queue.UseBudget(budget, 1);
            queue.QueueEvent(NewEvent(1));
            queue.QueueEvent(NewEvent(1));
            Assert.That(budget.TryReserve(4 * small - budget.Reserved), Is.True, "Other queues use the rest.");

            queue.QueueEvent(NewEvent(1000));

            Assert.That(queue.ItemsInQueue, Is.Zero);
            Assert.That(queue.Overflow, Is.True);
            Assert.That(budget.TryReserve(2 * small), Is.True);

            static QueuedEvent NewEvent(int fieldCount)
            {
                return new QueuedEvent(new EventFieldList { EventFields = new Variant[fieldCount] });
            }
        }

        /// <summary>
        /// A reservation made while the budget of the subscription returns spare blocks keeps
        /// the memory of the server that backs it.
        /// </summary>
        [Test]
        public void ReservationWhileSpareBlocksAreReturnedStaysCovered()
        {
            const long block = EventQueueBudget.kParentBlock;
            var server = new EventQueueBudget(8 * block);
            var budget = new EventQueueBudget(8 * block, server);
            Assert.That(budget.TryReserve(8 * block), Is.True);

            bool reserved = false;
            budget.ReturningSpareBlocks = () => reserved = budget.TryReserve(5 * block);
            budget.Release(8 * block);

            Assert.That(reserved, Is.True);
            Assert.That(budget.Reserved, Is.EqualTo(5 * block));
            Assert.That(server.Reserved, Is.GreaterThanOrEqualTo(5 * block));

            budget.ReturningSpareBlocks = null;
            budget.Release(5 * block);
            budget.Close();
            Assert.That(server.Reserved, Is.Zero);
        }

        /// <summary>
        /// Events queued before the item is assigned to its subscription are charged by the
        /// assignment. Those the budget has no room for are reported as an overflow.
        /// </summary>
        [Test]
        public async Task EventsQueuedBeforeTheAssignmentAreChargedAsync([Values(true, false)] bool discardOldest)
        {
            long cost = EventQueueLease.GetCost(16);
            Subscription subscription = await CreateSubscriptionAsync(CreateManager(new ServerConfiguration
            {
                MaxEventQueueMemoryPerSubscription = 20 * cost
            })).ConfigureAwait(false);
            BaseEventState[] first = [];
            BaseEventState[] second = [];

            EventMonitoredItem fits = AddItem(
                subscription, 16, 1000, discardOldest, beforeAssignment: item => first = Fill(item, 15));
            Assert.That(subscription.EventQueueBudget.Reserved, Is.EqualTo(15 * cost));

            EventMonitoredItem overflows = AddItem(
                subscription, 16, 1000, discardOldest, beforeAssignment: item => second = Fill(item, 50));
            Assert.That(subscription.EventQueueBudget.Reserved, Is.EqualTo(20 * cost));
            Assert.That(overflows.ItemsInQueue, Is.EqualTo(5));

            Assert.That(Publish(fits), Is.EqualTo(first));
            List<object?> published = Publish(overflows);
            Assert.That(published, Has.Count.EqualTo(6));
            Assert.That(published[discardOldest ? 0 : 5], Is.InstanceOf<EventQueueOverflowEventState>());
            Assert.That(
                published.Where(handle => handle is not EventQueueOverflowEventState),
                Is.EqualTo(discardOldest ? second.Skip(45) : second.Take(5)));
        }

        private static BaseEventState[] Fill(EventMonitoredItem item, int count)
        {
            var events = new BaseEventState[count];
            for (int ii = 0; ii < count; ii++)
            {
                events[ii] = new AuditUrlMismatchEventState(null);
                item.QueueEvent(events[ii]);
            }
            return events;
        }

        private List<object?> Publish(EventMonitoredItem item)
        {
            var events = new Queue<QueuedEvent>();
            using var context = new OperationContext(m_session, DiagnosticsMasks.None);
            item.Publish(context, events, 1000);
            return [.. events.Select(queued => queued.Handle)];
        }

        private SubscriptionManager CreateManager(ServerConfiguration configuration)
        {
            var manager = new SubscriptionManager(
                m_serverMock.Object,
                new ApplicationConfiguration { ServerConfiguration = configuration });
            m_serverMock.SetupGet(server => server.SubscriptionManager).Returns(manager);
            m_disposables.Add(manager);
            return manager;
        }

        private async Task<Subscription> CreateSubscriptionAsync(SubscriptionManager manager)
        {
            CreateSubscriptionResponse created = await manager.CreateSubscriptionAsync(
                new OperationContext(m_session, DiagnosticsMasks.None),
                requestedPublishingInterval: 1000,
                requestedLifetimeCount: 30,
                requestedMaxKeepAliveCount: 10,
                maxNotificationsPerPublish: 0,
                publishingEnabled: true,
                priority: 0).ConfigureAwait(false);
            Assert.That(manager.TryGetSubscription(created.SubscriptionId, out ISubscription? subscription), Is.True);
            return (Subscription)subscription!;
        }

        /// <summary>
        /// Adds an event item to the subscription. Items with an equal
        /// <paramref name="severity"/> have an equal filter.
        /// </summary>
        private EventMonitoredItem AddItem(
            Subscription subscription,
            int selectClauses,
            uint queueSize,
            bool discardOldest,
            int severity = 0,
            Action<EventMonitoredItem>? beforeAssignment = null)
        {
            var filter = new EventFilter
            {
                SelectClauses = Enumerable.Range(0, selectClauses)
                    .Select(_ => new SimpleAttributeOperand
                    {
                        TypeDefinitionId = ObjectTypeIds.BaseEventType,
                        BrowsePath = [new QualifiedName(BrowseNames.EventId)],
                        AttributeId = Attributes.Value
                    })
                    .ToArray()
            };
            if (severity > 0)
            {
                filter.WhereClause = new ContentFilter
                {
                    Elements =
                    [
                        new ContentFilterElement
                        {
                            FilterOperator = FilterOperator.GreaterThanOrEqual,
                            FilterOperands =
                            [
                                new ExtensionObject(new SimpleAttributeOperand
                                {
                                    TypeDefinitionId = ObjectTypeIds.BaseEventType,
                                    BrowsePath = [new QualifiedName(BrowseNames.Severity)],
                                    AttributeId = Attributes.Value
                                }),
                                new ExtensionObject(new LiteralOperand { Value = Variant.From((ushort)severity) })
                            ]
                        }
                    ]
                };
            }

            uint id = ++m_nextItemId;
            EventMonitoredItem item = TestMonitoredItems.CreateEvent(
                m_serverMock.Object,
                new Mock<IAsyncNodeManager>().Object,
                null!,
                subscription.Id,
                id,
                new ReadValueId { NodeId = ObjectIds.Server },
                DiagnosticsMasks.None,
                TimestampsToReturn.Both,
                MonitoringMode.Reporting,
                id,
                filter,
                filter,
                null,
                0,
                queueSize,
                discardOldest,
                0);
            beforeAssignment?.Invoke(item);
            item.SubscriptionCallback = subscription;
            m_disposables.Add(item);

            var items = (Dictionary<uint, LinkedListNode<IMonitoredItem>>)GetField(subscription, "m_monitoredItems");
            var itemsToCheck = (LinkedList<IMonitoredItem>)GetField(subscription, "m_itemsToCheck");
            items.Add(id, itemsToCheck.AddLast(item));
            return item;
        }

        private static object GetField(Subscription subscription, string name)
        {
            return typeof(Subscription).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(subscription)!;
        }
    }
}
