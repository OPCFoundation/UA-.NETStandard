// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    [TestFixture]
    [Category("NodeManager")]
    public sealed class ServerEventFanoutRegressionTests
    {
        /// <summary>
        /// An existing Server subscriber receives root events through the published owner's gate.
        /// </summary>
        [Test]
        public async Task ExistingServerSubscriberReceivesPublishedRootEventAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using var resources = new ResourceManager(new ApplicationConfiguration());
            server.SetupGet(value => value.ResourceManager).Returns(resources);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                await using var manager = new TestableAsyncCustomNodeManager(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    false, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                IAsyncNodeManager registered = manager;
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(server, [registered]);
                NodeManagerGeneration published = master.Generations.GetOrCreate(registered);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                var filter = new EventFilter();
                filter.AddSelectClause(ObjectTypeIds.BaseEventType, QualifiedName.From(BrowseNames.Message));
                var item = (MonitoredItem)events.CreateMonitoredItem(
                    context, master.CoreNodeManager!, null!, 1, new MonitoredItemIdFactory(),
                    TimestampsToReturn.Both, 1000,
                    new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId
                        {
                            NodeId = ObjectIds.Server,
                            AttributeId = Attributes.EventNotifier
                        },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters { QueueSize = 10 }
                    },
                    filter, false);
                var root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("forwarded-subscriber-root", manager.NamespaceIndex),
                    BrowseName = new QualifiedName("forwarded-subscriber-root", manager.NamespaceIndex),
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                await manager.AddNodeAsync(manager.SystemContext, NodeId.Null, root).ConfigureAwait(false);
                await manager.AddRootNotifierPublicAsync(root).ConfigureAwait(false);
                MonitoredNode2 monitored = manager.MonitoredNodes[root.NodeId];
                Assert.That(monitored.EventMonitoredItems[item.Id], Is.SameAs(item));
                NodeManagerGenerationReference generation = monitored.Generation
                    ?? throw new AssertionException("The monitored node has no generation.");
                Assert.That(generation.TryGetGeneration(out NodeManagerGeneration? bound), Is.True);
                Assert.That(bound, Is.SameAs(published));
                Assert.That(bound!.NodeManager, Is.SameAs(registered));

                var occurrence = new BaseEventState(null);
                occurrence.Initialize(manager.SystemContext, root, EventSeverity.Medium,
                    new LocalizedText("forwarded-before"));
                ServiceResult permission = await manager.ValidateEventRolePermissionsAsync(item, occurrence)
                    .ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(permission), Is.True, $"Event permission: {permission}");
                await root.ReportEventAsync(manager.SystemContext, occurrence).ConfigureAwait(false);
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

                Assert.That(item.ItemsInQueue, Is.EqualTo(1));
                var notifications = new Queue<QueuedEvent>();
                _ = item.Publish(context, notifications, 10);
                Assert.That(notifications, Has.Count.EqualTo(1));
                Assert.That(notifications.Dequeue().EventFields[0].TryGetValue(out LocalizedText message), Is.True);
                Assert.That(message.Text, Is.EqualTo("forwarded-before"));

                Assert.That(MasterNodeManager.TryCaptureSourceEmission(
                    server.Object, manager, out var admission, monitored.Generation), Is.True);
                Task drain;
                using (MasterNodeManager.SourceEmissionOrigin? origin = admission?.TransferToOrigin())
                {
                    Assert.That(admission?.Generation, Is.SameAs(published));
                    Assert.That(origin, Is.Not.Null);
                    published.Gate.Retire();
                    drain = published.Gate.WaitForDrainAsync();
                    Assert.That(drain.IsCompleted, Is.False);
                    ISystemContext provenance = origin!.CreateContext(manager.SystemContext);
                    Assert.That(MasterNodeManager.TryCaptureSourceEmission(
                        server.Object, manager, out var child, monitored.Generation,
                        context: provenance), Is.True);
                    using (child)
                    {
                        Assert.That(child?.Generation, Is.SameAs(published));
                    }
                    var unrelated = new Mock<IAsyncNodeManager>();
                    bool unrelatedAccepted = MasterNodeManager.TryCaptureSourceEmission(
                        server.Object, unrelated.Object, out var other, monitored.Generation, context: provenance);
                    other?.Dispose();
                    Mock<IServerInternal> foreign = DeterministicServerMock.Create(
                        out MonitoredItemQueueFactory foreignQueues);
                    using (foreignQueues)
                    using (MasterNodeManager foreignMaster = DeterministicServerMock.CreateMasterNodeManager(
                        foreign, []))
                    {
                        bool foreignAccepted = MasterNodeManager.TryCaptureSourceEmission(
                            foreign.Object, foreignMaster.CoreNodeManager, out var foreignAdmission,
                            isGlobalServerEventSink: true, context: provenance);
                        foreignAdmission?.Dispose();
                        Assert.Multiple(() =>
                        {
                            Assert.That(unrelatedAccepted, Is.False);
                            Assert.That(foreignAccepted, Is.False);
                        });
                    }
                    var rejected = new BaseEventState(null);
                    rejected.Initialize(manager.SystemContext, root, EventSeverity.Medium,
                        new LocalizedText("forwarded-after"));
                    await root.ReportEventAsync(manager.SystemContext, rejected).ConfigureAwait(false);
                    await monitored.WaitForPendingNotificationsAsync(CancellationToken.None)
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    _ = item.Publish(context, notifications, 10);
                    Assert.That(notifications, Is.Empty);
                }
                await drain.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Root fan-out carries revocable source provenance and lets admitted child work finish after retirement.
        /// </summary>
        [Test]
        public async Task RootEventContextRetainsOnlyAdmittedFanoutWithoutAmbientSourceAsync(
            [Values] bool retire,
            [Values] bool fail,
            [Values] bool serverContext)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                await using var manager = new TestableAsyncCustomNodeManager(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    false, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(server, [manager]);
                NodeManagerGeneration generation = master.Generations.GetOrCreate(manager);
                var root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("root-context", manager.NamespaceIndex),
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                await manager.AddRootNotifierPublicAsync(root).ConfigureAwait(false);
                ISystemContext original = serverContext
                    ? manager.SystemContext
                    : new SystemContext(server.Object.Telemetry)
                    {
                        UserId = "root-event-user",
                        AuditEntryId = "root-event-audit",
                        NamespaceUris = manager.SystemContext.NamespaceUris,
                        ServerUris = manager.SystemContext.ServerUris,
                        TypeTable = manager.SystemContext.TypeTable,
                        EncodeableFactory = manager.SystemContext.EncodeableFactory,
                        NodeStateFactory = manager.SystemContext.NodeStateFactory,
                        PreferredLocales = ["en-US"]
                    };
                ISystemContext? escaped = null;
                bool ambient = false;
                bool admitted = false;
                MasterNodeManager.SourceEmissionAdmission? child = null;
                server.Setup(value => value.ReportEventAsync(
                        It.IsAny<ISystemContext>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns((ISystemContext context, IFilterTarget _, CancellationToken _) =>
                    {
                        escaped = context is ServerSystemContext propagated ? propagated.Copy() : context;
                        ambient = DeterministicServerMock.HasImplicitEventSource(server.Object, manager);
                        if (retire)
                        {
                            generation.Gate.Retire();
                        }
                        admitted = MasterNodeManager.TryCaptureSourceEmission(
                            server.Object, master.CoreNodeManager!, out child,
                            isGlobalServerEventSink: true, context: escaped);
                        return fail
                            ? new ValueTask(Task.FromException(new InvalidOperationException("Controlled report failure.")))
                            : default;
                    });
                try
                {
                    if (fail)
                    {
                        await Assert.ThrowsAsync<InvalidOperationException>(
                            async () => await root.ReportEventAsync(original, new BaseEventState(null))
                                .ConfigureAwait(false)).ConfigureAwait(false);
                    }
                    else
                    {
                        await root.ReportEventAsync(original, new BaseEventState(null)).ConfigureAwait(false);
                    }
                    bool escapedAdmitted = MasterNodeManager.TryCaptureSourceEmission(
                        server.Object, master.CoreNodeManager!, out var escapedAdmission,
                        isGlobalServerEventSink: true, context: escaped);
                    escapedAdmission?.Dispose();
                    Assert.Multiple(() =>
                    {
                        Assert.That(ambient, Is.False);
                        Assert.That(admitted, Is.True);
                        Assert.That(child?.Generation, Is.SameAs(generation));
                        Assert.That(generation.Gate.ActiveCount, Is.EqualTo(1));
                        Assert.That(escapedAdmitted, Is.False);
                        Assert.That(escaped, Is.Not.SameAs(original));
                        Assert.That(escaped!.NamespaceUris, Is.SameAs(original.NamespaceUris));
                        Assert.That(escaped.UserId, Is.EqualTo(original.UserId));
                        Assert.That(escaped.AuditEntryId, Is.EqualTo(original.AuditEntryId));
                        Assert.That(escaped.TypeTable, Is.SameAs(original.TypeTable));
                        Assert.That(escaped.EncodeableFactory, Is.SameAs(original.EncodeableFactory));
                        Assert.That(escaped.NodeStateFactory, Is.SameAs(original.NodeStateFactory));
                        Assert.That(escaped.PreferredLocales, Is.EqualTo(original.PreferredLocales));
                    });
                    generation.Gate.Retire();
                    Task drained = generation.Gate.WaitForDrainAsync();
                    Assert.That(drained.IsCompleted, Is.False);
                    child?.Dispose();
                    child = null;
                    await drained.ConfigureAwait(false);
                    Assert.That(generation.Gate.ActiveCount, Is.Zero);
                }
                finally
                {
                    child?.Dispose();
                }
            }
        }

        /// <summary>
        /// Delivers a root event from a registered manager only while its generation is published and admitting
        /// work.
        /// </summary>
        [Test]
        public async Task RootEventsUsePublishedGenerationAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                await using var manager = new TestableAsyncCustomNodeManager(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    false, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                IAsyncNodeManager registered = manager;
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(server, [registered]);
                NodeManagerGeneration generation = master.Generations.GetOrCreate(registered);
                var serverNode = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                Mock.Get(master.CoreNodeManager!).Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns((IEventMonitoredItem _, IFilterTarget _, CancellationToken _) =>
                        new ValueTask<ServiceResult>(ServiceResult.Good));
                await using var monitored = new MonitoredNode2(master.CoreNodeManager!, server.Object, serverNode);
                var item = new Mock<IEventMonitoredItem>();
                item.SetupGet(value => value.Id).Returns(42);
                item.SetupGet(value => value.MonitoringAllEvents).Returns(true);
                monitored.Add(item.Object);
                var root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("forwarded-root", manager.NamespaceIndex),
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                await manager.AddRootNotifierPublicAsync(root).ConfigureAwait(false);
                NodeManagerGeneration? propagatedGeneration = null;
                server.Setup(value => value.ReportEventAsync(
                        It.IsAny<ISystemContext>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns((ISystemContext context, IFilterTarget target, CancellationToken cancellationToken) =>
                    {
                        bool admitted = MasterNodeManager.TryCaptureSourceEmission(
                            server.Object, master.CoreNodeManager, out MasterNodeManager.SourceEmissionAdmission? child,
                            isGlobalServerEventSink: true, context: context);
                        propagatedGeneration = child?.Generation;
                        child?.Dispose();
                        Assert.That(admitted, Is.True);
                        return serverNode.ReportEventAsync(context, target, cancellationToken);
                    });
                IFilterTarget notification = Mock.Of<IFilterTarget>();

                await root.ReportEventAsync(manager.SystemContext, notification).ConfigureAwait(false);
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

                Assert.Multiple(() =>
                {
                    Assert.That(generation.NodeManager, Is.SameAs(registered));
                    Assert.That(propagatedGeneration, Is.SameAs(generation));
                    Assert.That(generation.Gate.ActiveCount, Is.Zero);
                });
                item.Verify(value => value.QueueEvent(notification), Times.Once);

                generation.Gate.Retire();
                await root.ReportEventAsync(manager.SystemContext, notification).ConfigureAwait(false);
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                item.Verify(value => value.QueueEvent(notification), Times.Once);
            }
        }

        /// <summary>
        /// An existing Server subscriber receives root events through the exact published source generation.
        /// </summary>
        [Test]
        public async Task ExistingServerSubscriberUsesPublishedRootGenerationAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using var logs = new RecordingLoggerProvider();
            using ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
                builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            Mock.Get(server.Object.Telemetry).SetupGet(value => value.LoggerFactory).Returns(loggerFactory);
            using var resources = new ResourceManager(new ApplicationConfiguration());
            server.SetupGet(value => value.ResourceManager).Returns(resources);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                await using var manager = new TestableAsyncCustomNodeManager(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    false, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                IAsyncNodeManager registered = manager;
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(server, [registered]);
                NodeManagerGeneration generation = master.Generations.GetOrCreate(registered);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                var filter = new EventFilter();
                filter.AddSelectClause(ObjectTypeIds.BaseEventType, QualifiedName.From(BrowseNames.Message));
                var item = (MonitoredItem)events.CreateMonitoredItem(
                    context, master.CoreNodeManager!, null!, 1, new MonitoredItemIdFactory(),
                    TimestampsToReturn.Both, 1000,
                    new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId
                        {
                            NodeId = ObjectIds.Server,
                            AttributeId = Attributes.EventNotifier
                        },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters { QueueSize = 10 }
                    },
                    filter, false);
                var root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("forwarded-subscriber-root", manager.NamespaceIndex),
                    BrowseName = new QualifiedName("forwarded-subscriber-root", manager.NamespaceIndex),
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                await manager.AddNodeAsync(manager.SystemContext, NodeId.Null, root).ConfigureAwait(false);
                await manager.AddRootNotifierPublicAsync(root).ConfigureAwait(false);
                MonitoredNode2 monitored = manager.MonitoredNodes[root.NodeId];
                Assert.That(monitored.EventMonitoredItems[item.Id], Is.SameAs(item));
                NodeManagerGenerationReference? reference = monitored.Generation;
                Assert.That(reference, Is.Not.Null);
                Assert.That(reference!.TryGetGeneration(out NodeManagerGeneration? bound), Is.True);
                Assert.That(bound, Is.SameAs(generation));

                var occurrence = new BaseEventState(null);
                occurrence.Initialize(manager.SystemContext, root, EventSeverity.Medium,
                    new LocalizedText("forwarded-before"));
                ServiceResult permission = await manager.ValidateEventRolePermissionsAsync(item, occurrence)
                    .ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(permission), Is.True, $"Event permission: {permission}");
                await root.ReportEventAsync(manager.SystemContext, occurrence).ConfigureAwait(false);
                await monitored.WaitForPendingNotificationsAsync(CancellationToken.None)
                    .AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                Assert.That(
                    item.ItemsInQueue,
                    Is.EqualTo(1),
                    $"Event logs: {string.Join("; ", logs.Records.Select(record =>
                        record.Exception?.ToString() ?? record.Message))}");
                var notifications = new Queue<QueuedEvent>();
                _ = item.Publish(context, notifications, 10);
                Assert.That(notifications, Has.Count.EqualTo(1));
                Assert.That(notifications.Dequeue().EventFields[0].TryGetValue(out LocalizedText message), Is.True);
                Assert.That(message.Text, Is.EqualTo("forwarded-before"));

                Assert.That(MasterNodeManager.TryCaptureSourceEmission(
                    server.Object, manager, out MasterNodeManager.SourceEmissionAdmission? admitted,
                    monitored.Generation), Is.True);
                Task drain;
                using (MasterNodeManager.SourceEmissionOrigin? origin = admitted?.TransferToOrigin())
                {
                    Assert.That(admitted?.Generation, Is.SameAs(generation));
                    Assert.That(origin, Is.Not.Null);
                    generation.Gate.Retire();
                    drain = generation.Gate.WaitForDrainAsync();
                    Assert.That(drain.IsCompleted, Is.False);
                    Assert.That(MasterNodeManager.TryCaptureSourceEmission(
                        server.Object, manager, out MasterNodeManager.SourceEmissionAdmission? child,
                        monitored.Generation,
                        context: origin!.CreateContext(manager.SystemContext)), Is.True);
                    using (child)
                    {
                        Assert.That(child?.Generation, Is.SameAs(generation));
                    }
                    var rejected = new BaseEventState(null);
                    rejected.Initialize(manager.SystemContext, root, EventSeverity.Medium,
                        new LocalizedText("forwarded-after"));
                    await root.ReportEventAsync(manager.SystemContext, rejected).ConfigureAwait(false);
                    await monitored.WaitForPendingNotificationsAsync(CancellationToken.None)
                        .AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    _ = item.Publish(context, notifications, 10);
                    Assert.That(notifications, Is.Empty);
                }
                await drain.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// An owner outside the managed routes keeps its exact existing generation admission.
        /// </summary>
        [Test]
        public void ExternalOwnerRetainsBoundEmissionAdmission()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(server, []);
                var external = new Mock<IAsyncNodeManager>();
                NodeManagerGeneration generation = master.Generations.GetOrCreate(external.Object);

                bool eventAccepted = MasterNodeManager.TryCaptureSourceEmission(
                    server.Object, external.Object, out MasterNodeManager.SourceEmissionAdmission? eventAdmission,
                    generation.Reference);
                bool valueAccepted = MasterNodeManager.TryCaptureItemEmission(
                    server.Object, external.Object, generation.Reference,
                    out MasterNodeManager.SourceEmissionAdmission? valueAdmission);
                eventAdmission?.Dispose();
                valueAdmission?.Dispose();

                Assert.Multiple(() =>
                {
                    Assert.That(eventAccepted, Is.True);
                    Assert.That(valueAccepted, Is.True);
                    Assert.That(generation.Gate.ActiveCount, Is.Zero);
                });
            }
        }

        /// <summary>
        /// A monitored node of an unrouted manager can use its already established external owner.
        /// </summary>
        [Test]
        public void UnroutedMonitoredNodeUsesExistingExternalGeneration()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(server, []);
                var external = new Mock<IAsyncNodeManager>();
                NodeManagerGeneration generation = master.Generations.GetOrCreate(external.Object);
                using var monitored = new MonitoredNode2(
                    external.Object, server.Object, new BaseObjectState(null) { NodeId = new NodeId("legacy", 1) });

                Assert.That(monitored.Generation, Is.SameAs(generation.Reference));
                Assert.That(MasterNodeManager.TryCaptureSourceEmission(
                    server.Object, external.Object, out MasterNodeManager.SourceEmissionAdmission? admission,
                    monitored.Generation), Is.True);
                admission?.Dispose();
            }
        }

        /// <summary>
        /// A data item keeps the staged owner's identity while emissions wait for publication.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void DataItemBindsStagedOwnerBeforePublication(bool registerHidden)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var routing = new NodeManagerRoutingTable();
                var factory = new Mock<IMainNodeManagerFactory>();
                factory.Setup(value => value.CreateConfigurationNodeManager())
                    .Returns(server.Object.NodeManager.ConfigurationNodeManager!);
                factory.Setup(value => value.CreateCoreNodeManager(It.IsAny<ushort>()))
                    .Returns(server.Object.CoreNodeManager);
                server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
                using var master = new MasterNodeManager(
                    server.Object, new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    routing);
                server.SetupGet(value => value.NodeManager).Returns(master);
                var owner = new Mock<IAsyncNodeManager>();
                NodeManagerGeneration generation = routing.Generations.CreateAddition(owner.Object);
                if (registerHidden)
                {
                    routing.Add(owner.Object, [1], visible: false);
                }
                using MonitoredItem item = CreateDataItem(server.Object, owner.Object, generation);

                Assert.That(item.Generation, Is.SameAs(generation.Reference));
                item.QueueValue(new DataValue(new Variant(41)), ServiceResult.Good);
                Assert.That(item.ItemsInQueue, Is.Zero);

                if (registerHidden)
                {
                    routing.SetVisible(owner.Object, visible: true);
                }
                else
                {
                    routing.Add(owner.Object, [1]);
                }
                item.QueueValue(new DataValue(new Variant(42)), ServiceResult.Good);
                Assert.That(item.ItemsInQueue, Is.EqualTo(1));

                routing.Remove(owner.Object);
                Assert.That(item.Generation, Is.SameAs(generation.Reference));
                item.QueueValue(new DataValue(new Variant(43)), ServiceResult.Good);
                Assert.That(item.ItemsInQueue, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// A data item created while the retired owner's request view is pinned retains its generation.
        /// </summary>
        [Test]
        public void DataItemRetainsRetiredOwnerGeneration()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var routing = new NodeManagerRoutingTable();
                var factory = new Mock<IMainNodeManagerFactory>();
                factory.Setup(value => value.CreateConfigurationNodeManager())
                    .Returns(server.Object.NodeManager.ConfigurationNodeManager!);
                factory.Setup(value => value.CreateCoreNodeManager(It.IsAny<ushort>()))
                    .Returns(server.Object.CoreNodeManager);
                server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
                using var master = new MasterNodeManager(
                    server.Object, new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    routing);
                server.SetupGet(value => value.NodeManager).Returns(master);
                var owner = new Mock<IAsyncNodeManager>();
                routing.Add(owner.Object, [1]);
                NodeManagerGeneration generation = routing.Revision.GetGeneration(owner.Object);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                using OperationContext.RoutingScope pinned = context.CaptureRouting(routing);
                routing.Remove(owner.Object);

                Assert.That(context.RoutingSnapshot!.TryGetSourceGeneration(
                    owner.Object, out NodeManagerGeneration? pinnedGeneration), Is.True);
                Assert.That(pinnedGeneration, Is.SameAs(generation));
                using var manager = new MonitoredNodeMonitoredItemManager(owner.Object, server.Object);
                var node = new BaseDataVariableState(null) { NodeId = new NodeId("pinned-value", 1) };
                var handle = new NodeHandle(node.NodeId, node);
                var request = new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = node.NodeId, AttributeId = Attributes.Value },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters { QueueSize = 10 }
                };
                var item = (MonitoredItem)manager.CreateMonitoredItem(
                    server.Object,
                    owner.Object,
                    new ServerSystemContext(server.Object, context),
                    handle,
                    subscriptionId: 1,
                    publishingInterval: 1000,
                    diagnosticsMasks: DiagnosticsMasks.None,
                    timestampsToReturn: TimestampsToReturn.Both,
                    itemToCreate: request,
                    euRange: null!,
                    filterToUse: null!,
                    samplingInterval: 1000,
                    revisedQueueSize: 10,
                    createDurable: false,
                    monitoredItemIdFactory: new MonitoredItemIdFactory(),
                    addNodeToComponentCache: static (_, _, cached) => cached);
                Assert.That(item.Generation, Is.SameAs(generation.Reference));
                item.QueueValue(new DataValue(new Variant(42)), ServiceResult.Good);
                Assert.That(item.ItemsInQueue, Is.Zero);
            }
        }

        /// <summary>
        /// A data item created by a registered manager belongs to the published generation.
        /// </summary>
        [Test]
        public void RegisteredOwnerDataItemUsesPublishedGeneration()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var owner = new Mock<IAsyncNodeManager>();
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, [owner.Object]);
                NodeManagerGeneration generation = master.Generations.GetOrCreate(owner.Object);
                using MonitoredItem item = CreateDataItem(server.Object, owner.Object);
                Assert.That(item.Generation, Is.SameAs(generation.Reference));

                item.QueueValue(new DataValue(new Variant(42)), ServiceResult.Good);
                Assert.That(item.ItemsInQueue, Is.EqualTo(1));
                generation.Gate.Retire();
                item.QueueValue(new DataValue(new Variant(43)), ServiceResult.Good);
                Assert.That(item.ItemsInQueue, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// Creates a data item bound to the specified source.
        /// </summary>
        private static MonitoredItem CreateDataItem(
            IServerInternal server,
            IAsyncNodeManager nodeManager,
            NodeManagerGeneration? sourceGeneration = null)
        {
            return new MonitoredItem(
                server,
                nodeManager,
                new NodeHandle(),
                subscriptionId: 1,
                id: 2,
                itemToMonitor: new ReadValueId { NodeId = new NodeId("value", 1), AttributeId = Attributes.Value },
                diagnosticsMasks: DiagnosticsMasks.None,
                timestampsToReturn: TimestampsToReturn.Both,
                monitoringMode: MonitoringMode.Reporting,
                clientHandle: 3,
                originalFilter: null,
                filterToUse: null,
                range: null,
                samplingInterval: 1000,
                queueSize: 10,
                discardOldest: true,
                sourceSamplingInterval: 1000,
                createDurable: false,
                timeProvider: null,
                sourceGeneration: sourceGeneration);
        }

        /// <summary>
        /// Explicit event provenance cannot authorize an unrelated notifier, generation or server.
        /// </summary>
        [Test]
        public void RootEventContextRejectsUnrelatedSourcesAndServers()
        {
            Mock<IServerInternal> first = DeterministicServerMock.Create(out MonitoredItemQueueFactory firstQueues);
            Mock<IServerInternal> second = DeterministicServerMock.Create(out MonitoredItemQueueFactory secondQueues);
            using (firstQueues)
            using (secondQueues)
            {
                var source = new Mock<IAsyncNodeManager>();
                var other = new Mock<IAsyncNodeManager>();
                var foreign = new Mock<IAsyncNodeManager>();
                using MasterNodeManager firstMaster =
                    DeterministicServerMock.CreateMasterNodeManager(first, [source.Object, other.Object]);
                using MasterNodeManager secondMaster =
                    DeterministicServerMock.CreateMasterNodeManager(second, [foreign.Object]);
                Assert.That(MasterNodeManager.TryCaptureItemEmission(
                    first.Object, source.Object, null, out var admission), Is.True);
                using MasterNodeManager.SourceEmissionOrigin? origin = admission?.TransferToOrigin();
                ISystemContext context = origin!.CreateContext(first.Object.DefaultSystemContext);

                bool own = MasterNodeManager.TryCaptureSourceEmission(
                    first.Object, source.Object, out var ownAdmission, context: context);
                bool unrelated = MasterNodeManager.TryCaptureSourceEmission(
                    first.Object, other.Object, out var unrelatedAdmission, context: context);
                bool rebound = MasterNodeManager.TryCaptureSourceEmission(
                    first.Object, source.Object, out var reboundAdmission,
                    firstMaster.Generations.GetOrCreate(other.Object).Reference, context: context);
                bool crossServer = MasterNodeManager.TryCaptureSourceEmission(
                    second.Object, secondMaster.CoreNodeManager!, out var foreignAdmission,
                    isGlobalServerEventSink: true, context: context);
                ownAdmission?.Dispose();
                unrelatedAdmission?.Dispose();
                reboundAdmission?.Dispose();
                foreignAdmission?.Dispose();

                Assert.Multiple(() =>
                {
                    Assert.That(own, Is.True);
                    Assert.That(unrelated, Is.False);
                    Assert.That(rebound, Is.False);
                    Assert.That(crossServer, Is.False);
                    Assert.That(firstMaster.Generations.GetOrCreate(source.Object).Gate.ActiveCount, Is.EqualTo(1));
                    Assert.That(firstMaster.Generations.GetOrCreate(other.Object).Gate.ActiveCount, Is.Zero);
                    Assert.That(secondMaster.Generations.GetOrCreate(foreign.Object).Gate.ActiveCount, Is.Zero);
                });
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task EventModifyFailuresRemainPerItemAndDoNotSkipOtherOwnersAsync(bool throws)
        {
            using var harness = new FanoutHarness(false);

            ArrayOf<ServiceResult> results = await harness.ModifyEventPairWithFailureAsync(throws)
                .ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadServerNotConnected));
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
            harness.VerifySubscriptions(unsubscribe: false, count: 2);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DataModifyFailurePreservesCompletedItemsAndContinuesOtherOwnersAsync(bool completeFirst)
        {
            using var harness = new FanoutHarness(false);

            ArrayOf<ServiceResult> results = await harness.ModifyDataBatchWithFailureAsync(completeFirst)
                .ConfigureAwait(false);

            Assert.That(results[0].StatusCode,
                Is.EqualTo(completeFirst ? StatusCodes.Good : StatusCodes.BadUnexpectedError));
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(results[2].StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [TestCase(false, false, false)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, true, false)]
        [TestCase(false, false, true)]
        [TestCase(true, false, true)]
        [TestCase(false, true, true)]
        [TestCase(true, true, true)]
        public async Task DeletedRootNotifiersReleaseAllEventLinksBeforeReRegistrationAsync(
            bool serviceDelete,
            bool childRoot,
            bool retainOtherRoot)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                await using var manager = new TestableAsyncCustomNodeManager(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    false, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                IEventMonitoredItem item = events.CreateMonitoredItem(
                    context, manager, null!, 1, new MonitoredItemIdFactory(), TimestampsToReturn.Both, 1000,
                    new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = new ReadValueId
                        {
                            NodeId = ObjectIds.Server,
                            AttributeId = Attributes.EventNotifier
                        },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters { QueueSize = 10 }
                    },
                    new EventFilter(), false);
                var parent = new BaseObjectState(null)
                {
                    NodeId = new NodeId("parent", manager.NamespaceIndex),
                    BrowseName = new QualifiedName("parent", manager.NamespaceIndex)
                };
                var root = new BaseObjectState(childRoot ? parent : null)
                {
                    NodeId = new NodeId("root", manager.NamespaceIndex),
                    BrowseName = new QualifiedName("root", manager.NamespaceIndex),
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                if (childRoot)
                {
                    parent.AddChild(root);
                }
                await manager.AddNodeAsync(manager.SystemContext, NodeId.Null, childRoot ? parent : root)
                    .ConfigureAwait(false);
                await manager.AddRootNotifierPublicAsync(root).ConfigureAwait(false);
                if (retainOtherRoot)
                {
                    await AddRootAsync(manager, "other", true).ConfigureAwait(false);
                }
                MonitoredNode2 previous = manager.MonitoredNodes[root.NodeId];
                NodeId deletedId = childRoot ? parent.NodeId : root.NodeId;
                if (serviceDelete)
                {
                    ServiceResult deleted = await manager.DeleteNodeAsync(
                        context, new DeleteNodesItem { NodeId = deletedId }).ConfigureAwait(false);
                    Assert.That(ServiceResult.IsGood(deleted), Is.True);
                }
                else
                {
                    Assert.That(await manager.DeleteNodeAsync(manager.SystemContext, deletedId)
                        .ConfigureAwait(false), Is.True);
                }

                Assert.That(manager.MonitoredNodes.ContainsKey(root.NodeId), Is.False);
                Assert.That(manager.MonitoredItems.ContainsKey(item.Id), Is.EqualTo(retainOtherRoot));
                Assert.That(root.OnReportEventAsync, Is.Null);
                Assert.That(events.GetMonitoredItems(), Has.Count.EqualTo(1));

                BaseObjectState replacement = await AddRootAsync(manager, "root", true).ConfigureAwait(false);
                Assert.That(manager.MonitoredNodes[replacement.NodeId], Is.Not.SameAs(previous));
                Assert.That(manager.MonitoredNodes[replacement.NodeId].Node, Is.SameAs(replacement));
                Assert.That(
                    manager.MonitoredNodes[replacement.NodeId].EventMonitoredItems.ContainsKey(item.Id), Is.True);
                Assert.That(replacement.AreEventsMonitored, Is.True);

                await manager.SubscribeToAllEventsAsync(context, 1, item, true, null).ConfigureAwait(false);
                events.DeleteMonitoredItem(item.Id);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task UnsupportedManagerDoesNotPreventServerEventCreationOrDeletionAsync(bool unsupportedFirst)
        {
            using var harness = new FanoutHarness(unsupportedFirst);

            await harness.CreateAsync().ConfigureAwait(false);

            Assert.That(harness.Result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(harness.Item, Is.Not.Null);
            Assert.That(harness.Events.GetMonitoredItems(), Has.Count.EqualTo(1));
            harness.VerifySubscriptions(unsubscribe: false);

            ServiceResult deleted = await harness.DeleteAsync().ConfigureAwait(false);

            Assert.That(deleted.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(harness.Events.GetMonitoredItems(), Is.Empty);
            harness.VerifySubscriptions(unsubscribe: true);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task GenuineManagerFailureRollsBackEveryAttemptedOwnerAsync(bool throws)
        {
            using var harness = new FanoutHarness(true, StatusCodes.BadServerNotConnected, throws);

            await harness.CreateAsync().ConfigureAwait(false);

            Assert.That(harness.Result.StatusCode, Is.EqualTo(StatusCodes.BadServerNotConnected));
            Assert.That(harness.Item, Is.Null);
            Assert.That(harness.Events.GetMonitoredItems(), Is.Empty);
            harness.VerifySubscriptions(unsubscribe: false);
            harness.VerifySubscriptions(unsubscribe: true);
        }

        [Test]
        public async Task GenuineUnsubscribeFailureIsReportedAfterOtherOwnersAreCleanedAsync()
        {
            using var harness = new FanoutHarness(true, cleanupFailure: StatusCodes.BadTimeout);
            await harness.CreateAsync().ConfigureAwait(false);
            Assert.That(harness.Result.StatusCode, Is.EqualTo(StatusCodes.Good));

            ServiceResult deleted = await harness.DeleteAsync().ConfigureAwait(false);

            Assert.That(deleted.StatusCode, Is.EqualTo(StatusCodes.BadTimeout));
            Assert.That(harness.Events.GetMonitoredItems(), Is.Empty);
            harness.VerifySubscriptions(unsubscribe: true);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task NullSuccessRootCallbacksPreserveSubscriptionAndCleanupResultsAsync(
            bool samplingGroups,
            bool failSecondSubscription)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            await using (var manager = new NullSuccessRootNodeManager(
                server.Object, samplingGroups, failSecondSubscription))
            {
                ArrayOf<BaseObjectState> roots =
                [
                    new BaseObjectState(null)
                    {
                        NodeId = new NodeId("First", manager.NamespaceIndex),
                        EventNotifier = EventNotifiers.SubscribeToEvents
                    },
                    new BaseObjectState(null)
                    {
                        NodeId = new NodeId("Second", manager.NamespaceIndex),
                        EventNotifier = EventNotifiers.SubscribeToEvents
                    }
                ];
                for (int ii = 0; ii < roots.Count; ii++)
                {
                    BaseObjectState root = roots[ii];
                    root.CreateAsPredefinedNode(manager.SystemContext);
                    await manager.RegisterRootAsync(root).ConfigureAwait(false);
                }

                var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var item = new Mock<IEventMonitoredItem>();
                item.SetupGet(value => value.Id).Returns(42);
                item.SetupGet(value => value.NodeId).Returns(ObjectIds.Server);
                item.SetupGet(value => value.MonitoringMode).Returns(MonitoringMode.Reporting);
                IFilterTarget notification = Mock.Of<IFilterTarget>();
                item.Setup(value => value.QueueEvent(notification)).Callback(() => delivered.TrySetResult(true));
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                try
                {
                    ServiceResult result = await manager.SubscribeToAllEventsAsync(context, 1, item.Object, false, null)
                        .ConfigureAwait(false);

                    Assert.That(result.StatusCode,
                        Is.EqualTo(failSecondSubscription ? StatusCodes.BadServerNotConnected : StatusCodes.Good));
                    Assert.That(manager.SubscriptionCalls, Is.EqualTo(2));
                    if (!failSecondSubscription)
                    {
                        await roots[0].ReportEventAsync(manager.SystemContext, notification).ConfigureAwait(false);
                        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        item.Verify(value => value.QueueEvent(notification), Times.Once);
                    }
                }
                finally
                {
                    ServiceResult cleanup = await manager.SubscribeToAllEventsAsync(context, 1, item.Object, true, null)
                        .ConfigureAwait(false);
                    Assert.That(cleanup.StatusCode, Is.EqualTo(StatusCodes.Good));
                }

                Assert.That(manager.UnsubscriptionCalls, Is.EqualTo(2));
                Assert.That(manager.MonitoredItemCount, Is.Zero);
                foreach (BaseObjectState root in roots)
                {
                    Assert.That(root.AreEventsMonitored, Is.False);
                }
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task MixedRootsDeliverSupportedEventsAndUnsubscribeWithoutChangingCapabilitiesAsync(
            bool samplingGroups,
            bool cleanupFailure)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            await using (var manager = new TestableAsyncCustomNodeManager(
                server.Object,
                new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration
                    {
                        MaxNotificationQueueSize = 100,
                        MaxDurableNotificationQueueSize = 100,
                        AvailableSamplingRates = []
                    }
                },
                samplingGroups,
                NullLogger.Instance,
                DeterministicServerMock.TestNamespaceUri))
            {
                BaseObjectState supported = await AddRootAsync(manager, "Supported", true).ConfigureAwait(false);
                BaseObjectState unsupported = await AddRootAsync(manager, "Unsupported", false).ConfigureAwait(false);
                BaseObjectState other = await AddRootAsync(manager, "Other", true).ConfigureAwait(false);
                var delivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var item = new Mock<IEventMonitoredItem>();
                item.SetupGet(value => value.Id).Returns(42);
                item.SetupGet(value => value.NodeId).Returns(ObjectIds.Server);
                item.SetupGet(value => value.MonitoringMode).Returns(MonitoringMode.Reporting);
                IFilterTarget notification = Mock.Of<IFilterTarget>();
                item.Setup(value => value.QueueEvent(notification)).Callback(() => delivered.TrySetResult(true));
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);

                ServiceResult result = await manager.SubscribeToAllEventsAsync(context, 1, item.Object, false, null)
                    .ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(unsupported.EventNotifier, Is.EqualTo(EventNotifiers.None));
                Assert.That(manager.MonitoredNodes.ContainsKey(unsupported.NodeId), Is.False);
                Assert.That(manager.MonitoredNodes[supported.NodeId].EventMonitoredItems.ContainsKey(42), Is.True);
                Assert.That(manager.MonitoredNodes[other.NodeId].EventMonitoredItems.ContainsKey(42), Is.True);
                await supported.ReportEventAsync(manager.SystemContext, notification).ConfigureAwait(false);
                await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                item.Verify(value => value.QueueEvent(notification), Times.Once);

                int unsubscribed = 0;
                manager.EventSubscriptionCallback = (unsubscribe, _) =>
                {
                    if (unsubscribe && Interlocked.Increment(ref unsubscribed) == 1 && cleanupFailure)
                    {
                        throw new ServiceResultException(StatusCodes.BadServerNotConnected);
                    }
                    return default;
                };
                ServiceResult deleted = await manager.SubscribeToAllEventsAsync(context, 1, item.Object, true, null)
                    .ConfigureAwait(false);
                Assert.That(deleted.StatusCode,
                    Is.EqualTo(cleanupFailure ? StatusCodes.BadServerNotConnected : StatusCodes.Good));
                Assert.That(unsubscribed, Is.EqualTo(2));
                Assert.That(manager.MonitoredNodes, Has.Count.Zero);
                Assert.That(manager.MonitoredItems, Is.Empty);
                Assert.That(supported.AreEventsMonitored, Is.False);
                Assert.That(other.AreEventsMonitored, Is.False);

                object handle = (await manager.GetManagerHandleAsync(unsupported.NodeId).ConfigureAwait(false))!;
                ServiceResult direct = await manager.SubscribeToEventsAsync(
                    context, handle, 1, item.Object, false).ConfigureAwait(false);
                Assert.That(direct.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            }
        }

        /// <summary>
        /// Retries a failed provider release without repeating releases that already succeeded.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task FailedAllEventsProviderReleaseIsRetriedForOriginalRootAsync(
            bool samplingGroups,
            bool multipleRoots)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            await using (var manager = new TestableAsyncCustomNodeManager(
                server.Object,
                new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration
                    {
                        MaxNotificationQueueSize = 100,
                        MaxDurableNotificationQueueSize = 100,
                        AvailableSamplingRates = []
                    }
                },
                samplingGroups,
                NullLogger.Instance,
                DeterministicServerMock.TestNamespaceUri))
            {
                BaseObjectState root = await AddRootAsync(manager, "RetryRoot", true).ConfigureAwait(false);
                BaseObjectState? secondRoot = multipleRoots
                    ? await AddRootAsync(manager, "SecondRoot", true).ConfigureAwait(false)
                    : null;
                var item = new Mock<IEventMonitoredItem>();
                item.SetupGet(value => value.Id).Returns(42);
                item.SetupGet(value => value.NodeId).Returns(ObjectIds.Server);
                item.SetupGet(value => value.MonitoringAllEvents).Returns(true);
                item.SetupGet(value => value.MonitoringMode).Returns(MonitoringMode.Reporting);
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                ServiceResult subscribed = await manager.SubscribeToAllEventsAsync(
                    context, 1, item.Object, false, null).ConfigureAwait(false);
                Assert.That(subscribed.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(manager.MonitoredNodes[root.NodeId].EventMonitoredItems[item.Object.Id],
                    Is.SameAs(item.Object));

                int releaseAttempts = 0;
                manager.EventSubscriptionCallback = (unsubscribe, _) =>
                {
                    if (unsubscribe && ++releaseAttempts == 1)
                    {
                        throw new ServiceResultException(StatusCodes.BadServerNotConnected);
                    }
                    return default;
                };
                ServiceResult firstRelease = await manager.SubscribeToAllEventsAsync(
                    context, 1, item.Object, true, null).ConfigureAwait(false);
                Assert.That(firstRelease.StatusCode, Is.EqualTo(StatusCodes.BadServerNotConnected));
                Assert.That(releaseAttempts, Is.EqualTo(multipleRoots ? 2 : 1));
                AssertSourceLinkReleased(root);
                if (secondRoot is not null)
                {
                    AssertSourceLinkReleased(secondRoot);
                }

                ServiceResult retry = await manager.SubscribeToAllEventsAsync(
                    context, 1, item.Object, true, null).ConfigureAwait(false);
                Assert.That(retry.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(releaseAttempts, Is.EqualTo(multipleRoots ? 3 : 2),
                    "Only the failed provider release is retried after its native link is removed.");

                ServiceResult repeated = await manager.SubscribeToAllEventsAsync(
                    context, 1, item.Object, true, null).ConfigureAwait(false);
                Assert.That(repeated.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(releaseAttempts, Is.EqualTo(multipleRoots ? 3 : 2));

                void AssertSourceLinkReleased(BaseObjectState source)
                {
                    if (manager.MonitoredNodes.TryGetValue(source.NodeId, out MonitoredNode2? monitored))
                    {
                        Assert.That(monitored.EventMonitoredItems.ContainsKey(item.Object.Id), Is.False);
                    }
                    Assert.That(source.AreEventsMonitored, Is.False);
                }
            }
        }

        private static async Task<BaseObjectState> AddRootAsync(
            TestableAsyncCustomNodeManager manager,
            string name,
            bool supported)
        {
            var root = new BaseObjectState(null)
            {
                NodeId = new NodeId(name, manager.NamespaceIndex),
                BrowseName = new QualifiedName(name, manager.NamespaceIndex),
                EventNotifier = supported ? EventNotifiers.SubscribeToEvents : EventNotifiers.None
            };
            root.CreateAsPredefinedNode(manager.SystemContext);
            await manager.AddNodeAsync(manager.SystemContext, NodeId.Null, root).ConfigureAwait(false);
            await manager.AddRootNotifierPublicAsync(root).ConfigureAwait(false);
            return root;
        }

        private sealed class NullSuccessRootNodeManager : AsyncCustomNodeManager
        {
            public NullSuccessRootNodeManager(IServerInternal server, bool samplingGroups, bool failSecondSubscription)
                : base(
                    server,
                    new ApplicationConfiguration
                    {
                        ServerConfiguration = new ServerConfiguration
                        {
                            MaxNotificationQueueSize = 100,
                            MaxDurableNotificationQueueSize = 100,
                            AvailableSamplingRates = []
                        }
                    },
                    samplingGroups,
                    NullLogger.Instance,
                    DeterministicServerMock.TestNamespaceUri)
            {
                m_failSecondSubscription = failSecondSubscription;
            }

            public int SubscriptionCalls { get; private set; }

            public int UnsubscriptionCalls { get; private set; }

            /// <summary>
            /// Gets native membership after the event subscription operation completes.
            /// </summary>
            public int MonitoredItemCount => MonitoredItems.Count;

            public async ValueTask RegisterRootAsync(BaseObjectState root)
            {
                await AddNodeAsync(SystemContext, NodeId.Null, root).ConfigureAwait(false);
                await AddRootNotifierAsync(root).ConfigureAwait(false);
            }

            protected override async ValueTask<ServiceResult> SubscribeToEventsAsync(
                ServerSystemContext context,
                NodeState source,
                IEventMonitoredItem monitoredItem,
                bool unsubscribe,
                AllEventsRootChange? rootChange,
                CancellationToken cancellationToken = default)
            {
                ServiceResult result = await base.SubscribeToEventsAsync(
                    context, source, monitoredItem, unsubscribe, rootChange, cancellationToken).ConfigureAwait(false);
                if (ServiceResult.IsBad(result))
                {
                    return result;
                }
                if (unsubscribe)
                {
                    UnsubscriptionCalls++;
                }
                else if (++SubscriptionCalls == 2 && m_failSecondSubscription)
                {
                    return StatusCodes.BadServerNotConnected;
                }
                return null!;
            }

            private readonly bool m_failSecondSubscription;
        }

        private sealed class FanoutHarness : IDisposable
        {
            public FanoutHarness(
                bool unsupportedFirst,
                StatusCode failure = default,
                bool throws = false,
                StatusCode cleanupFailure = default)
            {
                Mock<IServerInternal> server = DeterministicServerMock.Create(out m_queues);
                Events = new EventManager(server.Object, 100, 100);
                server.SetupGet(value => value.EventManager).Returns(Events);
                var factory = new Mock<IMainNodeManagerFactory>();
                factory.Setup(value => value.CreateConfigurationNodeManager())
                    .Returns(new Mock<IConfigurationNodeManager>().Object);
                factory.Setup(value => value.CreateCoreNodeManager(It.IsAny<ushort>()))
                    .Returns(new Mock<ICoreNodeManager>().Object);
                server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
                m_supported = CreateOwner(server.Object.NamespaceUris.GetString(0)!, StatusCodes.Good, cleanupFailure);
                m_unsupported = CreateOwner("urn:tests:unsupported-events",
                    StatusCodes.BadNotSupported, StatusCodes.BadNotSupported);
                m_terminal = CreateOwner("urn:tests:terminal-events", failure, StatusCodes.Good);
                if (throws)
                {
                    m_terminal.As<IAllEventsSubscriptionAsyncNodeManager>().Setup(value => value.SubscribeToAllEventsAsync(
                            It.IsAny<OperationContext>(), 1, It.IsAny<IEventMonitoredItem>(), false,
                            It.IsAny<AllEventsBinding?>(),
                            It.IsAny<CancellationToken>()))
                        .ThrowsAsync(new ServiceResultException(failure));
                }

                var source = new BaseObjectState(null)
                {
                    NodeId = ObjectIds.Server,
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                m_supported.Setup(value => value.GetManagerHandleAsync(
                        ObjectIds.Server, It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<object?>(source));
                m_supported.Setup(value => value.GetNodeMetadataAsync(
                        It.IsAny<OperationContext>(), It.IsAny<object>(),
                        It.IsAny<BrowseResultMask>(), It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<NodeMetadata?>(new NodeMetadata(source, source.NodeId)
                    {
                        NodeClass = NodeClass.Object,
                        EventNotifier = EventNotifiers.SubscribeToEvents
                    }));
                IAsyncNodeManager[] owners = unsupportedFirst
                    ? [m_unsupported.Object, m_supported.Object, m_terminal.Object]
                    : [m_supported.Object, m_terminal.Object, m_unsupported.Object];
                m_master = new MasterNodeManager(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    null,
                    owners);
            }

            public EventManager Events { get; }

            public IMonitoredItem Item { get; private set; } = null!;

            public ServiceResult Result { get; private set; } = null!;

            public async Task CreateAsync()
            {
                var request = new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId
                    {
                        NodeId = ObjectIds.Server,
                        AttributeId = Attributes.EventNotifier
                    },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = 1,
                        QueueSize = 10,
                        Filter = new ExtensionObject(new EventFilter
                        {
                            SelectClauses =
                            [
                                new SimpleAttributeOperand
                                {
                                    TypeDefinitionId = ObjectTypeIds.BaseEventType,
                                    AttributeId = Attributes.Value,
                                    BrowsePath = [new QualifiedName(BrowseNames.EventId)]
                                }
                            ]
                        })
                    }
                };
                var errors = new ServiceResult[1];
                var items = new IMonitoredItem[1];
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                await m_master.CreateMonitoredItemsAsync(
                    context, 1, 1000, TimestampsToReturn.Both, [request], errors,
                    new MonitoringFilterResult[1], items, false).ConfigureAwait(false);
                Item = items[0];
                Result = errors[0];
            }

            public async Task<ServiceResult> DeleteAsync()
            {
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.DeleteMonitoredItems, RequestLifetime.None);
                var errors = new ServiceResult[1];
                await m_master.DeleteMonitoredItemsAsync(context, 1, [Item], errors).ConfigureAwait(false);
                return errors[0];
            }

            public async Task<ArrayOf<ServiceResult>> ModifyEventPairWithFailureAsync(bool throws)
            {
                await CreateAsync().ConfigureAwait(false);
                IMonitoredItem first = Item;
                await CreateAsync().ConfigureAwait(false);
                IMonitoredItem second = Item;
                Moq.Language.Flow.ISetup<IAllEventsSubscriptionAsyncNodeManager, ValueTask<ServiceResult>> failing =
                    m_terminal
                    .As<IAllEventsSubscriptionAsyncNodeManager>()
                    .Setup(value => value.SubscribeToAllEventsAsync(
                    It.IsAny<OperationContext>(), 1,
                    It.Is<IEventMonitoredItem>(item => item.Id == first.Id), false,
                    It.IsAny<AllEventsBinding?>(),
                    It.IsAny<CancellationToken>()));
                if (throws)
                {
                    failing.ThrowsAsync(new ServiceResultException(StatusCodes.BadServerNotConnected));
                }
                else
                {
                    failing.Returns(new ValueTask<ServiceResult>(StatusCodes.BadServerNotConnected));
                }
                foreach (Mock<IAsyncNodeManager> owner in new[] { m_supported, m_unsupported, m_terminal })
                {
                    owner.Invocations.Clear();
                }
                var filter = new EventFilter
                {
                    SelectClauses =
                    [
                        new SimpleAttributeOperand
                        {
                            TypeDefinitionId = ObjectTypeIds.BaseEventType,
                            AttributeId = Attributes.Value,
                            BrowsePath = [new QualifiedName(BrowseNames.EventId)]
                        }
                    ]
                };
                var errors = new ServiceResult[2];
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.ModifyMonitoredItems, RequestLifetime.None);
                await m_master.ModifyMonitoredItemsAsync(
                    context, TimestampsToReturn.Both, [first, second],
                    [CreateModify(first.Id, filter), CreateModify(second.Id, filter)],
                    errors, new MonitoringFilterResult[2]).ConfigureAwait(false);
                return errors;
            }

            public async Task<ArrayOf<ServiceResult>> ModifyDataBatchWithFailureAsync(bool completeFirst)
            {
                var first = new Mock<IMonitoredItem>();
                var second = new Mock<IMonitoredItem>();
                var third = new Mock<IMonitoredItem>();
                first.SetupGet(value => value.NodeManager).Returns(m_supported.Object);
                second.SetupGet(value => value.NodeManager).Returns(m_supported.Object);
                third.SetupGet(value => value.NodeManager).Returns(m_terminal.Object);
                foreach (Mock<IMonitoredItem> item in new[] { first, second, third })
                {
                    item.SetupGet(value => value.MonitoredItemType).Returns(MonitoredItemTypeMask.DataChange);
                }
                m_supported.Setup(value => value.ModifyMonitoredItemsAsync(
                        It.IsAny<OperationContext>(), It.IsAny<TimestampsToReturn>(),
                        It.IsAny<IList<IMonitoredItem>>(), It.IsAny<ArrayOf<MonitoredItemModifyRequest>>(),
                        It.IsAny<IList<ServiceResult>>(), It.IsAny<IList<MonitoringFilterResult>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, TimestampsToReturn _, IList<IMonitoredItem> _,
                        ArrayOf<MonitoredItemModifyRequest> requests, IList<ServiceResult> errors,
                        IList<MonitoringFilterResult> _, CancellationToken _) =>
                    {
                        Assert.That(requests[2].Processed, Is.True);
                        if (completeFirst)
                        {
                            requests[0].Processed = true;
                            errors[0] = ServiceResult.Good;
                        }
                        throw new InvalidOperationException("Simulated owner failure.");
                    });
                m_terminal.Setup(value => value.ModifyMonitoredItemsAsync(
                        It.IsAny<OperationContext>(), It.IsAny<TimestampsToReturn>(),
                        It.IsAny<IList<IMonitoredItem>>(), It.IsAny<ArrayOf<MonitoredItemModifyRequest>>(),
                        It.IsAny<IList<ServiceResult>>(), It.IsAny<IList<MonitoringFilterResult>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, TimestampsToReturn _, IList<IMonitoredItem> _,
                        ArrayOf<MonitoredItemModifyRequest> requests, IList<ServiceResult> errors,
                        IList<MonitoringFilterResult> _, CancellationToken _) =>
                    {
                        Assert.That(requests[2].Processed, Is.False);
                        requests[2].Processed = true;
                        errors[2] = ServiceResult.Good;
                        return default;
                    });
                var results = new ServiceResult[3];
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.ModifyMonitoredItems, RequestLifetime.None);
                await m_master.ModifyMonitoredItemsAsync(
                    context, TimestampsToReturn.Both, [first.Object, second.Object, third.Object],
                    [CreateModify(1), CreateModify(2), CreateModify(3)], results, new MonitoringFilterResult[3])
                    .ConfigureAwait(false);
                return results;
            }

            public void VerifySubscriptions(bool unsubscribe, int count = 1)
            {
                foreach (Mock<IAsyncNodeManager> owner in new[] { m_supported, m_unsupported, m_terminal })
                {
                    owner.As<IAllEventsSubscriptionAsyncNodeManager>().Verify(value => value.SubscribeToAllEventsAsync(
                        It.IsAny<OperationContext>(), 1, It.IsAny<IEventMonitoredItem>(), unsubscribe,
                        It.IsAny<AllEventsBinding?>(),
                        CancellationToken.None), Times.Exactly(count));
                }
            }

            public void Dispose()
            {
                m_master.Dispose();
                Events.Dispose();
                m_queues.Dispose();
            }

            private static Mock<IAsyncNodeManager> CreateOwner(string uri, StatusCode subscribe, StatusCode unsubscribe)
            {
                var owner = new Mock<IAsyncNodeManager>();
                owner.As<IAllEventsSubscriptionAsyncNodeManager>();
                owner.SetupGet(value => value.NamespaceUris).Returns([uri]);
                owner.As<IAllEventsSubscriptionAsyncNodeManager>().Setup(value => value.SubscribeToAllEventsAsync(
                        It.IsAny<OperationContext>(), 1, It.IsAny<IEventMonitoredItem>(), false,
                        It.IsAny<AllEventsBinding?>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<ServiceResult>(new ServiceResult(subscribe)));
                owner.As<IAllEventsSubscriptionAsyncNodeManager>().Setup(value => value.SubscribeToAllEventsAsync(
                        It.IsAny<OperationContext>(), 1, It.IsAny<IEventMonitoredItem>(), true,
                        It.IsAny<AllEventsBinding?>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<ServiceResult>(new ServiceResult(unsubscribe)));
                return owner;
            }

            private static MonitoredItemModifyRequest CreateModify(uint id, EventFilter? filter = null)
            {
                return new MonitoredItemModifyRequest
                {
                    MonitoredItemId = id,
                    RequestedParameters = new MonitoringParameters
                    {
                        QueueSize = 10,
                        SamplingInterval = 500,
                        Filter = filter == null ? ExtensionObject.Null : new ExtensionObject(filter)
                    }
                };
            }

            private readonly MasterNodeManager m_master;
            private readonly MonitoredItemQueueFactory m_queues;
            private readonly Mock<IAsyncNodeManager> m_supported;
            private readonly Mock<IAsyncNodeManager> m_unsupported;
            private readonly Mock<IAsyncNodeManager> m_terminal;
        }
    }
}
