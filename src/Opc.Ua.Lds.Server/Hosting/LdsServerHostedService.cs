// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Opc.Ua.Bindings;
using Opc.Ua.Configuration;
using Opc.Ua.Redaction;

namespace Opc.Ua.Lds.Server.Hosting
{
    /// <summary>
    /// <see cref="BackgroundService"/> that hosts an OPC UA
    /// <see cref="LdsServer"/> within a .NET Generic Host. Owns the
    /// <see cref="IApplicationInstance"/> lifetime, builds the configuration
    /// from <see cref="LdsServerOptions"/>, and starts an LDS that derives
    /// from <c>DiscoveryServerBase</c>. When
    /// <see cref="LdsServerOptions.EnableMulticast"/> is set, the LDS-ME
    /// multicast layer is attached via <see cref="LdsServer.MulticastFactory"/>
    /// so it starts and stops with the server.
    /// </summary>
    internal sealed class LdsServerHostedService : BackgroundService, IServerStartupHost
    {
        private readonly LdsServerOptions m_options;
        private readonly ITelemetryContext m_telemetry;
        private readonly IApplicationInstanceFactory m_applicationFactory;
        private readonly IRegisteredServerStore m_store;
        private readonly ILdsMulticastDiscoveryFactory? m_multicastFactory;
        private readonly ITransportBindingRegistry? m_transportBindings;
        private readonly ILogger<LdsServerHostedService> m_logger;
        private readonly ServerStartupOrchestrator m_orchestrator;
        private LdsServer? m_server;
        private IDisposable? m_pruneTimer;

        public LdsServerHostedService(
            IOptions<LdsServerOptions> options,
            ITelemetryContext telemetry,
            IApplicationInstanceFactory applicationFactory,
            IRegisteredServerStore store,
            ILogger<LdsServerHostedService> logger,
            ILdsMulticastDiscoveryFactory? multicastFactory = null,
            ITransportBindingRegistry? transportBindings = null)
        {
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            m_options = options.Value ?? throw new ArgumentNullException(nameof(options));
            m_telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
            m_applicationFactory = applicationFactory ?? throw new ArgumentNullException(nameof(applicationFactory));
            m_store = store ?? throw new ArgumentNullException(nameof(store));
            m_logger = logger ?? throw new ArgumentNullException(nameof(logger));
            m_multicastFactory = multicastFactory;
            m_transportBindings = transportBindings;
            m_orchestrator = new ServerStartupOrchestrator(this);
        }

        /// <inheritdoc/>
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            return m_orchestrator.RunWithFailureCleanupAsync(DisposeServer, stoppingToken);
        }

        /// <inheritdoc/>
        bool IServerStartupHost.OwnsApplication => true;

        /// <summary>
        /// The LDS has no startup tasks, so it serves clients as soon as it is started.
        /// </summary>
        bool IServerStartupHost.ServeClientsDuringStartupTasks => true;

        /// <inheritdoc/>
        IApplicationInstance IServerStartupHost.CreateApplication()
        {
            return m_applicationFactory.Create(m_telemetry);
        }

        /// <inheritdoc/>
        async ValueTask IServerStartupHost.ConfigureApplicationAsync(
            IApplicationInstance application,
            CancellationToken ct)
        {
            HostedApplicationIdentity identity = GetIdentity(m_options, m_logger);
            application.ApplicationName = identity.ApplicationName;
            // Build the configuration as a regular Server (the
            // ApplicationConfigurationBuilder rejects DiscoveryServer in
            // AsServer); we promote to DiscoveryServer after CreateAsync
            // so the LDS is correctly advertised per OPC 10000-12.
            application.ApplicationType = ApplicationType.Server;

            IApplicationConfigurationBuilderServerSelected serverBuilder = application
                .Build(m_options.ApplicationUri, m_options.ProductUri)
                .AsServer([.. m_options.EndpointUrls]);

            foreach (string capability in m_options.ServerCapabilities)
            {
                if (!string.IsNullOrEmpty(capability))
                {
                    serverBuilder = (IApplicationConfigurationBuilderServerSelected)
                        serverBuilder.AddServerCapabilities(capability);
                }
            }

            IApplicationConfigurationBuilderServerOptions optionsBuilder = serverBuilder;
            if (m_options.ReverseConnect is ReverseConnectServerConfiguration reverseConnect)
            {
                optionsBuilder = optionsBuilder.SetReverseConnect(reverseConnect);
            }

            m_options.ConfigureBuilder?.Invoke(serverBuilder);

            ApplicationConfiguration configuration = await optionsBuilder
                .AddSecurityConfiguration(identity.CreateCertificates(), identity.PkiRoot)
                .SetAutoAcceptUntrustedCertificates(m_options.AutoAcceptUntrustedCertificates)
                .CreateAsync(ct)
                .ConfigureAwait(false);

            // Promote to DiscoveryServer per OPC 10000-12 Part 12 so the
            // LDS self-describes correctly to peers (FindServers, mDNS).
            configuration.ApplicationType = ApplicationType.DiscoveryServer;
            application.ApplicationType = ApplicationType.DiscoveryServer;
        }

        /// <inheritdoc/>
        ValueTask<bool> IServerStartupHost.CheckApplicationCertificatesAsync(
            IApplicationInstance application,
            ApplicationConfiguration configuration,
            CancellationToken ct)
        {
            return ServerStartupOrchestrator.CheckOwnCertificatesAsync(application, ct);
        }

        /// <inheritdoc/>
        ServerBase IServerStartupHost.CreateServer(
            IApplicationInstance application,
            ApplicationConfiguration configuration,
            CancellationToken ct)
        {
            m_server = new LdsServer(m_telemetry, m_store);

            if (m_transportBindings != null)
            {
                m_server.TransportBindings = m_transportBindings;
            }

            if (m_options.EnableMulticast)
            {
                ILdsMulticastDiscoveryFactory factory = m_multicastFactory
                    ?? new DefaultLdsMulticastDiscoveryFactory(m_telemetry, m_options.MulticastLoopbackOnly);
                m_server.MulticastFactory = factory.Create;
            }

            if (m_store is RegisteredServerStore store)
            {
                m_pruneTimer = store.AcquirePruneTimer();
            }
            else
            {
                m_store.StartPruneTimer();
            }
            return m_server;
        }

        /// <inheritdoc/>
        ValueTask IServerStartupHost.OnServerStartedAsync(CancellationToken ct)
        {
            return default;
        }

        /// <inheritdoc/>
        IEnumerable<string> IServerStartupHost.GetListenEndpointUrls(ApplicationConfiguration configuration)
        {
            return m_options.EndpointUrls;
        }

        /// <inheritdoc/>
        void IServerStartupHost.LogListening(string endpointUrl)
        {
            m_logger.OpcUaLdsListening(endpointUrl);
        }

        /// <inheritdoc/>
        void IServerStartupHost.LogStopping()
        {
            m_logger.StoppingOpcUaLds();
        }

        /// <inheritdoc/>
        void IServerStartupHost.LogStopFailed(Exception exception)
        {
            m_logger.ErrorWhileStoppingOpcUaLds(exception);
        }

        /// <summary>
        /// The file that keeps the registrations with a semaphore file.
        /// </summary>
        internal static string GetRegistrationStorePath(LdsServerOptions options)
        {
            string path = string.IsNullOrEmpty(options.RegistrationStorePath)
                ? Path.Combine(GetIdentity(options, logger: null).PkiRoot, "registrations.json")
                : options.RegistrationStorePath;
            return Utils.ReplaceSpecialFolderNames(path) ?? path;
        }

        private static HostedApplicationIdentity GetIdentity(LdsServerOptions options, ILogger? logger)
        {
            return new HostedApplicationIdentity(
                options.ApplicationName,
                "LdsServer",
                options.PkiRoot,
                options.SubjectName,
                logger);
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);

            await m_orchestrator.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        public override void Dispose()
        {
            if (m_orchestrator.TryBeginServerDisposal(DisposeServer))
            {
                try
                {
                    DisposeServer();
                }
                finally
                {
                    m_orchestrator.EndServerDisposal();
                }
            }
            base.Dispose();
        }

        /// <summary>
        /// Disposes the server, after a failed startup or with this service.
        /// </summary>
        private void DisposeServer()
        {
            // The container owns the store, so only the use of its timer ends here.
            // A custom store has no way to stop it before the container disposes the store.
            m_pruneTimer?.Dispose();
            m_pruneTimer = null;
            m_server?.Dispose();
            m_server = null;
        }
    }

    internal sealed class DefaultLdsMulticastDiscoveryFactory : ILdsMulticastDiscoveryFactory
    {
        private readonly ITelemetryContext m_telemetry;
        private readonly bool m_loopbackOnly;

        public DefaultLdsMulticastDiscoveryFactory(ITelemetryContext telemetry, bool loopbackOnly)
        {
            m_telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
            m_loopbackOnly = loopbackOnly;
        }

        public IMulticastDiscovery Create(LdsServer server)
        {
            if (server is null)
            {
                throw new ArgumentNullException(nameof(server));
            }

            ILogger multicastLogger = m_telemetry.CreateLogger<MulticastDiscovery>();
            return new MulticastDiscovery(
                server.RegistrationStore,
                loopbackOnly: m_loopbackOnly,
                logger: multicastLogger);
        }
    }

    internal static partial class LdsServerHostedServiceLog
    {
        [LoggerMessage(EventId = LdsServerEventIds.LdsServerHostedService + 0, Level = LogLevel.Information,
            Message = "OPC UA LDS listening at {Endpoint}.")]
        public static partial void OpcUaLdsListening(this ILogger logger, [NetworkAddress] string endpoint);

        [LoggerMessage(EventId = LdsServerEventIds.LdsServerHostedService + 1, Level = LogLevel.Information,
            Message = "Stopping OPC UA LDS...")]
        public static partial void StoppingOpcUaLds(this ILogger logger);

        [LoggerMessage(EventId = LdsServerEventIds.LdsServerHostedService + 2, Level = LogLevel.Warning,
            Message = "Error while stopping OPC UA LDS.")]
        public static partial void ErrorWhileStoppingOpcUaLds(this ILogger logger, Exception ex);
    }
}
