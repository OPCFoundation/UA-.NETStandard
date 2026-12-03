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

            NodeId sessionId = await manager.CreateSessionDiagnosticsAsync(
                manager.SystemContext,
                new SessionDiagnosticsDataType { SessionName = "Probe" },
                UpdateCallback,
                new SessionSecurityDiagnosticsDataType(),
                UpdateCallback).ConfigureAwait(false);
            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version), "CreateSession");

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
