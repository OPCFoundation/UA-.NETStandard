using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The work for the triggering links of a subscription must not grow with
    /// the square of their number, and their number must be limited.
    /// </summary>
    [TestFixture]
    [Category("Subscription")]
    public class SubscriptionTriggeringTests
    {
        private const int kMaxTriggeringLinks = 262144;

        private Mock<IServerInternal> m_serverMock;
        private Mock<ISession> m_sessionMock;
        private OperationContext m_context;

        [SetUp]
        public void SetUp()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            m_serverMock = new Mock<IServerInternal>();
            m_sessionMock = new Mock<ISession>();

            m_serverMock.Setup(s => s.Telemetry).Returns(telemetry);
            m_serverMock.Setup(s => s.MonitoredItemQueueFactory)
                .Returns(new Mock<IMonitoredItemQueueFactory>().Object);
            m_serverMock.Setup(s => s.DiagnosticsWriteLock).Returns(new object());
            m_serverMock.Setup(s => s.ServerDiagnostics).Returns(new ServerDiagnosticsSummaryDataType());

            var namespaceUris = new NamespaceTable();
            m_serverMock.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            m_serverMock.Setup(s => s.ServerUris).Returns(new StringTable());
            m_serverMock.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            m_serverMock.Setup(s => s.Factory).Returns(new Mock<IEncodeableFactory>().Object);
            m_serverMock.Setup(s => s.DefaultSystemContext)
                .Returns(new ServerSystemContext(m_serverMock.Object));

            var configuration = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            var diagnosticsNodeManager = new DiagnosticsNodeManager(m_serverMock.Object, configuration);
            diagnosticsNodeManager.SetDiagnosticsEnabled(m_serverMock.Object.DefaultSystemContext, false);
            m_serverMock.Setup(s => s.DiagnosticsNodeManager).Returns(diagnosticsNodeManager);

            var mainNodeManagerFactoryMock = new Mock<IMainNodeManagerFactory>();
            mainNodeManagerFactoryMock.Setup(f => f.CreateConfigurationNodeManager())
                .Returns(new Mock<IConfigurationNodeManager>().Object);
            mainNodeManagerFactoryMock.Setup(f => f.CreateCoreNodeManager(It.IsAny<ushort>()))
                .Returns(new Mock<ICoreNodeManager>().Object);
            m_serverMock.Setup(s => s.MainNodeManagerFactory).Returns(mainNodeManagerFactoryMock.Object);

            var nodeManagerMock = new Mock<MasterNodeManager>(
                m_serverMock.Object,
                configuration,
                null,
                Array.Empty<INodeManager>());
            m_serverMock.Setup(s => s.NodeManager).Returns(nodeManagerMock.Object);

            m_sessionMock.Setup(s => s.Id).Returns(new NodeId(Guid.NewGuid()));
            m_sessionMock.Setup(s => s.DiagnosticsLock).Returns(new object());
            m_sessionMock.Setup(s => s.SessionDiagnostics).Returns(new SessionDiagnosticsDataType());

            m_context = new OperationContext(m_sessionMock.Object, DiagnosticsMasks.None);
        }

        [Test]
        public async Task DeletingItemsDoesNotScanEveryTriggeringLinkPerItemAsync()
        {
            const int triggers = 512;
            const int targets = 512;
            const int unlinked = 20000;

            using Subscription subscription = CreateSubscription();
            AddItems(subscription, 1, triggers + targets + unlinked);

            // the first items trigger the next ones.
            UInt32Collection targetIds = Ids(triggers + 1, targets);
            for (uint trigger = 1; trigger <= triggers; trigger++)
            {
                AssertAllGood(Link(subscription, trigger, targetIds));
            }

            var watch = Stopwatch.StartNew();
            DeleteMonitoredItemsResponse response = await subscription
                .DeleteMonitoredItemsAsync(m_context, Ids(triggers + targets + 1, unlinked))
                .ConfigureAwait(false);
            watch.Stop();

            AssertAllGood(response.Results);
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
            Assert.That(GetLinks(subscription).Values.Sum(l => l.Count), Is.EqualTo(triggers * targets));
        }

        [Test]
        public void SettingManyLinksOfOneItemDoesNotScanTheListPerLink()
        {
            const int targets = 100000;

            using Subscription subscription = CreateSubscription();
            AddItems(subscription, 1, targets + 1);
            UInt32Collection targetIds = Ids(2, targets);

            var watch = Stopwatch.StartNew();
            AssertAllGood(Link(subscription, 1, targetIds));
            AssertAllGood(Link(subscription, 1, targetIds));
            targetIds.Reverse();
            AssertAllGood(Unlink(subscription, 1, targetIds));
            watch.Stop();

            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(2)));
            Assert.That(GetLinks(subscription), Is.Empty);
        }

        [Test]
        public void TriggeringLinksAreLimitedPerSubscription()
        {
            const int targets = 512;
            const int triggers = kMaxTriggeringLinks / targets;

            using Subscription subscription = CreateSubscription();
            AddItems(subscription, 1, targets + triggers + 1);
            UInt32Collection targetIds = Ids(1, targets);

            for (uint ii = 0; ii < triggers; ii++)
            {
                AssertAllGood(Link(subscription, targets + 1 + ii, targetIds));
            }

            // the subscription holds the most links it accepts.
            uint last = targets + triggers + 1;
            StatusCodeCollection results = Link(subscription, last, Ids(1, 2));
            Assert.That(results, Is.All.EqualTo((StatusCode)StatusCodes.BadTooManyOperations));
            Assert.That(GetLinks(subscription).ContainsKey(last), Is.False);

            // a link that exists is not a new link.
            AssertAllGood(Link(subscription, targets + 1, Ids(1, 2)));

            // a link that was removed makes room for one.
            AssertAllGood(Unlink(subscription, targets + 1, Ids(1, 1)));
            results = Link(subscription, last, Ids(1, 2));
            Assert.That(results[0], Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(results[1], Is.EqualTo((StatusCode)StatusCodes.BadTooManyOperations));
        }

        [Test]
        public async Task DeletedItemsMakeRoomForNewLinksAsync()
        {
            const int targets = 512;
            const int triggers = kMaxTriggeringLinks / targets;

            using Subscription subscription = CreateSubscription();
            AddItems(subscription, 1, targets + triggers + 1);
            UInt32Collection targetIds = Ids(1, targets);

            for (uint ii = 0; ii < triggers; ii++)
            {
                AssertAllGood(Link(subscription, targets + 1 + ii, targetIds));
            }

            // deleting a target removes one link of every triggering item,
            // deleting a triggering item all the links it has left.
            uint last = targets + triggers + 1;
            await subscription.DeleteMonitoredItemsAsync(m_context, [1, targets + 1]).ConfigureAwait(false);

            int room = triggers + targets - 1;
            AddItems(subscription, last + 1, room);
            Assert.That(GetLinks(subscription).Values.Sum(l => l.Count), Is.EqualTo(kMaxTriggeringLinks - room));

            StatusCodeCollection results = Link(subscription, last, Ids(last, room + 1));
            Assert.That(results.Take(room), Is.All.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(results[room], Is.EqualTo((StatusCode)StatusCodes.BadTooManyOperations));
        }

        /// <summary>
        /// The results and the order of the links are the ones of the linear search.
        /// </summary>
        [Test]
        public void SetTriggeringResultsAndOrderAreUnchanged()
        {
            using Subscription subscription = CreateSubscription();
            AddItems(subscription, 1, 10);
            var plain = new Mock<IMonitoredItem>();
            plain.Setup(i => i.Id).Returns(20);
            AddItem(subscription, plain.Object);

            // an unknown item, an item that cannot be triggered and a link given twice.
            subscription.SetTriggering(
                m_context,
                1,
                [5, 99, 3, 20, 5, 4],
                [],
                out StatusCodeCollection addResults,
                out _,
                out StatusCodeCollection removeResults,
                out _);

            Assert.That(
                addResults.Select(r => r.Code),
                Is.EqualTo(new uint[]
                {
                    StatusCodes.Good,
                    StatusCodes.BadMonitoredItemIdInvalid,
                    StatusCodes.Good,
                    StatusCodes.BadNotSupported,
                    StatusCodes.Good,
                    StatusCodes.Good
                }));
            Assert.That(removeResults, Is.Empty);
            Assert.That(GetLinks(subscription)[1].Select(l => l.Id), Is.EqualTo(new uint[] { 5, 3, 4 }));

            // links are removed before links are added: 5 moves to the end.
            subscription.SetTriggering(
                m_context,
                1,
                [5, 6],
                [5, 7, 5, 99],
                out addResults,
                out _,
                out removeResults,
                out _);

            AssertAllGood(addResults);
            Assert.That(
                removeResults.Select(r => r.Code),
                Is.EqualTo(new uint[]
                {
                    StatusCodes.Good,
                    StatusCodes.BadMonitoredItemIdInvalid,
                    StatusCodes.BadMonitoredItemIdInvalid,
                    StatusCodes.BadMonitoredItemIdInvalid
                }));
            Assert.That(GetLinks(subscription)[1].Select(l => l.Id), Is.EqualTo(new uint[] { 3, 4, 5, 6 }));

            // the list of an item without links is dropped.
            AssertAllGood(Unlink(subscription, 1, [3, 4, 5, 6]));
            Assert.That(GetLinks(subscription), Is.Empty);

            Assert.That(
                () => Link(subscription, 99, [1]),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadMonitoredItemIdInvalid));
        }

        [Test]
        public async Task DeletingItemsRemovesTheirLinksAsync()
        {
            using Subscription subscription = CreateSubscription();
            AddItems(subscription, 1, 10);
            AssertAllGood(Link(subscription, 1, [3, 4, 5, 6]));
            AssertAllGood(Link(subscription, 2, [6, 5, 1]));
            AssertAllGood(Link(subscription, 7, [8]));

            // a target, a triggering item that is a target as well and an unknown item.
            DeleteMonitoredItemsResponse response = await subscription
                .DeleteMonitoredItemsAsync(m_context, [5, 1, 99, 8])
                .ConfigureAwait(false);

            Assert.That(
                response.Results.Select(r => r.Code),
                Is.EqualTo(new uint[]
                {
                    StatusCodes.Good,
                    StatusCodes.Good,
                    StatusCodes.BadMonitoredItemIdInvalid,
                    StatusCodes.Good
                }));

            Dictionary<uint, List<ITriggeredMonitoredItem>> links = GetLinks(subscription);
            Assert.That(links.ContainsKey(1), Is.False);
            Assert.That(links[2].Select(l => l.Id), Is.EqualTo(new uint[] { 6 }));
            Assert.That(links[7], Is.Empty);

            // the links that are left can be changed.
            AssertAllGood(Link(subscription, 2, [3]));
            AssertAllGood(Unlink(subscription, 2, [6]));
            Assert.That(links[2].Select(l => l.Id), Is.EqualTo(new uint[] { 3 }));
        }

        [Test]
        public async Task ListsGiveBackTheirMemoryWhenLinksAreRemovedAsync()
        {
            using Subscription subscription = CreateSubscription();
            AddItems(subscription, 1, 2002);
            AssertAllGood(Link(subscription, 1, Ids(3, 1000)));
            AssertAllGood(Link(subscription, 2, Ids(1003, 1000)));

            Dictionary<uint, List<ITriggeredMonitoredItem>> links = GetLinks(subscription);
            Assert.That(links[1].Capacity, Is.GreaterThanOrEqualTo(1000));

            // all links but one are removed with SetTriggering.
            AssertAllGood(Unlink(subscription, 1, Ids(4, 999)));
            Assert.That(links[1].Select(l => l.Id), Is.EqualTo(new uint[] { 3 }));
            Assert.That(links[1].Capacity, Is.LessThanOrEqualTo(16));

            // all targets of an item are deleted, the empty list stays.
            DeleteMonitoredItemsResponse response = await subscription
                .DeleteMonitoredItemsAsync(m_context, Ids(1003, 1000))
                .ConfigureAwait(false);
            AssertAllGood(response.Results);
            Assert.That(links[2], Is.Empty);
            Assert.That(links[2].Capacity, Is.LessThanOrEqualTo(16));

            // the lists are used as before.
            AssertAllGood(Link(subscription, 1, [4, 5]));
            AssertAllGood(Link(subscription, 2, [1, 3]));
            Assert.That(links[1].Select(l => l.Id), Is.EqualTo(new uint[] { 3, 4, 5 }));
            Assert.That(links[2].Select(l => l.Id), Is.EqualTo(new uint[] { 1, 3 }));
        }

        private Subscription CreateSubscription()
        {
            return new Subscription(
                m_serverMock.Object,
                m_sessionMock.Object,
                subscriptionId: 1,
                publishingInterval: 1000,
                maxLifetimeCount: 10,
                maxKeepAliveCount: 5,
                maxNotificationsPerPublish: 0,
                priority: 0,
                publishingEnabled: true,
                maxMessageCount: 10);
        }

        private StatusCodeCollection Link(Subscription subscription, uint trigger, UInt32Collection links)
        {
            subscription.SetTriggering(
                m_context,
                trigger,
                links,
                [],
                out StatusCodeCollection results,
                out _,
                out _,
                out _);
            Assert.That(results, Has.Count.EqualTo(links.Count));
            return results;
        }

        private StatusCodeCollection Unlink(Subscription subscription, uint trigger, UInt32Collection links)
        {
            subscription.SetTriggering(
                m_context,
                trigger,
                [],
                links,
                out _,
                out _,
                out StatusCodeCollection results,
                out _);
            Assert.That(results, Has.Count.EqualTo(links.Count));
            return results;
        }

        private static void AssertAllGood(StatusCodeCollection results)
        {
            Assert.That(results.FindIndex(StatusCode.IsNotGood), Is.EqualTo(-1));
        }

        private static UInt32Collection Ids(uint first, int count)
        {
            var ids = new UInt32Collection(count);
            for (uint ii = 0; ii < count; ii++)
            {
                ids.Add(first + ii);
            }
            return ids;
        }

        private static void AddItems(Subscription subscription, uint first, int count)
        {
            for (uint ii = 0; ii < count; ii++)
            {
                AddItem(subscription, new TestItem(first + ii));
            }
        }

        private static void AddItem(Subscription subscription, IMonitoredItem item)
        {
            var monitoredItems = (Dictionary<uint, LinkedListNode<IMonitoredItem>>)GetField(
                subscription,
                "m_monitoredItems");
            var itemsToCheck = (LinkedList<IMonitoredItem>)GetField(subscription, "m_itemsToCheck");
            monitoredItems.Add(item.Id, itemsToCheck.AddLast(item));
        }

        private static Dictionary<uint, List<ITriggeredMonitoredItem>> GetLinks(Subscription subscription)
        {
            return (Dictionary<uint, List<ITriggeredMonitoredItem>>)GetField(subscription, "m_itemsToTrigger");
        }

        private static object GetField(Subscription subscription, string name)
        {
            FieldInfo field = typeof(Subscription).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("Field " + name + " not found");
            return field.GetValue(subscription);
        }

        /// <summary>
        /// A monitored item that can be triggered and does nothing else.
        /// </summary>
        private sealed class TestItem : IMonitoredItem, ITriggeredMonitoredItem
        {
            public TestItem(uint id)
            {
                Id = id;
            }

            public uint Id { get; }
            public INodeManager NodeManager => null;
            public ISession Session => null;
            public IUserIdentity EffectiveIdentity => null;
            public uint SubscriptionId => 1;
            public bool IsDurable => false;
            public uint ClientHandle => Id;
            public ISubscription SubscriptionCallback { get; set; }
            public object ManagerHandle => null;
            public int MonitoredItemType => MonitoredItemTypeMask.DataChange;
            public bool IsReadyToPublish => false;
            public bool IsReadyToTrigger { get; set; }
            public bool IsResendData => false;
            public NodeId NodeId => null;
            public MonitoringMode MonitoringMode => MonitoringMode.Sampling;
            public double SamplingInterval => 1000;

            public bool SetTriggered()
            {
                return false;
            }

            public void SetupResendDataTrigger()
            {
            }

            public ServiceResult GetCreateResult(out MonitoredItemCreateResult result)
            {
                result = null;
                return ServiceResult.Good;
            }

            public ServiceResult GetModifyResult(out MonitoredItemModifyResult result)
            {
                result = null;
                return ServiceResult.Good;
            }

            public IStoredMonitoredItem ToStorableMonitoredItem()
            {
                return null;
            }

            public MonitoringMode SetMonitoringMode(MonitoringMode monitoringMode)
            {
                return MonitoringMode.Sampling;
            }

            public void Dispose()
            {
            }
        }
    }
}
