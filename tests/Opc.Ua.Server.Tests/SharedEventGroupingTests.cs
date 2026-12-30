// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: the monitored items are disposed by the fixture.
#pragma warning disable CA2000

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
    /// Grouping the event monitored items of a notifier or of a refresh by filter costs a
    /// bounded number of filter comparisons per item, also when the hash codes of different
    /// filters are equal.
    /// </summary>
    [TestFixture]
    [Category("MonitoredItem")]
    [Parallelizable]
    public sealed class SharedEventGroupingTests
    {
        private Mock<IServerInternal> m_serverMock = null!;
        private MonitoredItemQueueFactory m_queueFactory = null!;
        private Session m_session = null!;
        private List<IDisposable> m_disposables = null!;
        private uint m_nextItemId;
        private int m_comparisons;

        [SetUp]
        public void SetUp()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            m_disposables = [];
            m_nextItemId = 0;
            m_comparisons = 0;
            m_queueFactory = new MonitoredItemQueueFactory(telemetry);
            m_serverMock = new Mock<IServerInternal>().WithServerDefaults();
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
            var typeTable = new TypeTable(namespaceUris);
            typeTable.AddSubtype(ObjectTypeIds.BaseObjectType, default);
            typeTable.AddSubtype(ObjectTypeIds.BaseEventType, ObjectTypeIds.BaseObjectType);
            m_serverMock.Setup(s => s.Telemetry).Returns(telemetry);
            m_serverMock.Setup(s => s.ServerNodeManager).Returns(serverNodeManager.Object);
            m_serverMock.Setup(s => s.Diagnostics).Returns(diagnostics.Object);
            m_serverMock.Setup(s => s.NodeManager).Returns(new Mock<IMasterNodeManager>().Object);
            m_serverMock.Setup(s => s.MonitoredItemQueueFactory).Returns(m_queueFactory);
            m_serverMock.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            m_serverMock.Setup(s => s.ServerUris).Returns(new StringTable());
            m_serverMock.Setup(s => s.TypeTree).Returns(typeTable);
            m_serverMock.Setup(s => s.Factory).Returns(new Mock<IEncodeableFactory>().Object);
            m_serverMock.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(m_serverMock.Object));

            m_session = TestSessions.Create(
                m_serverMock.Object,
                new UserIdentity(new AnonymousIdentityToken()),
                sessionId: new NodeId(Guid.NewGuid()),
                clientApplicationUri: "urn:localhost:opcfoundation.org:SharedEventGroupingTests");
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
        /// Different filters with one hash code are compared a bounded number of times per
        /// item, for a reported event and for the two events of a refresh, and every item
        /// still gets the result of its own where clause.
        /// </summary>
        [Test]
        public async Task FiltersWithOneHashCodeAreComparedABoundedNumberOfTimesAsync()
        {
            const int itemCount = 500;
            const int limit = itemCount * EventMonitoredItem.SharedEventEvaluations.MaxGroupsPerHashCode;
            Subscription subscription = await CreateSubscriptionAsync().ConfigureAwait(false);
            MonitoredNode2 node = CreateMonitoredNode();
            var items = new List<EventMonitoredItem>();
            for (int ii = 1; ii <= itemCount; ii++)
            {
                // a negative literal rejects every event, a positive one accepts it.
                EventMonitoredItem item = AddItem(subscription, CreateFilter(ii % 2 == 0 ? -ii : ii));
                node.Add((IEventMonitoredItem)item);
                items.Add(item);
            }
            Assert.That(
                items.Select(item => item.GetSharedEventFilterKey()!.GetHashCode()).Distinct().Count(),
                Is.EqualTo(1),
                "The filters of this test must have one hash code.");

            for (int ii = 0; ii < 2; ii++)
            {
                m_comparisons = 0;
                await ReportEventAsync(node).ConfigureAwait(false);
                Assert.That(m_comparisons, Is.LessThanOrEqualTo(limit), $"event {ii}");
            }
            for (int ii = 0; ii < items.Count; ii++)
            {
                Assert.That(Publish(items[ii]), Has.Count.EqualTo(ii % 2 == 0 ? 2 : 0), $"item {ii}");
            }

            m_comparisons = 0;
            await subscription.ConditionRefreshAsync().ConfigureAwait(false);
            Assert.That(m_comparisons, Is.LessThanOrEqualTo(2 * limit), "refresh");
            for (int ii = 0; ii < items.Count; ii++)
            {
                Assert.That(Publish(items[ii]), Has.Count.EqualTo(2), $"item {ii}");
            }
        }

        /// <summary>
        /// Items with an equal filter share the field values also when other filters have
        /// the same hash code, and different filters never share them.
        /// </summary>
        [Test]
        public async Task EqualFiltersShareOneEvaluationNextToOthersWithTheSameHashCodeAsync()
        {
            const int groups = EventMonitoredItem.SharedEventEvaluations.MaxGroupsPerHashCode;
            Subscription subscription = await CreateSubscriptionAsync().ConfigureAwait(false);
            MonitoredNode2 node = CreateMonitoredNode();
            var items = new List<EventMonitoredItem>();
            for (int ii = 0; ii < groups * 5; ii++)
            {
                EventMonitoredItem item = AddItem(subscription, CreateFilter((ii % groups) + 1));
                node.Add((IEventMonitoredItem)item);
                items.Add(item);
            }

            await ReportEventAsync(node).ConfigureAwait(false);

            List<QueuedEvent> published = [.. items.Select(item => Publish(item).Single())];
            for (int ii = 0; ii < published.Count; ii++)
            {
                for (int jj = 0; jj < ii; jj++)
                {
                    Assert.That(
                        SharesFields(published[ii], published[jj]),
                        Is.EqualTo(ii % groups == jj % groups),
                        $"items {ii} and {jj}");
                }
            }
        }

        /// <summary>
        /// The lookup of another event that uses the same key at the same time does not
        /// change how many groups a lookup keeps.
        /// </summary>
        [Test]
        public void OverlappingLookupsOfOneKeyKeepTheirOwnGroups()
        {
            const int groups = EventMonitoredItem.SharedEventEvaluations.MaxGroupsPerHashCode;
            var key = new EventMonitoredItem.SharedEventFilterKey(CreateFilter(100), null);
            var others = new EventMonitoredItem.SharedEventEvaluations();
            for (int ii = 1; ii <= groups; ii++)
            {
                others.GetOrAdd(new EventMonitoredItem.SharedEventFilterKey(CreateFilter(ii), null));
            }

            // the comparison with the first group runs the whole lookup of the other event.
            bool overlapped = false;
            var first = new CountingEventFilter(() =>
            {
                if (!overlapped)
                {
                    overlapped = true;
                    var thread = new Thread(() => others.GetOrAdd(key));
                    thread.Start();
                    thread.Join();
                }
            })
            {
                SelectClauses = key.Filter.SelectClauses,
                WhereClause = CreateFilter(101).WhereClause
            };
            var evaluations = new EventMonitoredItem.SharedEventEvaluations();
            evaluations.GetOrAdd(new EventMonitoredItem.SharedEventFilterKey(first, null));
            evaluations.GetOrAdd(new EventMonitoredItem.SharedEventFilterKey(CreateFilter(102), null));
            overlapped = false;

            EventMonitoredItem.SharedEventEvaluation evaluation = evaluations.GetOrAdd(key);

            Assert.That(overlapped, Is.True);
            Assert.That(evaluations.GetOrAdd(key), Is.SameAs(evaluation), "The group must be kept.");
        }

        /// <summary>
        /// After a filter was modified or an item was removed, the next event is evaluated
        /// with the current filters and shared by the items that have an equal one now.
        /// </summary>
        [Test]
        public async Task GroupsFollowModifiedFiltersAndRemovedItemsAsync()
        {
            Subscription subscription = await CreateSubscriptionAsync().ConfigureAwait(false);
            MonitoredNode2 node = CreateMonitoredNode();
            EventMonitoredItem[] items =
            [
                AddItem(subscription, CreateFilter(1)),
                AddItem(subscription, CreateFilter(1)),
                AddItem(subscription, CreateFilter(1)),
                AddItem(subscription, CreateFilter(2))
            ];
            foreach (EventMonitoredItem item in items)
            {
                node.Add((IEventMonitoredItem)item);
            }

            await ReportEventAsync(node).ConfigureAwait(false);
            QueuedEvent[] published = [.. items.Select(item => Publish(item).Single())];
            Assert.That(SharesFields(published[0], published[1]), Is.True);
            Assert.That(SharesFields(published[1], published[2]), Is.True);
            Assert.That(SharesFields(published[2], published[3]), Is.False);

            // the third item moves to the group of the fourth.
            Modify(items[2], CreateFilter(2));
            await ReportEventAsync(node).ConfigureAwait(false);
            published = [.. items.Select(item => Publish(item).Single())];
            Assert.That(SharesFields(published[0], published[1]), Is.True);
            Assert.That(SharesFields(published[1], published[2]), Is.False);
            Assert.That(SharesFields(published[2], published[3]), Is.True);

            // the first item of the event leaves, the others keep their groups.
            node.Remove((IEventMonitoredItem)items[0]);
            // the filter of the fourth item rejects the event now.
            Modify(items[3], CreateFilter(-2));
            Modify(items[2], CreateFilter(1));
            await ReportEventAsync(node).ConfigureAwait(false);
            Assert.That(Publish(items[0]), Is.Empty);
            Assert.That(Publish(items[3]), Is.Empty);
            Assert.That(SharesFields(Publish(items[1]).Single(), Publish(items[2]).Single()), Is.True);
        }

        private static void Modify(EventMonitoredItem item, EventFilter filter)
        {
            Assert.That(
                ServiceResult.IsGood(item.ModifyAttributes(
                    DiagnosticsMasks.None, TimestampsToReturn.Both, item.ClientHandle, filter, filter, null, 0, 100, true)),
                Is.True);
        }

        private List<QueuedEvent> Publish(EventMonitoredItem item)
        {
            var events = new Queue<QueuedEvent>();
            using var context = new OperationContext(m_session, DiagnosticsMasks.None);
            item.Publish(context, events, 100);
            return [.. events];
        }

        private static bool SharesFields(QueuedEvent left, QueuedEvent right)
        {
            return left.EventFields.Span == right.EventFields.Span;
        }

        private async Task<Subscription> CreateSubscriptionAsync()
        {
            var manager = new SubscriptionManager(
                m_serverMock.Object,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() });
            m_serverMock.SetupGet(server => server.SubscriptionManager).Returns(manager);
            m_disposables.Add(manager);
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

        private MonitoredNode2 CreateMonitoredNode()
        {
            var nodeManager = new Mock<IAsyncNodeManager>();
            nodeManager
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
            var node = new MonitoredNode2(nodeManager.Object, m_serverMock.Object, new BaseObjectState(null)
            {
                NodeId = ObjectIds.Server,
                BrowseName = new QualifiedName(BrowseNames.Server),
                EventNotifier = EventNotifiers.SubscribeToEvents
            });
            m_disposables.Add(node);
            return node;
        }

        private async Task ReportEventAsync(MonitoredNode2 node)
        {
            ServerSystemContext context = m_serverMock.Object.DefaultSystemContext;
            var e = new BaseEventState(null);
            e.Initialize(context, null, EventSeverity.High, new LocalizedText("event"));
            await node.OnReportEventAsync(context, node.Node, e).ConfigureAwait(false);
            await node.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Creates a filter whose where clause compares with a literal made of
        /// <paramref name="index"/>. The hash code of <c>(k &lt;&lt; 32) | k</c> is the same
        /// for every k, so the <paramref name="colliding"/> filters have one hash code.
        /// </summary>
        private CountingEventFilter CreateFilter(int index, int selectClauses = 1, bool colliding = true)
        {
            long literal = colliding ? ((long)index << 32) | (uint)index : index;
            return new CountingEventFilter(() => Interlocked.Increment(ref m_comparisons))
            {
                SelectClauses = Enumerable.Range(0, selectClauses).Select(_ => Field(BrowseNames.EventId)).ToArray(),
                WhereClause = new ContentFilter
                {
                    Elements =
                    [
                        new ContentFilterElement
                        {
                            FilterOperator = FilterOperator.LessThanOrEqual,
                            FilterOperands =
                            [
                                new ExtensionObject(Field(BrowseNames.Severity)),
                                new ExtensionObject(new LiteralOperand { Value = Variant.From(literal) })
                            ]
                        }
                    ]
                }
            };
        }

        private static SimpleAttributeOperand Field(string browseName)
        {
            return new SimpleAttributeOperand
            {
                TypeDefinitionId = ObjectTypeIds.BaseEventType,
                BrowsePath = [new QualifiedName(browseName)],
                AttributeId = Attributes.Value
            };
        }

        private EventMonitoredItem AddItem(Subscription subscription, EventFilter filter)
        {
            uint id = ++m_nextItemId;
            EventMonitoredItem item = TestMonitoredItems.CreateEvent(
                m_serverMock.Object,
                new Mock<IAsyncNodeManager>().Object,
                null!,
                subscription.Id,
                id,
                new ReadValueId { NodeId = ObjectIds.Server, AttributeId = Attributes.EventNotifier },
                DiagnosticsMasks.None,
                TimestampsToReturn.Both,
                MonitoringMode.Reporting,
                id,
                filter,
                filter,
                null,
                0,
                100,
                true,
                0);
            item.SubscriptionCallback = subscription;
            m_disposables.Add(item);
            ((SubscriptionItemTable)typeof(Subscription)
                .GetField("m_items", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(subscription)!).Add(item);
            return item;
        }

        /// <summary>
        /// An event filter that counts how often it is compared by value.
        /// </summary>
        private sealed class CountingEventFilter : EventFilter
        {
            public CountingEventFilter(Action compared)
            {
                m_compared = compared;
            }

            public override bool IsEqual(IEncodeable? encodeable)
            {
                // the null checks of a filter end up here, too.
                if (encodeable is not null)
                {
                    m_compared();
                }
                return base.IsEqual(encodeable!);
            }

            private readonly Action m_compared;
        }
    }
}
