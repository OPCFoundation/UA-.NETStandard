// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Builds a deterministic mock of <see cref="IServerInternal"/> that is sufficient
    /// to construct node managers, monitored items, sampling groups and event managers
    /// without spinning up a real server.
    /// </summary>
    internal static class DeterministicServerMock
    {
        public const string TestNamespaceUri = "urn:opcfoundation:server:tests:deterministic";

        /// <summary>
        /// Creates the mock server.
        /// </summary>
        public static Mock<IServerInternal> Create(
            out MonitoredItemQueueFactory queueFactory,
            TimeProvider? timeProvider = null,
            ArrayOf<RolePermissionType> namespaceDefaultRolePermissions = default)
        {
            var mockServer = new Mock<IServerInternal>();
            if (!namespaceDefaultRolePermissions.IsEmpty)
            {
                mockServer.As<IServerNamespaceDefaultPermissionsProvider>()
                    .SetupGet(server => server.NamespaceDefaultRolePermissions)
                    .Returns(namespaceDefaultRolePermissions);
            }
            if (timeProvider != null)
            {
                mockServer.As<ITimeProviderProvider>().SetupGet(server => server.TimeProvider).Returns(timeProvider);
            }
            var mockMasterNodeManager = new Mock<IMasterNodeManager>();
            var mockServerNodeManager = new Mock<IServerNodeManager>();
            var mockDiagnostics = new Mock<IServerDiagnostics>();
            var mockCapabilities = new Mock<IServerCapabilitiesRegistry>();
            mockServerNodeManager.Setup(manager => manager.Diagnostics).Returns(mockDiagnostics.Object);
            mockServerNodeManager.Setup(manager => manager.Capabilities).Returns(mockCapabilities.Object);
            var mockNamespaceMetadata = new Mock<INamespaceMetadataService>();
            NamespaceMetadataNode? noMetadata = null;
            mockNamespaceMetadata.As<INamespaceMetadataSnapshot>()
                .Setup(manager => manager.TryGetNamespaceMetadataState(It.IsAny<ushort>(), out noMetadata))
                .Returns(true);
            mockServerNodeManager.Setup(manager => manager.NamespaceMetadata)
                .Returns(mockNamespaceMetadata.Object);
            mockServerNodeManager.Setup(manager => manager.ServerConfiguration)
                .Returns((IServerConfigurationService?)null);

            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(TestNamespaceUri);

            mockServer.Setup(s => s.NamespaceUris).Returns(namespaceTable);
            mockServer.Setup(s => s.ServerUris).Returns(new StringTable());
            mockServer.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceTable));
            mockServer.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            mockServer.Setup(s => s.NodeManager).Returns(mockMasterNodeManager.Object);
            mockServer.Setup(s => s.IsRunning).Returns(true);
            mockServer.Setup(s => s.ServerNodeManager).Returns(mockServerNodeManager.Object);
            mockServer.Setup(s => s.Diagnostics).Returns(mockDiagnostics.Object);
            mockServer.Setup(s => s.Capabilities).Returns(mockCapabilities.Object);
            mockServer.Setup(s => s.NamespaceMetadata).Returns(mockNamespaceMetadata.Object);
            mockServer.Setup(s => s.ServerConfiguration).Returns((IServerConfigurationService?)null);
            mockMasterNodeManager.Setup(m => m.ServerNodeManager)
                .Returns(mockServerNodeManager.Object);

            var mockTelemetry = new Mock<ITelemetryContext>();
            mockServer.Setup(s => s.Telemetry).Returns(mockTelemetry.Object);
            mockServer.Setup(s => s.MessageContext).Returns(new ServiceMessageContext(
                mockTelemetry.Object,
                mockServer.Object.Factory)
            {
                NamespaceUris = namespaceTable,
                ServerUris = mockServer.Object.ServerUris
            });

            queueFactory = new MonitoredItemQueueFactory(mockTelemetry.Object);
            mockServer.Setup(s => s.MonitoredItemQueueFactory).Returns(queueFactory);

            var serverSystemContext = new ServerSystemContext(mockServer.Object);
            mockServer.Setup(s => s.DefaultSystemContext).Returns(serverSystemContext);

            return mockServer;
        }

        /// <summary>
        /// Creates a socket-free routing owner and connects it to the supplied mock server.
        /// </summary>
        /// <param name="server">The deterministic server whose services the master borrows.</param>
        /// <param name="managers">The application managers included in the initial view.</param>
        /// <returns>The master owned and disposed by the caller.</returns>
        public static MasterNodeManager CreateMasterNodeManager(
            Mock<IServerInternal> server,
            ArrayOf<IAsyncNodeManager> managers,
            NodeManagerRoutingTable? routing = null)
        {
            var factory = new Mock<IMainNodeManagerFactory>();
            factory.Setup(value => value.CreateServerNodeManager())
                .Returns(server.Object.NodeManager.ServerNodeManager!);
            server.SetupGet(value => value.MainNodeManagerFactory).Returns(factory.Object);
            var configuration = new ApplicationConfiguration { ServerConfiguration = new ServerConfiguration() };
            MasterNodeManager master = routing == null
                ? new MasterNodeManager(server.Object, configuration, managers.ToArray())
                : new MasterNodeManager(server.Object, configuration, routing);
            server.SetupGet(value => value.NodeManager).Returns(master);
            if (routing != null)
            {
                foreach (IAsyncNodeManager manager in managers)
                {
                    routing.Add(
                        manager,
                        manager.NamespaceUris.Select(
                            uri => (int)server.Object.NamespaceUris.GetIndexOrAppend(uri)));
                }
            }
            return master;
        }

        /// <summary>
        /// Probes whether an untagged Server event incorrectly inherits an application's source generation.
        /// </summary>
        /// <param name="server">The server whose routing owner is under test.</param>
        /// <param name="source">The application manager that must require explicit provenance.</param>
        /// <returns>Whether the untagged capture borrowed this application source.</returns>
        public static bool HasImplicitEventSource(IServerInternal server, IAsyncNodeManager source)
        {
            var master = (MasterNodeManager)server.NodeManager;
            if (!NodeManagerEventSources.TryCaptureSourceEmission(
                server, master.ServerNodeManager!, out var probe, isGlobalServerEventSink: true))
            {
                throw new InvalidOperationException("The serving server event source unexpectedly refused the probe.");
            }
            using var admission = probe;
            return ReferenceEquals(probe?.Generation.NodeManager, source);
        }

        /// <summary>
        /// Makes the same namespace policy available to synchronous and asynchronous node-manager paths.
        /// </summary>
        public static void SetNamespaceMetadata(
            Mock<IServerInternal> server,
            ushort namespaceIndex,
            NamespaceMetadataState? metadata)
        {
            Mock<INamespaceMetadataService> configuration = Mock.Get(
                server.Object.NamespaceMetadata!);
            NamespaceMetadataNode? node = NamespaceMetadataNode.From(metadata);
            configuration.As<INamespaceMetadataSnapshot>()
                .Setup(manager => manager.TryGetNamespaceMetadataState(namespaceIndex, out node))
                .Returns(true);
            configuration.Setup(manager => manager.GetNamespaceMetadataStateAsync(
                    namespaceIndex, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<NamespaceMetadataState?>(metadata));
        }

        /// <summary>
        /// Creates a dispatcher with its own type and factory publication owners
        /// while borrowing the running fixture's server-wide services.
        /// </summary>
        public static MasterNodeManager CreateIsolatedMasterNodeManager(
            IServerInternal template,
            ApplicationConfiguration configuration,
            ArrayOf<IAsyncNodeManager> additionalAsyncManagers = default,
            Action<Mock<IServerInternal>>? configure = null)
        {
            _ = template ?? throw new ArgumentNullException(nameof(template));
            _ = configuration ?? throw new ArgumentNullException(nameof(configuration));
            if (template.Factory is not EncodeableFactory factory)
            {
                throw new NotSupportedException("The fixture requires a snapshot-capable encodeable factory.");
            }

            var server = new Mock<IServerInternal>(MockBehavior.Strict);
            if (template is ITimeProviderProvider timeProvider)
            {
                server.As<ITimeProviderProvider>()
                    .SetupGet(s => s.TimeProvider).Returns(timeProvider.TimeProvider);
            }
            MasterNodeManager? manager = null;
            EncodeableFactory isolatedFactory = factory.Fork();
            TypeTable isolatedTypes = template.TypeTree.CaptureSnapshot(out _, out _);
            var messageContext = new ServiceMessageContext(template.Telemetry, isolatedFactory)
            {
                NamespaceUris = template.NamespaceUris,
                ServerUris = template.ServerUris,
                MaxStringLength = template.MessageContext.MaxStringLength,
                MaxByteStringLength = template.MessageContext.MaxByteStringLength,
                MaxArrayLength = template.MessageContext.MaxArrayLength,
                MaxMessageSize = template.MessageContext.MaxMessageSize,
                MaxEncodingNestingLevels = template.MessageContext.MaxEncodingNestingLevels,
                MaxDecoderRecoveries = template.MessageContext.MaxDecoderRecoveries
            };
            server.SetupGet(s => s.NamespaceUris).Returns(template.NamespaceUris);
            server.SetupGet(s => s.ServerUris).Returns(template.ServerUris);
            server.SetupGet(s => s.Factory).Returns(isolatedFactory);
            server.SetupGet(s => s.TypeTree).Returns(isolatedTypes);
            server.SetupGet(s => s.MessageContext).Returns(messageContext);
            server.SetupGet(s => s.Telemetry).Returns(template.Telemetry);
            server.SetupGet(s => s.EndpointAddresses).Returns(template.EndpointAddresses);
            server.SetupGet(s => s.EventManager).Returns(template.EventManager);
            server.SetupGet(s => s.ResourceManager).Returns(template.ResourceManager);
            server.SetupGet(s => s.RequestManager).Returns(template.RequestManager);
            server.SetupGet(s => s.AggregateManager).Returns(template.AggregateManager);
            server.SetupGet(s => s.SessionManager).Returns(template.SessionManager);
            server.SetupGet(s => s.RoleManager).Returns(template.RoleManager);
            server.SetupGet(s => s.IdentityRegistry).Returns(template.IdentityRegistry);
            server.SetupGet(s => s.UserManagement).Returns(template.UserManagement);
            server.SetupGet(s => s.SubscriptionManager).Returns(template.SubscriptionManager);
            server.SetupGet(s => s.MonitoredItemQueueFactory).Returns(template.MonitoredItemQueueFactory);
            server.SetupGet(s => s.SubscriptionStore).Returns(template.SubscriptionStore);
            server.SetupGet(s => s.ServerObject).Returns(template.ServerObject);
            server.SetupGet(s => s.CurrentState).Returns(() => template.CurrentState);
            server.SetupGet(s => s.IsRunning).Returns(() => template.IsRunning);
            server.SetupGet(s => s.Auditing).Returns(() => template.Auditing);
            server.SetupGet(s => s.NodeManager).Returns(() => manager!);
            server.SetupGet(s => s.ServerConfiguration)
                .Returns(() => manager?.ServerNodeManager?.ServerConfiguration);
            server.SetupGet(s => s.NamespaceMetadata)
                .Returns(() => manager?.ServerNodeManager?.NamespaceMetadata);
            server.SetupGet(s => s.ServerNodeManager).Returns(() => manager?.ServerNodeManager!);
            server.SetupGet(s => s.Diagnostics).Returns(() => manager?.ServerNodeManager?.Diagnostics!);
            server.SetupGet(s => s.Capabilities).Returns(() => manager?.ServerNodeManager?.Capabilities!);
            server.SetupGet(s => s.MainNodeManagerFactory)
                .Returns(new MainNodeManagerFactory(configuration, server.Object));
            var systemContext = new ServerSystemContext(server.Object);
            server.SetupGet(s => s.DefaultSystemContext).Returns(systemContext);
            server.SetupGet(s => s.DefaultAuditContext).Returns(systemContext);
            server.Setup(s => s.CreateSystemContext(It.IsAny<ISession>()))
                .Returns((ISession session) => new ServerSystemContext(server.Object, session));
            server.Setup(s => s.UpdateServerDiagnostics(It.IsAny<Action<ServerDiagnosticsSummaryDataType>>()))
                .Callback((Action<ServerDiagnosticsSummaryDataType> update) => template.UpdateServerDiagnostics(update));
            server.Setup(s => s.UpdateServerStatus(It.IsAny<Action<ServerStatusValue>>()))
                .Callback((Action<ServerStatusValue> update) => template.UpdateServerStatus(update));
            server.Setup(s => s.ReportEvent(It.IsAny<IFilterTarget>()))
                .Callback((IFilterTarget notification) => template.ReportEvent(notification));
            server.Setup(s => s.ReportEvent(It.IsAny<ISystemContext>(), It.IsAny<IFilterTarget>()))
                .Callback((ISystemContext context, IFilterTarget notification) =>
                    template.ReportEvent(context, notification));
            server.Setup(s => s.ReportEventAsync(It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                .Returns((IFilterTarget notification, CancellationToken token) =>
                    template.ReportEventAsync(notification, token));
            server.Setup(s => s.ReportEventAsync(
                    It.IsAny<ISystemContext>(), It.IsAny<IFilterTarget>(), It.IsAny<CancellationToken>()))
                .Returns((ISystemContext context, IFilterTarget notification, CancellationToken token) =>
                    template.ReportEventAsync(context, notification, token));
            server.Setup(s => s.ReportAuditEvent(It.IsAny<ISystemContext>(), It.IsAny<AuditEventState>()))
                .Callback((ISystemContext context, AuditEventState notification) =>
                    template.ReportAuditEvent(context, notification));
            configure?.Invoke(server);

            manager = new MasterNodeManager(
                server.Object, configuration,
                additionalAsyncManagers.ToArray());
            return manager;
        }
    }
}
