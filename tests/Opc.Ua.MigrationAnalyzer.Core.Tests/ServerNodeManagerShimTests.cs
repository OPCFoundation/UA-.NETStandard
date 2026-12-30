// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.Server.Tests;
using Opc.Ua.Tests;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [Parallelizable]
    public class ServerNodeManagerShimTests
    {
        [Test]
        public void AccessorsReturnTheServerNodeManager()
        {
            var serverNodeManager = new Mock<IServerNodeManager>();
            var server = new Mock<IServerInternal>().WithServerDefaults();
            server.Setup(s => s.ServerNodeManager).Returns(serverNodeManager.Object);
            var master = new Mock<IMasterNodeManager>();
            master.Setup(m => m.ServerNodeManager).Returns(serverNodeManager.Object);
            var factory = new Mock<IMainNodeManagerFactory>();
            factory.Setup(f => f.CreateServerNodeManager()).Returns(serverNodeManager.Object);

            Assert.Multiple(() =>
            {
                Assert.That(server.Object.DiagnosticsNodeManager, Is.SameAs(serverNodeManager.Object));
                Assert.That(server.Object.ConfigurationNodeManager, Is.SameAs(serverNodeManager.Object));
                Assert.That(master.Object.DiagnosticsNodeManager, Is.SameAs(serverNodeManager.Object));
                Assert.That(master.Object.ConfigurationNodeManager, Is.SameAs(serverNodeManager.Object));
                Assert.That(factory.Object.CreateConfigurationNodeManager(), Is.SameAs(serverNodeManager.Object));
            });
        }

        [Test]
        public async Task DiagnosticsMembersForwardToTheDiagnosticsServiceAsync()
        {
            var diagnostics = new Mock<IServerDiagnostics>();
            diagnostics.Setup(d => d.DiagnosticsEnabled).Returns(true);
            DiagnosticsUpdateHandler? forwarded = null;
            diagnostics
                .Setup(d => d.CreateSubscriptionDiagnosticsAsync(
                    It.IsAny<ServerSystemContext>(),
                    It.IsAny<SubscriptionDiagnosticsDataType>(),
                    It.IsAny<DiagnosticsUpdateHandler>(),
                    It.IsAny<CancellationToken>()))
                .Callback((ServerSystemContext _, SubscriptionDiagnosticsDataType _, DiagnosticsUpdateHandler h,
                    CancellationToken _) => forwarded = h)
                .Returns(new ValueTask<NodeId>(new NodeId(7)));
            var manager = new Mock<IServerNodeManager>();
            manager.Setup(m => m.Diagnostics).Returns(diagnostics.Object);
            IServerNodeManager node = manager.Object;
            int calls = 0;

            node.ForceDiagnosticsScan();
            NodeId id = await node.CreateSubscriptionDiagnosticsAsync(
                null!,
                new SubscriptionDiagnosticsDataType(),
                (ISystemContext _, NodeState _, ref Variant value) =>
                {
                    calls++;
                    value = Variant.From(3);
                    return ServiceResult.Good;
                }).ConfigureAwait(false);
            Variant updated = default;
            forwarded!(null!, null!, ref updated);

            Assert.Multiple(() =>
            {
                Assert.That(node.DiagnosticsEnabled, Is.True);
                Assert.That(id, Is.EqualTo(new NodeId(7)));
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(updated, Is.EqualTo(Variant.From(3)));
            });
            diagnostics.Verify(d => d.ForceDiagnosticsScan(), Times.Once);
        }

        [Test]
        public async Task CapabilityMembersForwardToTheCapabilitiesRegistryAsync()
        {
            var capabilities = new Mock<IServerCapabilitiesRegistry>();
            capabilities
                .Setup(c => c.AddModellingRuleAsync(It.IsAny<NodeId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(default(ValueTask));
            var manager = new Mock<IServerNodeManager>();
            manager.Setup(m => m.Capabilities).Returns(capabilities.Object);

            await manager.Object.AddModellingRuleAsync(new NodeId(5), "Rule").ConfigureAwait(false);

            capabilities.Verify(
                c => c.AddModellingRuleAsync(new NodeId(5), "Rule", It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Test]
        public void ConfigurationMembersForwardToTheServerConfigurationService()
        {
            var configuration = new Mock<IServerConfigurationService>();
            configuration.SetupProperty(c => c.ApplyChangesGracePeriod);
            var manager = new Mock<IServerNodeManager>();
            manager.Setup(m => m.ServerConfiguration).Returns(configuration.Object);
            IServerNodeManager node = manager.Object;

            node.ApplyChangesGracePeriod = TimeSpan.FromSeconds(2);
            node.StartAlarmMonitoring(TimeSpan.FromMinutes(1));

            Assert.That(configuration.Object.ApplyChangesGracePeriod, Is.EqualTo(TimeSpan.FromSeconds(2)));
            configuration.Verify(c => c.StartAlarmMonitoring(TimeSpan.FromMinutes(1)), Times.Once);
        }

        [Test]
        public void ConfigurationMembersThrowWithoutServerConfiguration()
        {
            var manager = new Mock<IServerNodeManager>();

            Assert.Throws<InvalidOperationException>(() => manager.Object.StopAlarmMonitoring());
        }

        [Test]
        public void ApplyChangesGracePeriodReadsTheServerConfiguration()
        {
            var configuration = new Mock<IServerConfigurationService>();
            configuration.Setup(c => c.ApplyChangesGracePeriod).Returns(TimeSpan.FromSeconds(3));
            var manager = new Mock<IServerNodeManager>();
            manager.Setup(m => m.ServerConfiguration).Returns(configuration.Object);

            Assert.That(manager.Object.ApplyChangesGracePeriod, Is.EqualTo(TimeSpan.FromSeconds(3)));
        }

        [Test]
        public void CreateServerConfigurationBlocksUntilThePendingTaskCompletes()
        {
            var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var configuration = new Mock<IServerConfigurationService>();
            configuration
                .Setup(c => c.CreateServerConfigurationAsync(
                    It.IsAny<ServerSystemContext>(),
                    It.IsAny<ApplicationConfiguration>(),
                    It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(pending.Task));
            var manager = new Mock<IServerNodeManager>();
            manager.Setup(m => m.ServerConfiguration).Returns(configuration.Object);

            using var timer = new Timer(_ => pending.TrySetResult(true), null, 50, Timeout.Infinite);
            manager.Object.CreateServerConfiguration(null!, null!);

            Assert.That(pending.Task.IsCompleted, Is.True);
        }

        [Test]
        public void NamespaceMetadataMembersThrowWithoutNamespaceMetadata()
        {
            var manager = new Mock<IServerNodeManager>();

            Assert.That(
                async () => await manager.Object.GetNamespaceMetadataStateAsync("urn:test").ConfigureAwait(false),
                Throws.InvalidOperationException);
        }

        [Test]
        public void DiagnosticsNodeManagerIsAServerNodeManagerWithoutServerConfiguration()
        {
            using var manager = new DiagnosticsNodeManager(
                CreateServer().Object,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                NullLogger.Instance);

            Assert.Multiple(() =>
            {
                Assert.That(manager, Is.InstanceOf<ServerNodeManager>());
                Assert.That(manager.ServerConfiguration, Is.Null);
                Assert.That(manager.DiagnosticsEnabled, Is.EqualTo(manager.Diagnostics.DiagnosticsEnabled));
            });
        }

        [Test]
        public void ConfigurationNodeManagerHostsTheServerConfiguration()
        {
            using var manager = new ConfigurationNodeManager(
                CreateServer().Object,
                new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() },
                NullLogger.Instance);

            manager.ApplyChangesGracePeriod = TimeSpan.FromMilliseconds(250);

            Assert.Multiple(() =>
            {
                Assert.That(manager, Is.InstanceOf<DiagnosticsNodeManager>());
                Assert.That(manager.ServerConfiguration, Is.Not.Null);
                Assert.That(
                    ((IServerConfigurationService)manager.ServerConfiguration!).ApplyChangesGracePeriod,
                    Is.EqualTo(TimeSpan.FromMilliseconds(250)));
            });
        }

        private static Mock<IServerInternal> CreateServer()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var namespaceUris = new NamespaceTable();
            var server = new Mock<IServerInternal>().WithServerDefaults();
            server.Setup(s => s.Telemetry).Returns(telemetry);
            server.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            server.Setup(s => s.ServerUris).Returns(new StringTable());
            server.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            server.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            server.Setup(s => s.MessageContext).Returns(
                new ServiceMessageContext(telemetry, EncodeableFactory.Create())
                {
                    NamespaceUris = namespaceUris
                });
            server.Setup(s => s.NodeManager).Returns(new Mock<IMasterNodeManager>().Object);
            server.Setup(s => s.DefaultSystemContext).Returns(() => new ServerSystemContext(server.Object));
            return server;
        }
    }
}
