// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Exercises direct root registration and initial facades without a lifecycle staging server.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    public sealed class AsyncRootNotifierFacadeTests
    {
        /// <summary>
        /// Publishes a root once and attaches the existing Server subscriber for direct and registered owners.
        /// </summary>
        /// <param name="initiallyRegistered">Whether the owner appears in the initial routing view.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DirectAndInitiallyRegisteredOwnersPublishRootsAndAttachExistingSubscribersAsync(
            bool initiallyRegistered)
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            using (queues)
            using (var events = new EventManager(server.Object, 100, 100))
            {
                server.SetupGet(value => value.EventManager).Returns(events);
                var serverObject = new ServerObjectState(null)
                {
                    NodeId = ObjectIds.Server,
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                server.SetupGet(value => value.ServerObject).Returns(serverObject);
                var serverHandle = new NodeHandle(ObjectIds.Server, serverObject);
                Mock<IServerNodeManager> serverNodeManager = Mock.Get(server.Object.ServerNodeManager!);
                serverNodeManager.Setup(value => value.GetManagerHandleAsync(
                        ObjectIds.Server, It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<NodeHandle?>(serverHandle));
                serverNodeManager.Setup(value => value.AddReferencesAsync(
                        It.IsAny<IDictionary<NodeId, IList<IReference>>>(), It.IsAny<CancellationToken>()))
                    .Callback<IDictionary<NodeId, IList<IReference>>, CancellationToken>((references, _) =>
                    {
                        foreach (IReference reference in references[ObjectIds.Server])
                        {
                            serverObject.AddReferenceIfMissing(
                                reference.ReferenceTypeId, reference.IsInverse, reference.TargetId);
                        }
                    })
                    .Returns(default(ValueTask));
                await using var manager = new TestableAsyncCustomNodeManager(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    false, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                IAsyncNodeManager registered = manager;
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(
                    server, initiallyRegistered ? [registered] : []);
                Assert.That(master.IsPublishedNodeManager(registered), Is.EqualTo(initiallyRegistered));
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.CreateMonitoredItems, RequestLifetime.None);
                IEventMonitoredItem item = events.CreateMonitoredItem(
                    context, serverNodeManager.Object, serverHandle, 1, new MonitoredItemIdFactory(),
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
                    new EventFilter(), false);
                var root = new BaseObjectState(null)
                {
                    NodeId = new NodeId("initial-facade-root", manager.NamespaceIndex),
                    BrowseName = new QualifiedName("InitialFacadeRoot", manager.NamespaceIndex),
                    EventNotifier = EventNotifiers.SubscribeToEvents
                };
                await manager.AddressSpace.AddNodeAsync(root).ConfigureAwait(false);
                Assert.That(ChangePreparer.GetServer(manager), Is.Null);
                Assert.That(item.MonitoringAllEvents, Is.True);
                Assert.That(root.AreEventsMonitored, Is.False);
                Assert.That(serverObject.ReferenceExists(
                    ReferenceTypeIds.HasNotifier, false, root.NodeId), Is.False);

                await manager.RegisterRootNotifierAsync(root).ConfigureAwait(false);
                await manager.RegisterRootNotifierAsync(root).ConfigureAwait(false);

                Assert.That(serverObject.ReferenceExists(
                    ReferenceTypeIds.HasNotifier, false, root.NodeId), Is.True);
                Assert.That(root.AreEventsMonitored, Is.True);
                Assert.That(manager.MonitoredNodes[root.NodeId].EventMonitoredItems[item.Id], Is.SameAs(item));
                serverNodeManager.Verify(value => value.AddReferencesAsync(
                    It.IsAny<IDictionary<NodeId, IList<IReference>>>(), It.IsAny<CancellationToken>()), Times.Once);
                await manager.SubscribeToAllEventsAsync(context, 1, item, true, null).ConfigureAwait(false);
                events.DeleteMonitoredItem(item.Id);
            }
        }

        /// <summary>
        /// Keeps a bound candidate private even when another facade over its resource is already published.
        /// </summary>
        [Test]
        public async Task PreparedFacadeDoesNotBorrowAnotherPublishedFacadeOfTheResourceAsync()
        {
            Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
            server.SetupGet(value => value.MessageContext).Returns(
                new ServiceMessageContext(server.Object.Telemetry, server.Object.Factory)
                {
                    NamespaceUris = server.Object.NamespaceUris,
                    ServerUris = server.Object.ServerUris
                });
            using (queues)
            {
                await using var manager = new TestableAsyncCustomNodeManager(
                    server.Object,
                    new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                    false, NullLogger.Instance, DeterministicServerMock.TestNamespaceUri);
                using MasterNodeManager master = DeterministicServerMock.CreateMasterNodeManager(server, [manager]);
                using ChangePreparer.StagingServer staging = new ChangePreparer(server.Object).CreateServer();
                IAsyncNodeManager candidate = CreateForwardingFacade(manager);
                staging.Attach(manager);
                staging.RegisteredFacade = candidate;
                staging.Bind();

                Assert.That(staging.IsStaging, Is.False);
                Assert.That(master.IsPublishedNodeManager(manager), Is.True);
                Assert.That(master.IsPublishedNodeManager(candidate), Is.False);
                Assert.That(master.GetPublishedRootNotifierOwner(manager), Is.Null);

                staging.RegisteredFacade = manager;
                Assert.That(master.GetPublishedRootNotifierOwner(manager), Is.SameAs(manager));

                staging.Detach();
                Assert.That(master.GetPublishedRootNotifierOwner(manager), Is.Null);
            }
        }

        /// <summary>
        /// Creates the custom facade shape used by initial asynchronous registrations.
        /// </summary>
        private static IAsyncNodeManager CreateForwardingFacade(TestableAsyncCustomNodeManager manager)
        {
            var facade = new Mock<IAsyncNodeManager>();
            facade.SetupGet(value => value.NamespaceUris).Returns(manager.NamespaceUris);
            return facade.Object;
        }
    }
}
