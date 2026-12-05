// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.Diagnostics
{
    /// <summary>
    /// Verifies that the session and subscription diagnostics of a connecting client leave
    /// the cached permission verdicts of the other nodes of the server alone.
    /// </summary>
    /// <remarks>
    /// <see cref="NodeState.RolePermissionsVersion"/> is process wide, so the fixture does not
    /// run alongside other tests.
    /// </remarks>
    [TestFixture]
    [NonParallelizable]
    public sealed class SessionDiagnosticsPermissionVersionTests
    {
        [Test]
        public async Task SessionDiagnosticsLifecycleKeepsRolePermissionsVersionAsync()
        {
            Mock<IServerInternal> server = CreateServerMock();
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new DiagnosticsNodeManager(server.Object, config, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                .ConfigureAwait(false);
            Assert.That(manager.DiagnosticsEnabled, Is.True);

            long version = NodeState.RolePermissionsVersion;
            long addressSpaceVersion = NodeState.AddressSpaceVersion;

            NodeId sessionId = await manager.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                new SessionDiagnosticsDataType { SessionName = "Probe" },
                UpdateCallback,
                new SessionSecurityDiagnosticsDataType(),
                UpdateCallback).ConfigureAwait(false);
            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version), "CreateSession");

            // the registered nodes still retire the event verdicts, which keep no instance of the
            // event type and may have passed one of the new NodeIds while it was unknown.
            Assert.That(NodeState.AddressSpaceVersion, Is.GreaterThan(addressSpaceVersion), "CreateSession");

            NodeId subscriptionId = await manager.CreateSubscriptionDiagnosticsAsync(
                manager.SystemContext,
                new SubscriptionDiagnosticsDataType { SubscriptionId = 1, SessionId = sessionId },
                UpdateCallback).ConfigureAwait(false);
            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version), "CreateSubscription");

            await manager.DeleteSubscriptionDiagnosticsAsync(manager.SystemContext, subscriptionId)
                .ConfigureAwait(false);
            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version), "DeleteSubscription");

            await manager.DeleteSessionDiagnosticsAsync(manager.SystemContext, sessionId)
                .ConfigureAwait(false);
            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version), "CloseSession");
        }

        /// <summary>
        /// An event verdict cached while its event type NodeId was unknown (it passes the role
        /// check) is computed again once a node manager registers a node at that NodeId, although
        /// the generated factory that built the node initialized its role permissions without
        /// moving <see cref="NodeState.RolePermissionsVersion"/>.
        /// </summary>
        [Test]
        public async Task RegisteringNodeRetiresEventVerdictCachedForUnknownEventTypeAsync()
        {
            Mock<IServerInternal> server = CreateServerMock();
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new DiagnosticsNodeManager(server.Object, config, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                .ConfigureAwait(false);

            // a generated node that declares role permissions, at a NodeId no node uses yet.
            var eventTypeId = new NodeId("not-yet-registered-event-type", 1);
            BaseInstanceState restricted = manager.SystemContext
                .CreateInstanceOfSessionDiagnosticsObjectType(
                    browseName: new QualifiedName("Restricted", 1))
                .SessionSecurityDiagnostics!;
            Assert.That(restricted.RolePermissions.IsEmpty, Is.False);
            restricted.NodeId = eventTypeId;

            Mock<IServerInternal> eventServer = Tests.NodeManager.DeterministicServerMock.Create(
                out MonitoredItemQueueFactory queues);
            using (queues)
            {
                var sourceNodeId = new NodeId("event-source", 1);
                var source = new BaseObjectState(null) { NodeId = sourceNodeId };
                Mock.Get(eventServer.Object.NodeManager)
                    .Setup(value => value.FindNodeInAddressSpaceAsync(sourceNodeId, It.IsAny<CancellationToken>()))
                    .Returns(() => new ValueTask<NodeState?>(source));

                // the role check passes while the event type is unknown and denies once it resolves.
                bool registered = false;
                int validations = 0;
                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(value => value.ValidateEventRolePermissionsAsync(
                        It.IsAny<IEventMonitoredItem>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref validations);
                        return new ValueTask<ServiceResult>(Volatile.Read(ref registered)
                            ? new ServiceResult(StatusCodes.BadUserAccessDenied)
                            : ServiceResult.Good);
                    });

                var notifier = new BaseObjectState(null) { NodeId = ObjectIds.Server };
                Mock<IEventMonitoredItem> item = CreateEventMonitoredItemMock();
                await using var monitored = new MonitoredNode2(nodeManager.Object, eventServer.Object, notifier);
                monitored.Add(item.Object);

                async Task ReportAsync()
                {
                    var notification = new BaseEventState(null);
                    notification.EventType = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                    {
                        Value = eventTypeId
                    };
                    notification.SourceNode = new PropertyState<NodeId>.Implementation<VariantBuilder>(notification)
                    {
                        Value = sourceNodeId
                    };
                    await monitored.OnReportEventAsync(
                        eventServer.Object.DefaultSystemContext, notifier, notification).ConfigureAwait(false);
                    await monitored.WaitForPendingNotificationsAsync(CancellationToken.None).ConfigureAwait(false);
                }

                await ReportAsync().ConfigureAwait(false);
                await ReportAsync().ConfigureAwait(false);
                Assert.That(validations, Is.EqualTo(1), "the verdict for the unknown event type is cached");

                long version = NodeState.RolePermissionsVersion;
                await manager.AddPredefinedNodeAsync(restricted).ConfigureAwait(false);
                Volatile.Write(ref registered, true);
                Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version));

                await ReportAsync().ConfigureAwait(false);

                Assert.That(validations, Is.EqualTo(2), "registering the node retires the cached verdict");
                item.Verify(value => value.QueueEvent(It.IsAny<IFilterTarget>()), Times.Exactly(2));
            }
        }

        /// <summary>
        /// A node registered or replaced at the NodeId of another instance retires the read
        /// verdicts kept for the instance it displaced and moves
        /// <see cref="NodeState.RolePermissionsVersion"/>, although the generated factory that
        /// built the new node initialized its role permissions without moving it. Registering a
        /// new NodeId or the same instance again keeps every verdict.
        /// </summary>
        [Test]
        public async Task ReplacingNodeRetiresReadVerdictsOfDisplacedInstanceAsync()
        {
            Mock<IServerInternal> server = CreateServerMock();
            var config = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            using var manager = new DiagnosticsNodeManager(server.Object, config, NullLogger.Instance);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                .ConfigureAwait(false);

            var nodeId = new NodeId("replaced-variable", 1);
            var original = new BaseDataVariableState(null)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName("Replaced", 1)
            };
            await manager.AddPredefinedNodeAsync(original).ConfigureAwait(false);
            MonitoredReadInputs originalInputs = MonitoredReadInputs.Capture(null, original);
            long version = NodeState.RolePermissionsVersion;

            var unrelated = new BaseDataVariableState(null)
            {
                NodeId = new NodeId("unrelated-variable", 1),
                BrowseName = new QualifiedName("Unrelated", 1)
            };
            await manager.AddPredefinedNodeAsync(unrelated).ConfigureAwait(false);
            await manager.AddPredefinedNodeAsync(original).ConfigureAwait(false);
            Assert.That(originalInputs.IsCurrent(null, original), Is.True,
                "a new NodeId or the same instance keeps the verdicts");
            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version),
                "a new NodeId or the same instance keeps the verdicts");

            BaseInstanceState restricted = CreateRestrictedNode(manager, nodeId);
            await manager.AddPredefinedNodeAsync(restricted).ConfigureAwait(false);
            Assert.That(NodeState.RolePermissionsVersion, Is.GreaterThan(version),
                "registering another instance retires every cached verdict");
            Assert.That(originalInputs.IsCurrent(null, original), Is.False,
                "registering another instance retires the displaced instance's verdicts");

            MonitoredReadInputs restrictedInputs = MonitoredReadInputs.Capture(null, restricted);
            version = NodeState.RolePermissionsVersion;
            BaseInstanceState replacement = CreateRestrictedNode(manager, nodeId);
            Assert.That(manager.ReplacePredefinedNode(nodeId, replacement), Is.True);
            Assert.That(NodeState.RolePermissionsVersion, Is.GreaterThan(version),
                "replacing the instance retires every cached verdict");
            Assert.That(restrictedInputs.IsCurrent(null, restricted), Is.False,
                "replacing the instance retires its verdicts");
        }

        private static BaseInstanceState CreateRestrictedNode(DiagnosticsNodeManager manager, NodeId nodeId)
        {
            BaseInstanceState restricted = manager.SystemContext
                .CreateInstanceOfSessionDiagnosticsObjectType(
                    browseName: new QualifiedName("Restricted", 1))
                .SessionSecurityDiagnostics!;
            Assert.That(restricted.RolePermissions.IsEmpty, Is.False);
            restricted.NodeId = nodeId;
            return restricted;
        }

        private static Mock<IEventMonitoredItem> CreateEventMonitoredItemMock()
        {
            var session = new Mock<ISession>();
            session.Setup(s => s.EffectiveIdentity).Returns(new Mock<IUserIdentity>().Object);
            var item = new Mock<IEventMonitoredItem>();
            item.Setup(m => m.Id).Returns(1u);
            item.Setup(m => m.Session).Returns(session.Object);
            return item;
        }

        private static ServiceResult UpdateCallback(ISystemContext context, NodeState node, ref Variant value)
        {
            return ServiceResult.Good;
        }

        private static Mock<IServerInternal> CreateServerMock()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();

            var namespaces = new NamespaceTable();
            namespaces.Append(Ua.Namespaces.OpcUa);
            var serverUris = new StringTable();
            var messageContext = new ServiceMessageContext(telemetry, EncodeableFactory.Create())
            {
                NamespaceUris = namespaces,
                ServerUris = serverUris
            };

            var coreNodeManager = new Mock<ICoreNodeManager>();
            coreNodeManager.Setup(m => m.ImportNodesAsync(
                It.IsAny<ISystemContext>(),
                It.IsAny<IList<NodeState>>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
                .Returns(new ValueTask());

            var masterNodeManager = new Mock<IMasterNodeManager>();
            masterNodeManager.SetupGet(m => m.ConfigurationNodeManager)
                .Returns(Mock.Of<IConfigurationNodeManager>());
            masterNodeManager.Setup(m => m.RemoveReferencesAsync(
                It.IsAny<List<LocalReference>>(),
                It.IsAny<CancellationToken>()))
                .Returns(new ValueTask());

            var server = new Mock<IServerInternal>();
            server.Setup(s => s.Telemetry).Returns(telemetry);
            server.Setup(s => s.NamespaceUris).Returns(namespaces);
            server.Setup(s => s.ServerUris).Returns(serverUris);
            server.Setup(s => s.TypeTree).Returns(new TypeTable(namespaces));
            server.Setup(s => s.MessageContext).Returns(messageContext);
            server.Setup(s => s.CoreNodeManager).Returns(coreNodeManager.Object);
            server.Setup(s => s.NodeManager).Returns(masterNodeManager.Object);
            server.Setup(s => s.SubscriptionManager).Returns(Mock.Of<ISubscriptionManager>());
            server.Setup(s => s.Factory).Returns(new Mock<IEncodeableFactory>().Object);
            server.Setup(s => s.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));
            return server;
        }
    }
}
