// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: the monitored items are disposed by the fixture.
#pragma warning disable CA2000

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The event consumer of a notifier evaluates an event once per group of event monitored
    /// items with an equal filter. Every item must still get exactly what evaluating the
    /// event for the item alone gives.
    /// </summary>
    [TestFixture]
    [Category("MonitoredItem")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class SharedEventEvaluationTests
    {
        private const string kMessageKey = "SharedEventEvaluationTests.Message";
        private const string kMessageEnglish = "Pump started";
        private const string kMessageGerman = "Pumpe gestartet";

        private static int s_eventCount;
        private ITelemetryContext m_telemetry = null!;
        private SystemContext m_systemContext = null!;
        private ResourceManager m_resourceManager = null!;
        private MonitoredItemQueueFactory m_queueFactory = null!;
        private IServerInternal m_server = null!;
        private List<IDisposable> m_disposables = null!;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_systemContext = new SystemContext(m_telemetry) { NamespaceUris = new NamespaceTable() };
            m_systemContext.NamespaceUris.Append(Ua.Namespaces.OpcUa);
            var typeTable = new TypeTable(m_systemContext.NamespaceUris);
            typeTable.AddSubtype(ObjectTypeIds.BaseObjectType, default);
            typeTable.AddSubtype(ObjectTypeIds.BaseEventType, ObjectTypeIds.BaseObjectType);
            m_systemContext.TypeTable = typeTable;

            m_resourceManager = new ResourceManager(new ApplicationConfiguration());
            m_resourceManager.Add(kMessageKey, "en-US", kMessageEnglish);
            m_resourceManager.Add(kMessageKey, "de-DE", kMessageGerman);
            m_queueFactory = new MonitoredItemQueueFactory(m_telemetry);
            m_disposables = [];

            var server = new Mock<IServerInternal>();
            server.Setup(s => s.Telemetry).Returns(m_telemetry);
            server.Setup(s => s.NamespaceUris).Returns(m_systemContext.NamespaceUris);
            server.Setup(s => s.TypeTree).Returns(typeTable);
            server.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            server.Setup(s => s.ResourceManager).Returns(m_resourceManager);
            server.Setup(s => s.MonitoredItemQueueFactory).Returns(m_queueFactory);
            server.Setup(s => s.Auditing).Returns(false);
            m_server = server.Object;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (IDisposable disposable in m_disposables)
            {
                disposable.Dispose();
            }
            m_queueFactory.Dispose();
            m_resourceManager.Dispose();
        }

        /// <summary>
        /// Items with different select clauses, different where clauses and different
        /// session locales on one notifier each get the fields an item evaluating the
        /// event alone gets.
        /// </summary>
        [Test]
        public async Task MixedFiltersOnOneNotifierGetWhatPerItemEvaluationGivesAsync(
            [Values(true, false)] bool serverNode,
            [Values(false, true)] bool splitEvents)
        {
            (Func<EventFilter> Filter, string[]? Locales)[] specs =
            [
                (() => CreateFilter(SelectA(), null), null),
                (() => CreateFilter(SelectA(), null), null),
                (() => CreateFilter(SelectB(), null), null),
                (() => CreateFilter(SelectA(), 500), null),
                (() => CreateFilter(SelectA(), 500), null),
                (() => CreateFilter(SelectA(), 950), null),
                (() => CreateFilter(SelectB(), 500), null),
                (() => CreateFilter(SelectA(), null), ["de-DE"]),
                (() => CreateFilter(SelectA(), null), ["de-DE"]),
                (() => CreateFilter(SelectA(), null), ["en-US"]),
                (() => CreateFilter(SelectB(), 500), ["de-DE"])
            ];

            MonitoredNode2 monitoredNode = CreateMonitoredNode(serverNode, splitEvents);
            var shared = new List<EventMonitoredItem>();
            var alone = new List<EventMonitoredItem>();
            for (int ii = 0; ii < specs.Length; ii++)
            {
                EventMonitoredItem item = CreateItem((uint)(ii + 1), specs[ii].Filter(), specs[ii].Locales);
                monitoredNode.Add((IEventMonitoredItem)item);
                shared.Add(item);
                alone.Add(CreateItem((uint)(ii + 1), specs[ii].Filter(), specs[ii].Locales));
            }

            foreach (EventSeverity severity in new[] { EventSeverity.High, EventSeverity.Low, EventSeverity.Max })
            {
                InstanceStateSnapshot snapshot = CreateEvent(severity);
                await monitoredNode.OnReportEventAsync(m_systemContext, monitoredNode.Node, snapshot)
                    .ConfigureAwait(false);
                foreach (EventMonitoredItem item in alone)
                {
                    item.QueueEvent(snapshot);
                }
            }
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            var published = new List<List<QueuedEvent>>();
            for (int ii = 0; ii < specs.Length; ii++)
            {
                List<QueuedEvent> expected = Publish(alone[ii]);
                List<QueuedEvent> actual = Publish(shared[ii]);
                published.Add(actual);
                Assert.That(actual, Has.Count.EqualTo(expected.Count), $"item {ii}");
                for (int jj = 0; jj < expected.Count; jj++)
                {
                    Assert.That(actual[jj].ClientHandle, Is.EqualTo(shared[ii].ClientHandle), $"item {ii}");
                    Assert.That(actual[jj].Handle, Is.SameAs(expected[jj].Handle), $"item {ii} event {jj}");
                    Assert.That(
                        actual[jj].EventFields.ToArray(),
                        Is.EqualTo(expected[jj].EventFields.ToArray()),
                        $"item {ii} event {jj}");
                }
            }

            // the where clauses and the locales took effect: severities 900, 100, 1000.
            Assert.That(published[0], Has.Count.EqualTo(3));
            Assert.That(published[3], Has.Count.EqualTo(2));
            Assert.That(published[5], Has.Count.EqualTo(1));
            Assert.That(published[6], Has.Count.EqualTo(2));
            Assert.That(Message(published[0][0]), Is.EqualTo(kMessageEnglish));
            Assert.That(Message(published[7][0]), Is.EqualTo(kMessageGerman));
            Assert.That(Message(published[9][0]), Is.EqualTo(kMessageEnglish));
        }

        /// <summary>
        /// Items with equal filters read the select clauses and the operands of the where
        /// clause of an event once, however many items there are.
        /// </summary>
        [Test]
        public async Task ItemsWithEqualFiltersEvaluateTheEventOnceAsync(
            [Values(true, false)] bool serverNode,
            [Values(false, true)] bool splitEvents)
        {
            int oneItem = await CountReadsAsync(serverNode, splitEvents, 1).ConfigureAwait(false);
            int manyItems = await CountReadsAsync(serverNode, splitEvents, 20).ConfigureAwait(false);

            Assert.That(oneItem, Is.GreaterThan(SelectA().Length));
            Assert.That(manyItems, Is.EqualTo(oneItem));
        }

        /// <summary>
        /// Interface-only event providers receive each event and evaluate their own fields.
        /// </summary>
        [Test]
        public async Task InterfaceEventProvidersSeeEveryEventAsync()
        {
            MonitoredNode2 monitoredNode = CreateMonitoredNode(true);
            var providers = new List<Mock<IEventMonitoredItem>>();
            var providerItems = new List<EventMonitoredItem>();
            for (uint ii = 1; ii <= 3; ii++)
            {
                EventMonitoredItem item = CreateItem(ii, CreateFilter(SelectA(), 500), null);
                var provider = new Mock<IEventMonitoredItem>();
                provider.SetupGet(value => value.Id).Returns(ii);
                provider.Setup(value => value.QueueEvent(It.IsAny<IFilterTarget>()))
                    .Callback<IFilterTarget>(item.QueueEvent);
                monitoredNode.Add(provider.Object);
                providers.Add(provider);
                providerItems.Add(item);
            }
            EventMonitoredItem plain = CreateItem(4, CreateFilter(SelectA(), 500), null);
            monitoredNode.Add((IEventMonitoredItem)plain);
            EventMonitoredItem alone = CreateItem(5, CreateFilter(SelectA(), 500), null);

            for (int ii = 0; ii < 2; ii++)
            {
                InstanceStateSnapshot snapshot = CreateEvent(EventSeverity.High);
                await monitoredNode.OnReportEventAsync(m_systemContext, monitoredNode.Node, snapshot)
                    .ConfigureAwait(false);
                alone.QueueEvent(snapshot);
            }
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            List<QueuedEvent> expected = Publish(alone);
            Assert.That(expected, Has.Count.EqualTo(2));
            foreach (EventMonitoredItem item in providerItems.Append(plain))
            {
                List<QueuedEvent> actual = Publish(item);
                Assert.That(actual, Has.Count.EqualTo(2));
                for (int jj = 0; jj < expected.Count; jj++)
                {
                    Assert.That(
                        actual[jj].EventFields.ToArray(),
                        Is.EqualTo(expected[jj].EventFields.ToArray()));
                }
            }
            foreach (Mock<IEventMonitoredItem> provider in providers)
            {
                provider.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(2));
            }
        }

        /// <summary>
        /// Event consumers carry admission through authorization without installing an ambient source.
        /// </summary>
        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(false, false, true)]
        public async Task EventDeliveryKeepsItsAdmissionWithoutAmbientSourceAsync(
            bool serverNode,
            bool rebind,
            bool retryAuthorization)
        {
            MonitoredNode2 monitored = CreateMonitoredNode(serverNode);
            EventMonitoredItem item = CreateCountedItem(
                1, CreateFilter(SelectA(), null), monitored.NodeManager, monitored.Node.NodeId);
            m_disposables.Add(item);
            using MasterNodeManager master = CreateMaster([monitored.NodeManager]);
            bool ambientDuringAuthorization = false;
            int authorizationCalls = 0;
            NodeManagerGeneration? retired = null;
            Mock.Get(monitored.NodeManager).Setup(manager => manager.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                .Returns((IEventMonitoredItem _, IFilterTarget _, CancellationToken _) =>
                {
                    authorizationCalls++;
                    ambientDuringAuthorization |= NodeManager.DeterministicServerMock.HasImplicitEventSource(
                        m_server, monitored.NodeManager);
                    // Authorization may retry when parallel tests change the address space.
                    if (authorizationCalls == 1)
                    {
                        NodeManagerGeneration generation = master.Generations.GetOrCreate(monitored.NodeManager);
                        // Published before Retire, whose interlocked transition makes it visible to disposal.
                        Volatile.Write(ref retired, generation);
                        generation.Gate.Retire();
                        if (rebind)
                        {
                            NodeManagerGeneration replacement = master.Generations.CreateReplacement(
                                generation, new Mock<IAsyncNodeManager>().Object);
                            ((IMonitoredItemGenerationBinding)item).BindSource(
                                replacement.NodeManager, new NodeHandle());
                        }
                        if (retryAuthorization)
                        {
                            NodeState.InvalidateAddressSpaceVersion();
                        }
                    }
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });
            monitored.Add((IEventMonitoredItem)item);

            await monitored.OnReportEventAsync(m_systemContext, monitored.Node, CreateEvent(EventSeverity.High))
                .ConfigureAwait(false);
            await monitored.DisposeAsync().ConfigureAwait(false);
            // When the consumer retired the generation before disposal started, DisposeAsync transfers
            // disposal to the retiring generation and returns while the consumer still holds the event's
            // admission; that admission is released only after delivery, so wait for the gate to drain.
            if (Volatile.Read(ref retired) is { } retiredGeneration)
            {
                await retiredGeneration.Gate.WaitForDrainAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }

            Assert.Multiple(() =>
            {
                Assert.That(ambientDuringAuthorization, Is.False);
                Assert.That(authorizationCalls, Is.GreaterThanOrEqualTo(retryAuthorization ? 2 : 1));
                Assert.That(Publish(item), Has.Count.EqualTo(rebind ? 0 : 1));
                Assert.That(master.Generations.GetOrCreate(monitored.NodeManager).Gate.ActiveCount, Is.Zero);
            });
        }

        /// <summary>
        /// A root report admitted before retirement reaches the actual Server notifier consumer afterward.
        /// </summary>
        [Test]
        public async Task RootEventAdmittedBeforeRetirementReachesServerConsumerAsync()
        {
            await using var source = new TestableAsyncCustomNodeManager(
                m_server,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                false,
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                "urn:tests:root-event-source");
            MonitoredNode2 monitored = CreateMonitoredNode(true);
            using MasterNodeManager master = CreateMaster([source, monitored.NodeManager]);
            var item = CreateCountedItem(1, CreateFilter(SelectA(), null), monitored.NodeManager);
            m_disposables.Add(item);
            monitored.Add((IEventMonitoredItem)item);
            var root = new BaseObjectState(null)
            {
                NodeId = new NodeId("root-event-source", source.NamespaceIndex),
                EventNotifier = EventNotifiers.SubscribeToEvents
            };
            await source.AddRootNotifierPublicAsync(root).ConfigureAwait(false);
            NodeManagerGeneration generation = master.Generations.GetOrCreate(source);
            var authorizing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAuthorization = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Mock.Get(monitored.NodeManager).Setup(manager => manager.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                .Returns(async (IEventMonitoredItem _, IFilterTarget _, CancellationToken cancellationToken) =>
                {
                    authorizing.TrySetResult(true);
                    await releaseAuthorization.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return ServiceResult.Good;
                });
            bool ambient = false;
            Mock.Get(m_server).Setup(server => server.ReportEventAsync(
                    It.IsAny<ISystemContext>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                .Returns(async (ISystemContext context, IFilterTarget target, CancellationToken cancellationToken) =>
                {
                    ambient = NodeManager.DeterministicServerMock.HasImplicitEventSource(m_server, source);
                    generation.Gate.Retire();
                    await monitored.OnReportEventAsync(context, monitored.Node, target, cancellationToken)
                        .ConfigureAwait(false);
                });

            try
            {
                await root.ReportEventAsync(source.SystemContext, CreateEvent(EventSeverity.High)).ConfigureAwait(false);
                await authorizing.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(generation.Gate.ActiveCount, Is.EqualTo(1),
                    "After the root report returns, its queued Server delivery must still own the original source.");
                Assert.That(generation.Gate.WaitForDrainAsync().IsCompleted, Is.False);
            }
            finally
            {
                releaseAuthorization.TrySetResult(true);
                await monitored.DisposeAsync().ConfigureAwait(false);
            }

            Assert.Multiple(() =>
            {
                Assert.That(ambient, Is.False);
                Assert.That(item.ItemsInQueue, Is.EqualTo(1));
                Assert.That(Publish(item), Has.Count.EqualTo(1));
                Assert.That(generation.Gate.ActiveCount, Is.Zero);
            });
        }

        /// <summary>
        /// Refresh callbacks can finish admitted events after retirement but cannot reuse an expired target.
        /// </summary>
        [Test]
        public async Task RefreshTargetsCarryRevocableSourceAdmissionsWithoutAmbientStateAsync(
            [Values] bool retire,
            [Values(0, 1, 2)] int completion)
        {
            var source = new Mock<IAsyncNodeManager>();
            MonitoredNode2 monitored = CreateMonitoredNode(true);
            var item = CreateCountedItem(1, CreateFilter(SelectA(), 500), monitored.NodeManager);
            m_disposables.Add(item);
            using MasterNodeManager master = CreateMaster([source.Object, monitored.NodeManager]);
            BindAllEvents(master, item, source.Object, monitored.NodeManager);
            NodeManagerGeneration generation = master.Generations.GetOrCreate(source.Object);
            IEventMonitoredItem? escaped = null;
            bool ambient = false;
            source.EventCalls().Setup(manager => manager.ConditionRefreshAsync(
                    It.IsAny<OperationContext>(), It.IsAny<IList<IEventMonitoredItem>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (OperationContext _, IList<IEventMonitoredItem> items, CancellationToken _) =>
                {
                    escaped = items.Single(target => target.Id == item.Id);
                    ambient = NodeManager.DeterministicServerMock.HasImplicitEventSource(m_server, source.Object);
                    if (retire)
                    {
                        generation.Gate.Retire();
                    }
                    escaped.QueueEvent(CreateEvent(EventSeverity.High));
                    await Task.Yield();
                    escaped.QueueEvent(CreateEvent(EventSeverity.Low), bypassFilter: false);
                    escaped.QueueEvent(CreateEvent(EventSeverity.Low), bypassFilter: true);
                    if (completion == 1)
                    {
                        throw new InvalidOperationException("refresh callback failed");
                    }
                    if (completion == 2)
                    {
                        throw new OperationCanceledException("refresh callback canceled");
                    }
                    return ServiceResult.Good;
                });
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.Call, RequestLifetime.None);

            await master.ConditionRefreshAsync(context, [item]).ConfigureAwait(false);
            escaped!.QueueEvent(CreateEvent(EventSeverity.High));

            Assert.Multiple(() =>
            {
                Assert.That(ambient, Is.False);
                Assert.That(Publish(item), Has.Count.EqualTo(2));
                Assert.That(escaped.Id, Is.EqualTo(item.Id));
                Assert.That(escaped.ManagerHandle, Is.SameAs(item.ManagerHandle));
                Assert.That(escaped.NodeManager, Is.SameAs(item.NodeManager));
                Assert.That(generation.Gate.ActiveCount, Is.Zero);
            });
        }

        /// <summary>
        /// A completed refresh cannot borrow the admission retained for a later manager's callback.
        /// </summary>
        [Test]
        public async Task RefreshTargetExpiresBeforeNextManagerCallbackAsync()
        {
            var source = new Mock<IAsyncNodeManager>();
            MonitoredNode2 monitored = CreateMonitoredNode(true);
            var item = CreateCountedItem(1, CreateFilter(SelectA(), null), monitored.NodeManager);
            m_disposables.Add(item);
            using MasterNodeManager master = CreateMaster([source.Object, monitored.NodeManager]);
            BindAllEvents(master, item, source.Object, monitored.NodeManager);
            NodeManagerGeneration generation = master.Generations.GetOrCreate(source.Object);
            IEventMonitoredItem? escaped = null;
            source.EventCalls().Setup(manager => manager.ConditionRefreshAsync(
                    It.IsAny<OperationContext>(), It.IsAny<IList<IEventMonitoredItem>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, IList<IEventMonitoredItem> items, CancellationToken _) =>
                {
                    escaped = items.Single(target => target.Id == item.Id);
                    escaped.QueueEvent(CreateEvent(EventSeverity.High));
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });
            bool nextCallbackRan = false;
            Mock.Get(monitored.NodeManager).EventCalls().Setup(manager => manager.ConditionRefreshAsync(
                    It.IsAny<OperationContext>(), It.IsAny<IList<IEventMonitoredItem>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, IList<IEventMonitoredItem> items, CancellationToken _) =>
                {
                    nextCallbackRan = true;
                    Assert.That(generation.Gate.ActiveCount, Is.Zero);
                    escaped!.QueueEvent(CreateEvent(EventSeverity.High));
                    items.Single(target => target.Id == item.Id).QueueEvent(CreateEvent(EventSeverity.High));
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.Call, RequestLifetime.None);

            await master.ConditionRefreshAsync(context, [item]).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(nextCallbackRan, Is.True);
                Assert.That(Publish(item), Has.Count.EqualTo(2));
                Assert.That(generation.Gate.ActiveCount, Is.Zero);
            });
        }

        /// <summary>
        /// The refresh of an ordinary notifier reaches only its owner, including interface-only provider items.
        /// </summary>
        [Test]
        public async Task RefreshOfOrdinaryNotifierReachesOnlyItsOwnerAsync([Values] bool provider, [Values] bool retire)
        {
            var owner = new Mock<IAsyncNodeManager>();
            var foreign = new Mock<IAsyncNodeManager>();
            using MasterNodeManager master = CreateMaster([owner.Object, foreign.Object]);
            IEventMonitoredItem item;
            EventMonitoredItem? concrete = null;
            Mock<IEventMonitoredItem>? external = null;
            if (provider)
            {
                external = new Mock<IEventMonitoredItem>();
                external.SetupGet(target => target.NodeManager).Returns(owner.Object);
                external.SetupGet(target => target.Id).Returns(1);
                item = external.Object;
            }
            else
            {
                concrete = CreateCountedItem(1, CreateFilter(SelectA(), null), owner.Object, new NodeId("ordinary", 1));
                m_disposables.Add(concrete);
                item = concrete;
            }
            int callbacks = 0;
            foreach (Mock<IAsyncNodeManager> manager in new[] { owner, foreign })
            {
                manager.EventCalls().Setup(value => value.ConditionRefreshAsync(
                        It.IsAny<OperationContext>(), It.IsAny<IList<IEventMonitoredItem>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, IList<IEventMonitoredItem> items, CancellationToken _) =>
                    {
                        callbacks++;
                        if (retire)
                        {
                            master.Generations.GetOrCreate(manager.Object).Gate.Retire();
                        }
                        items.Single(target => target.Id == item.Id).QueueEvent(CreateEvent(EventSeverity.High));
                        items.Single(target => target.Id == item.Id).QueueEvent(
                            CreateEvent(EventSeverity.Low), bypassFilter: true);
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    });
            }
            using var context = new OperationContext(
                new RequestHeader(), null, RequestType.Call, RequestLifetime.None);

            await master.ConditionRefreshAsync(context, [item]).ConfigureAwait(false);

            Assert.That(callbacks, Is.EqualTo(1), "Only the owner of the notifier is asked to refresh.");
            if (external is not null)
            {
                external.Verify(target => target.QueueEvent(It.IsAny<IFilterTarget>()), Times.Once);
                external.Verify(target => target.QueueEvent(It.IsAny<IFilterTarget>(), true), Times.Once);
            }
            else
            {
                Assert.That(concrete!.ItemsInQueue, Is.EqualTo(2));
                Assert.That(Publish(concrete), Has.Count.EqualTo(2));
            }
            Assert.That(master.Generations.GetOrCreate(owner.Object).Gate.ActiveCount, Is.Zero);
            Assert.That(master.Generations.GetOrCreate(foreign.Object).Gate.ActiveCount, Is.Zero);
        }

        /// <summary>
        /// Refresh targets reject events after their captured authorization or owning session changes.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task RefreshTargetRejectsChangedAuthorizationAsync(bool transfer)
        {
            MonitoredNode2 monitored = CreateMonitoredNode(true);
            var item = CreateCountedItem(1, CreateFilter(SelectA(), null), monitored.NodeManager);
            m_disposables.Add(item);
            Opc.Ua.Server.Session session = TestSessions.Create(m_server, new UserIdentity());
            var subscription = new Mock<ISubscription>();
            ISession currentSession = session;
            subscription.SetupGet(value => value.Session).Returns(() => currentSession);
            item.SubscriptionCallback = subscription.Object;
            using MasterNodeManager master = CreateMaster([monitored.NodeManager]);
            BindAllEvents(master, item, monitored.NodeManager);
            bool attempted = false;
            Mock.Get(monitored.NodeManager).EventCalls().Setup(manager => manager.ConditionRefreshAsync(
                    It.IsAny<OperationContext>(), It.IsAny<IList<IEventMonitoredItem>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((OperationContext _, IList<IEventMonitoredItem> items, CancellationToken _) =>
                {
                    IEventMonitoredItem target = items.Single();
                    target.QueueEvent(CreateEvent(EventSeverity.High));
                    if (transfer)
                    {
                        currentSession = TestSessions.Create(m_server, new UserIdentity(), sessionId: new NodeId(2));
                    }
                    else
                    {
                        session.MarkIdentityStale();
                    }
                    target.QueueEvent(CreateEvent(EventSeverity.High));
                    attempted = true;
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                });
            using var context = new OperationContext(session, DiagnosticsMasks.All);

            await master.ConditionRefreshAsync(context, [item]).ConfigureAwait(false);

            // back on its own session; an invalidated identity also discards what it queued before.
            currentSession = session;
            Assert.Multiple(() =>
            {
                Assert.That(attempted, Is.True);
                Assert.That(item.ItemsInQueue, Is.EqualTo(1));
                Assert.That(Publish(item), Has.Count.EqualTo(transfer ? 1 : 0));
                Assert.That(master.Generations.GetOrCreate(monitored.NodeManager).Gate.ActiveCount, Is.Zero);
            });
        }

        /// <summary>
        /// An item whose session changes its locales gets the new translation from the next
        /// event on, although the items it shared the evaluation with keep theirs.
        /// </summary>
        [Test]
        public async Task SessionLocaleChangeTakesEffectForTheNextEventAsync()
        {
            MonitoredNode2 monitoredNode = CreateMonitoredNode(true);
            string[] locales = ["de-DE"];
            EventMonitoredItem changing = CreateItemWithLocales(1, CreateFilter(SelectA(), null), () => locales);
            EventMonitoredItem staying = CreateItem(2, CreateFilter(SelectA(), null), ["de-DE"]);
            monitoredNode.Add(changing);
            monitoredNode.Add(staying);

            await monitoredNode.OnReportEventAsync(
                m_systemContext, monitoredNode.Node, CreateEvent(EventSeverity.High)).ConfigureAwait(false);
            await monitoredNode.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(((Session)changing.Session!).UpdateLocaleIds(["en-US"]), Is.True);
            await monitoredNode.OnReportEventAsync(
                m_systemContext, monitoredNode.Node, CreateEvent(EventSeverity.High)).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            Assert.That(
                Publish(changing).Select(fields => Message(fields)),
                Is.EqualTo(new[] { kMessageGerman, kMessageEnglish }));
            Assert.That(
                Publish(staying).Select(fields => Message(fields)),
                Is.EqualTo(new[] { kMessageGerman, kMessageGerman }));
        }

        private async Task<int> CountReadsAsync(bool serverNode, bool splitEvents, int itemCount)
        {
            MonitoredNode2 monitoredNode = CreateMonitoredNode(serverNode, splitEvents);
            var items = new List<MonitoredItem>();
            for (int ii = 0; ii < itemCount; ii++)
            {
                MonitoredItem item = CreateItem((uint)(ii + 1), CreateFilter(SelectA(), 500), null);
                monitoredNode.Add((IEventMonitoredItem)item);
                items.Add(item);
            }

            var target = new CountingFilterTarget(CreateEvent(EventSeverity.High));
            await monitoredNode.OnReportEventAsync(m_systemContext, monitoredNode.Node, target)
                .ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            // the node forgets its items when it is disposed, so check the items created here.
            foreach (MonitoredItem item in items)
            {
                Assert.That(Publish(item), Has.Count.EqualTo(1), $"item {item.Id}");
            }
            return target.Reads;
        }

        /// <summary>
        /// The keys of items with equal filters settle on one representative during the first
        /// event, so later events group them by reference instead of comparing the filters.
        /// </summary>
        [Test]
        public async Task EqualFilterKeysCompareByReferenceAfterTheFirstEventAsync()
        {
            MonitoredNode2 monitoredNode = CreateMonitoredNode(true);
            var items = new List<MonitoredItem>();
            for (uint ii = 1; ii <= 4; ii++)
            {
                MonitoredItem item = CreateItem(ii, CreateFilter(SelectA(), 500), null);
                monitoredNode.Add((IEventMonitoredItem)item);
                items.Add(item);
            }

            var representatives = new List<EventMonitoredItem.SharedEventFilterKey>();
            for (int ii = 0; ii < 3; ii++)
            {
                await monitoredNode.OnReportEventAsync(
                    m_systemContext, monitoredNode.Node, CreateEvent(EventSeverity.High)).ConfigureAwait(false);
                await monitoredNode.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);

                EventMonitoredItem.SharedEventFilterKey[] keys =
                    [.. items.Select(item => item.AsEvent().GetSharedEventFilterKey()!)];
                for (int jj = 1; jj < keys.Length; jj++)
                {
                    Assert.That(keys[jj].Filter, Is.Not.SameAs(keys[0].Filter), "equal, not shared filters");
                }
                Assert.That(
                    keys.Select(key => key.Representative).Distinct().Count(),
                    Is.EqualTo(1),
                    $"event {ii}");
                representatives.Add(keys[0].Representative);
            }
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            Assert.That(representatives.Distinct().Count(), Is.EqualTo(1), "stable across events");
            foreach (MonitoredItem item in items)
            {
                Assert.That(Publish(item), Has.Count.EqualTo(3), $"item {item.Id}");
            }
        }

        /// <summary>
        /// Keys are equal only for equal filters and equal locales in the same order.
        /// </summary>
        [Test]
        public void KeysCompareFiltersAndLocalesByValue()
        {
            var key = new EventMonitoredItem.SharedEventFilterKey(CreateFilter(SelectA(), 500), ["de-DE", "en-US"]);

            var equal = new EventMonitoredItem.SharedEventFilterKey(CreateFilter(SelectA(), 500), ["de-DE", "en-US"]);
            Assert.That(key, Is.EqualTo(equal));
            Assert.That(key.GetHashCode(), Is.EqualTo(equal.GetHashCode()));

            EventMonitoredItem.SharedEventFilterKey[] different =
            [
                new(CreateFilter(SelectA(), 500), null),
                new(CreateFilter(SelectA(), 500), []),
                new(CreateFilter(SelectA(), 500), ["de-DE"]),
                new(CreateFilter(SelectA(), 500), ["en-US", "de-DE"]),
                new(CreateFilter(SelectA(), 600), ["de-DE", "en-US"]),
                new(CreateFilter(SelectB(), 500), ["de-DE", "en-US"])
            ];
            foreach (EventMonitoredItem.SharedEventFilterKey other in different)
            {
                Assert.That(key, Is.Not.EqualTo(other));
                Assert.That(other, Is.Not.EqualTo(key));
            }

            var noLocales = new EventMonitoredItem.SharedEventFilterKey(CreateFilter(SelectA(), 500), null);
            Assert.That(noLocales, Is.EqualTo(different[0]));
        }

        /// <summary>
        /// An item that no longer matches the key the event was grouped by (its filter or its
        /// session's locales changed) ignores the shared evaluation and evaluates the event
        /// itself.
        /// </summary>
        [Test]
        public void ItemThatNoLongerMatchesTheGroupEvaluatesTheEventItself()
        {
            var other = CreateItem(1, CreateFilter(SelectB(), null), null);
            MonitoredItem item = CreateItem(2, CreateFilter(SelectA(), null), null);
            var alone = CreateItem(3, CreateFilter(SelectA(), null), null);
            EventMonitoredItem.SharedEventFilterKey otherKey = other.AsEvent().GetSharedEventFilterKey()!;
            var evaluation = new EventMonitoredItem.SharedEventEvaluation();
            InstanceStateSnapshot snapshot = CreateEvent(EventSeverity.High);

            // the evaluation now holds the fields of the other item's select clauses.
            other.AsEvent().QueueSharedEvent(snapshot, otherKey, evaluation);
            item.AsEvent().QueueSharedEvent(snapshot, otherKey, evaluation);
            alone.AsEvent().QueueEvent(snapshot);

            List<QueuedEvent> expected = Publish(alone);
            List<QueuedEvent> actual = Publish(item);
            Assert.That(actual, Has.Count.EqualTo(1));
            Assert.That(actual[0].EventFields.ToArray(), Is.EqualTo(expected[0].EventFields.ToArray()));
            Assert.That(actual[0].EventFields.Count, Is.EqualTo(SelectA().Length));
            Assert.That(Publish(other)[0].EventFields.Count, Is.EqualTo(SelectB().Length));
        }

        /// <summary>
        /// Looking up keys in a dictionary in any order makes the looked-up keys adopt the
        /// representative of the key the dictionary holds.
        /// </summary>
        [Test]
        public void LookedUpKeysAdoptTheRepresentativeOfTheHeldKey()
        {
            EventMonitoredItem.SharedEventFilterKey[] keys =
            [
                new(CreateFilter(SelectA(), 500), null),
                new(CreateFilter(SelectA(), 500), null),
                new(CreateFilter(SelectA(), 500), null)
            ];

            foreach (int[] order in new[] { new[] { 0, 1, 2 }, new[] { 2, 0, 1 }, new[] { 1, 2, 0 } })
            {
                var groups = new Dictionary<EventMonitoredItem.SharedEventFilterKey, int>();
                foreach (int index in order)
                {
                    if (!groups.TryGetValue(keys[index], out int count))
                    {
                        count = 0;
                    }
                    groups[keys[index]] = count + 1;
                }

                Assert.That(groups, Has.Count.EqualTo(1));
                Assert.That(groups.Values.Single(), Is.EqualTo(3));
                Assert.That(keys.Select(key => key.Representative).Distinct().Count(), Is.EqualTo(1));
            }
            Assert.That(keys[0].Representative, Is.SameAs(keys[0]), "the first held key stays its own");
        }

        private static string? Message(QueuedEvent fields)
        {
            // Message is the third select clause of SelectA and SelectB.
            return fields.EventFields[2].TryGetValue(out LocalizedText text) ? text.Text : null;
        }

        private static List<QueuedEvent> Publish(MonitoredItem item)
        {
            var notifications = new Queue<QueuedEvent>();
            _ = item.AsEvent().Publish(new OperationContext(item), notifications, 100);
            return [.. notifications];
        }

        private static List<QueuedEvent> Publish(MonitoredItem item, DiagnosticsMasks diagnosticsMask)
        {
            var notifications = new Queue<QueuedEvent>();
            using var context = new OperationContext(
                new RequestHeader { ReturnDiagnostics = (uint)diagnosticsMask },
                null,
                RequestType.Publish,
                RequestLifetime.None);
            _ = item.AsEvent().Publish(context, notifications, 100);
            return [.. notifications];
        }

        /// <summary>
        /// Publishing rewrites a StatusResult field with the diagnostics mask and string table
        /// of the publishing session, so items of a group must not share those fields: the
        /// notification of one item must not change when another item publishes.
        /// </summary>
        [Test]
        public async Task StatusResultFieldsStayPerItemWhenItemsShareTheEvaluationAsync()
        {
            SimpleAttributeOperand[] selectClauses = [.. SelectA(), Field("Result")];
            MonitoredNode2 monitoredNode = CreateMonitoredNode(true);
            MonitoredItem first = CreateItem(1, CreateFilter(selectClauses, null), null);
            MonitoredItem second = CreateItem(2, CreateFilter([.. SelectA(), Field("Result")], null), null);
            monitoredNode.Add((IEventMonitoredItem)first);
            monitoredNode.Add((IEventMonitoredItem)second);

            BaseEventState e = CreateEventState(EventSeverity.High);
            var result = new PropertyState(e)
            {
                NodeId = new NodeId("Result", 1),
                BrowseName = QualifiedName.From("Result"),
                DisplayName = new LocalizedText("Result"),
                TypeDefinitionId = VariableTypeIds.PropertyType,
                DataType = DataTypeIds.StatusResult,
                ValueRank = ValueRanks.Scalar,
                WrappedValue = Variant.FromStructure(new StatusResult(new ServiceResult(
                    StatusCodes.BadUserAccessDenied,
                    new LocalizedText("en-US", "The pump refused the command."))))
            };
            e.AddChild(result);

            // a NodeState is cloned by the notifier and read through the event node.
            await monitoredNode.OnReportEventAsync(m_systemContext, monitoredNode.Node, e).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            StatusResult firstResult = ResultOf(Publish(first, DiagnosticsMasks.All).Single(), selectClauses.Length - 1);
            DiagnosticInfo? firstDiagnostics = firstResult.DiagnosticInfo;
            Assert.That(firstDiagnostics, Is.Not.Null);

            StatusResult secondResult = ResultOf(Publish(second, DiagnosticsMasks.None).Single(), selectClauses.Length - 1);
            Assert.That(secondResult, Is.Not.SameAs(firstResult));
            Assert.That(firstResult.DiagnosticInfo, Is.SameAs(firstDiagnostics), "the first notification is unchanged");
        }

        /// <summary>
        /// Items with equal filters that receive a sealed snapshot through a real event
        /// manager share one admission stamp, whether the items are queued on one thread or
        /// in ranges on several threads; items whose fields are copied per item (StatusResult
        /// fields) get a stamp of their own.
        /// </summary>
        [Test]
        public async Task ItemsWithEqualFiltersShareTheAdmissionStampOfASealedSnapshotAsync(
            [Values(false, true)] bool splitEvents)
        {
            using var events = new EventManager(m_server, 100, 100);
            Mock.Get(m_server).SetupGet(value => value.EventManager).Returns(events);
            MonitoredNode2 monitoredNode = CreateMonitoredNode(true, splitEvents);
            var plain = new List<MonitoredItem>();
            var withResult = new List<MonitoredItem>();
            for (uint ii = 1; ii <= 4; ii++)
            {
                MonitoredItem item = CreateItem(ii, CreateFilter(SelectA(), null), null);
                monitoredNode.Add((IEventMonitoredItem)item);
                plain.Add(item);
                MonitoredItem copied = CreateItem(ii + 10, CreateFilter([.. SelectA(), Field("Result")], null), null);
                monitoredNode.Add((IEventMonitoredItem)copied);
                withResult.Add(copied);
            }

            BaseEventState e = CreateEventState(EventSeverity.High);
            e.AddChild(new PropertyState(e)
            {
                NodeId = new NodeId("Result", 1),
                BrowseName = QualifiedName.From("Result"),
                DisplayName = new LocalizedText("Result"),
                TypeDefinitionId = VariableTypeIds.PropertyType,
                DataType = DataTypeIds.StatusResult,
                ValueRank = ValueRanks.Scalar,
                WrappedValue = Variant.FromStructure(new StatusResult(new ServiceResult(StatusCodes.BadUserAccessDenied)))
            });

            // a NodeState is cloned by the notifier, and the clone is sealed with the identity of the event.
            await monitoredNode.OnReportEventAsync(m_systemContext, monitoredNode.Node, e).ConfigureAwait(false);
            await monitoredNode.DisposeAsync().ConfigureAwait(false);

            List<QueuedEvent> shared = [.. plain.Select(item => Publish(item).Single())];
            object? stamp = shared[0].AdmissionStamp;
            Assert.That(stamp, Is.Not.Null);
            Assert.That(shared.Select(fields => fields.AdmissionStamp), Is.All.SameAs(stamp));

            List<QueuedEvent> copies = [.. withResult.Select(item => Publish(item).Single())];
            for (int ii = 0; ii < copies.Count; ii++)
            {
                Assert.That(copies[ii].AdmissionStamp, Is.Not.Null.And.Not.SameAs(stamp));
                for (int jj = 0; jj < ii; jj++)
                {
                    Assert.That(
                        copies[ii].AdmissionStamp,
                        Is.Not.SameAs(copies[jj].AdmissionStamp),
                        "every copy has a stamp of its own");
                }
            }
        }

        private static StatusResult ResultOf(QueuedEvent fields, int index)
        {
            StatusResult result;
            Assert.That(fields.EventFields[index].TryGetStructure(out result!), Is.True);
            return result;
        }

        private MonitoredNode2 CreateMonitoredNode(bool serverNode, bool splitEvents = false)
        {
            var nodeManager = new Mock<IAsyncNodeManager>();
            nodeManager
                .Setup(m => m.ValidateEventRolePermissionsAsync(
                    It.IsAny<IEventMonitoredItem>(),
                    It.IsAny<IFilterTarget>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));
            var notifier = new BaseObjectState(null)
            {
                NodeId = serverNode ? ObjectIds.Server : new NodeId("Notifier", 1),
                BrowseName = new QualifiedName("Notifier", 1),
                EventNotifier = EventNotifiers.SubscribeToEvents
            };
            var monitoredNode = new MonitoredNode2(nodeManager.Object, m_server, notifier);
            if (splitEvents)
            {
                // queue the items of every event in ranges of one item on several threads.
                monitoredNode.ParallelEventDeliveryBudget = -1;
                monitoredNode.MinItemsPerEventDeliveryRange = 1;
            }
            m_disposables.Add(monitoredNode);
            return monitoredNode;
        }

        private EventMonitoredItem CreateItem(uint id, EventFilter filter, string[]? locales)
        {
            return CreateItemWithLocales(id, filter, locales == null ? null : () => locales);
        }

        private EventMonitoredItem CreateItemWithLocales(uint id, EventFilter filter, Func<string[]>? locales)
        {
            var item = TestMonitoredItems.CreateEvent(
                m_server,
                new Mock<IAsyncNodeManager>().Object,
                null!,
                1,
                id,
                EventItemToMonitor(),
                DiagnosticsMasks.All,
                TimestampsToReturn.Server,
                MonitoringMode.Reporting,
                id + 100,
                filter,
                filter,
                null,
                1000.0,
                100,
                true,
                1000);
            m_disposables.Add(item);
            AttachSession(item, locales);
            return item;
        }

        private void AttachSession(MonitoredItem item, Func<string[]>? locales)
        {
            if (locales == null)
            {
                return;
            }

            ISession session = TestSessions.Create(m_server, new UserIdentity(), localeIds: locales());
            var subscription = new Mock<ISubscription>();
            subscription.Setup(s => s.Session).Returns(session);
            item.SubscriptionCallback = subscription.Object;
        }

        private static ReadValueId EventItemToMonitor(NodeId nodeId = default)
        {
            return new ReadValueId
            {
                NodeId = nodeId.IsNull ? ObjectIds.Server : nodeId,
                AttributeId = Attributes.EventNotifier
            };
        }

        private InstanceStateSnapshot CreateEvent(EventSeverity severity)
        {
            var snapshot = new InstanceStateSnapshot();
            snapshot.Initialize(m_systemContext, CreateEventState(severity));
            return snapshot;
        }

        private BaseEventState CreateEventState(EventSeverity severity)
        {
            var e = new BaseEventState(null);
            e.Create(
                m_systemContext,
                new NodeId((uint)Interlocked.Increment(ref s_eventCount), 1),
                new QualifiedName("Event", 1),
                new LocalizedText(string.Empty, "Event"),
                true);
            e.EventId!.Value = Uuid.NewUuid().ToByteString();
            e.EventType!.Value = ObjectTypeIds.BaseEventType;
            e.Time!.Value = DateTimeUtc.Now;
            e.Severity!.Value = (ushort)severity;
            e.SourceName!.Value = "Pump";
            e.Message!.Value = new LocalizedText(new TranslationInfo(kMessageKey, "en-US", kMessageEnglish));
            return e;
        }

        /// <summary>
        /// Creates a routing owner for socket-free generation-admission tests.
        /// </summary>
        /// <summary>
        /// Records that the node managers have event sources for an item on the Server object.
        /// </summary>
        private static void BindAllEvents(
            MasterNodeManager master,
            EventMonitoredItem item,
            params IAsyncNodeManager[] managers)
        {
            foreach (IAsyncNodeManager manager in managers)
            {
                GenerationEventBindingRecord record =
                    master.Generations.GetOrCreate(manager).GetEventBinding(item, unsubscribe: false)!;
                record.State = GenerationEventBindingState.Bound;
                record.HasSources = true;
            }
        }

        private MasterNodeManager CreateMaster(ArrayOf<IAsyncNodeManager> managers)
        {
            var factory = new Mock<IMainNodeManagerFactory>();
            factory.Setup(value => value.CreateServerNodeManager())
                .Returns(new Mock<IServerNodeManager>().Object);
            Mock<IServerInternal> server = Mock.Get(m_server);
            server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
            var master = new MasterNodeManager(
                m_server,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                managers.ToArray());
            server.SetupGet(value => value.NodeManager).Returns(master);
            return master;
        }

        private EventFilter CreateFilter(SimpleAttributeOperand[] selectClauses, ushort? minimumSeverity)
        {
            var whereClause = new ContentFilter();
            if (minimumSeverity != null)
            {
                whereClause.Push(
                    FilterOperator.GreaterThanOrEqual,
                    Variant.FromStructure(Field(BrowseNames.Severity)),
                    Variant.FromStructure(new LiteralOperand { Value = new Variant(minimumSeverity.Value) }));
            }

            var filter = new EventFilter
            {
                SelectClauses = selectClauses,
                WhereClause = whereClause
            };
            _ = filter.Validate(new FilterContext(
                m_systemContext.NamespaceUris,
                m_systemContext.TypeTable,
                m_telemetry));
            return filter;
        }

        private static SimpleAttributeOperand[] SelectA()
        {
            return
            [
                Field(BrowseNames.EventId),
                Field(BrowseNames.EventType),
                Field(BrowseNames.Message),
                Field(BrowseNames.Severity),
                Field(BrowseNames.SourceName)
            ];
        }

        private static SimpleAttributeOperand[] SelectB()
        {
            return
            [
                Field(BrowseNames.Time),
                Field(BrowseNames.Severity),
                Field(BrowseNames.Message)
            ];
        }

        private static SimpleAttributeOperand Field(string browseName)
        {
            return new SimpleAttributeOperand
            {
                AttributeId = Attributes.Value,
                TypeDefinitionId = ObjectTypeIds.BaseEventType,
                BrowsePath = [QualifiedName.From(browseName)]
            };
        }

        /// <summary>
        /// Counts the attribute reads of an event.
        /// </summary>
        private sealed class CountingFilterTarget : IFilterTarget
        {
            private readonly IFilterTarget m_target;
            private int m_reads;

            public CountingFilterTarget(IFilterTarget target)
            {
                m_target = target;
            }

            public int Reads => Volatile.Read(ref m_reads);

            public bool IsTypeOf(IFilterContext context, NodeId typeDefinitionId)
            {
                return m_target.IsTypeOf(context, typeDefinitionId);
            }

            public Variant GetAttributeValue(
                IFilterContext context,
                NodeId typeDefinitionId,
                ArrayOf<QualifiedName> relativePath,
                uint attributeId,
                NumericRange indexRange)
            {
                Interlocked.Increment(ref m_reads);
                return m_target.GetAttributeValue(context, typeDefinitionId, relativePath, attributeId, indexRange);
            }
        }

        /// <summary>
        /// Creates an event item whose queue the test counts.
        /// </summary>
        private EventMonitoredItem CreateCountedItem(
            uint id,
            EventFilter filter,
            IAsyncNodeManager? nodeManager = null,
            NodeId nodeId = default)
        {
            return new EventMonitoredItem(
                m_server,
                nodeManager ?? new Mock<IAsyncNodeManager>().Object,
                null!,
                1,
                id,
                EventItemToMonitor(nodeId),
                DiagnosticsMasks.All,
                TimestampsToReturn.Server,
                MonitoringMode.Reporting,
                id + 100,
                filter,
                filter,
                1000.0,
                100,
                true);
        }
    }
}
