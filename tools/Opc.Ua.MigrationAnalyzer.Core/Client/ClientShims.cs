// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua
{
    /// <summary>
    /// Migration shims for the <see cref="DiscoveryClient"/> members removed
    /// in 2.1.
    /// </summary>
    public static class DiscoveryClientShims
    {
        private const string kTelemetry = MigrationShim.Removed +
            "Use CreateAsync with telemetry parameter instead." + MigrationShim.Guide;
        private const string kCreate = MigrationShim.Removed + "Use CreateAsync instead." +
            MigrationShim.Guide;

        extension(DiscoveryClient)
        {
            /// <summary>
            /// Creates a discovery client for a URL.
            /// </summary>
            [Obsolete(kTelemetry)]
            public static DiscoveryClient Create(Uri discoveryUrl)
            {
                return MigrationShim.Wait(DiscoveryClient.CreateAsync(
                    discoveryUrl,
                    null,
                    MigrationShim.Telemetry));
            }

            /// <summary>
            /// Creates a discovery client for a URL.
            /// </summary>
            [Obsolete(kTelemetry)]
            public static DiscoveryClient Create(
                Uri discoveryUrl,
                EndpointConfiguration configuration)
            {
                return MigrationShim.Wait(DiscoveryClient.CreateAsync(
                    discoveryUrl,
                    configuration,
                    MigrationShim.Telemetry));
            }

            /// <summary>
            /// Creates a discovery client for a reverse connection.
            /// </summary>
            [Obsolete(kTelemetry)]
            public static DiscoveryClient Create(
                ITransportWaitingConnection connection,
                EndpointConfiguration configuration)
            {
                return MigrationShim.Wait(DiscoveryClient.CreateAsync(
                    connection,
                    configuration,
                    MigrationShim.Telemetry));
            }

            /// <summary>
            /// Creates a discovery client for a URL.
            /// </summary>
            [Obsolete(kCreate)]
            public static DiscoveryClient Create(
                ApplicationConfiguration application,
                Uri discoveryUrl)
            {
                return MigrationShim.Wait(DiscoveryClient.CreateAsync(application, discoveryUrl));
            }

            /// <summary>
            /// Creates a discovery client for a URL.
            /// </summary>
            [Obsolete(kCreate)]
            public static DiscoveryClient Create(
                ApplicationConfiguration application,
                Uri discoveryUrl,
                EndpointConfiguration configuration)
            {
                return MigrationShim.Wait(DiscoveryClient.CreateAsync(
                    application,
                    discoveryUrl,
                    configuration));
            }

            /// <summary>
            /// Creates a discovery client for a reverse connection.
            /// </summary>
            [Obsolete(kCreate)]
            public static DiscoveryClient Create(
                ApplicationConfiguration application,
                ITransportWaitingConnection connection,
                EndpointConfiguration configuration)
            {
                return MigrationShim.Wait(DiscoveryClient.CreateAsync(
                    application,
                    connection,
                    configuration));
            }

            /// <summary>
            /// Creates a discovery client for a URL.
            /// </summary>
            [Obsolete(kCreate)]
            public static DiscoveryClient Create(
                Uri discoveryUrl,
                EndpointConfiguration? endpointConfiguration,
                ApplicationConfiguration applicationConfiguration)
            {
                return MigrationShim.Wait(DiscoveryClient.CreateAsync(
                    discoveryUrl,
                    endpointConfiguration,
                    applicationConfiguration));
            }
        }

        extension(DiscoveryClient client)
        {
            /// <summary>
            /// Returns the endpoints of the server, with the endpoint URLs
            /// patched to the URL used to connect.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use GetEndpointsAsync instead." + MigrationShim.Guide)]
            public ArrayOf<EndpointDescription> GetEndpoints(ArrayOf<string> profileUris)
            {
                return MigrationShim.Wait(client.GetEndpointsAsync(profileUris));
            }

            /// <summary>
            /// Returns the servers known to the discovery server.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use FindServersAsync instead." + MigrationShim.Guide)]
            public ArrayOf<ApplicationDescription> FindServers(ArrayOf<string> serverUris)
            {
                return MigrationShim.Wait(client.FindServersAsync(serverUris));
            }

            /// <summary>
            /// Returns the servers known to the discovery server on the network.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use FindServersOnNetworkAsync instead." +
                MigrationShim.Guide)]
            public ArrayOf<ServerOnNetwork> FindServersOnNetwork(
                uint startingRecordId,
                uint maxRecordsToReturn,
                ArrayOf<string> serverCapabilityFilter,
                out DateTimeUtc lastCounterResetTime)
            {
                (ArrayOf<ServerOnNetwork> servers, DateTimeUtc resetTime) = MigrationShim.Wait(
                    client.FindServersOnNetworkAsync(
                        startingRecordId,
                        maxRecordsToReturn,
                        serverCapabilityFilter));
                lastCounterResetTime = resetTime;
                return servers;
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="UaChannelBase"/> members removed
    /// in 2.1.
    /// </summary>
    public static class UaChannelBaseShims
    {
        private const string kCreate = MigrationShim.Removed +
            "Use ClientChannelFactory.CreateChannelAsync instead" + MigrationShim.Guide;

        extension(UaChannelBase)
        {
            /// <summary>
            /// Creates a binary channel over a reverse connection.
            /// </summary>
            [Obsolete(kCreate)]
            public static ITransportChannel CreateUaBinaryChannel(
                ApplicationConfiguration configuration,
                ITransportWaitingConnection connection,
                EndpointDescription description,
                EndpointConfiguration endpointConfiguration,
                Certificate? clientCertificate,
                CertificateCollection? clientCertificateChain,
                IServiceMessageContext messageContext)
            {
                return MigrationShim.Wait(UaChannelBase.CreateUaBinaryChannelAsync(
                    configuration,
                    connection,
                    description,
                    endpointConfiguration,
                    clientCertificate,
                    clientCertificateChain,
                    messageContext));
            }

            /// <summary>
            /// Creates a binary channel.
            /// </summary>
            [Obsolete(kCreate)]
            public static ITransportChannel CreateUaBinaryChannel(
                ApplicationConfiguration configuration,
                EndpointDescription description,
                EndpointConfiguration endpointConfiguration,
                Certificate? clientCertificate,
                IServiceMessageContext messageContext)
            {
                return MigrationShim.Wait(UaChannelBase.CreateUaBinaryChannelAsync(
                    configuration,
                    description,
                    endpointConfiguration,
                    clientCertificate,
                    messageContext));
            }

            /// <summary>
            /// Creates a binary channel.
            /// </summary>
            [Obsolete(kCreate)]
            public static ITransportChannel CreateUaBinaryChannel(
                ApplicationConfiguration configuration,
                EndpointDescription description,
                EndpointConfiguration endpointConfiguration,
                Certificate? clientCertificate,
                CertificateCollection? clientCertificateChain,
                IServiceMessageContext messageContext)
            {
                return MigrationShim.Wait(UaChannelBase.CreateUaBinaryChannelAsync(
                    configuration,
                    description,
                    endpointConfiguration,
                    clientCertificate,
                    clientCertificateChain,
                    messageContext));
            }
        }
    }
}

namespace Opc.Ua.Client
{
    /// <summary>
    /// Migration shims for the <see cref="CoreClientUtils"/> members removed
    /// in 2.1.
    /// </summary>
    public static class CoreClientUtilsShims
    {
        private const string kDiscover = MigrationShim.Removed + "Use DiscoverServersAsync instead." +
            MigrationShim.Guide;
        private const string kSelect = MigrationShim.Removed + "Use SelectEndpointAsync instead." +
            MigrationShim.Guide;
        private const string kTelemetry = MigrationShim.Removed +
            "Use SelectEndpointAsync with ITelemetryContext parameter instead." + MigrationShim.Guide;

        extension(CoreClientUtils)
        {
            /// <summary>
            /// Discovers the servers on the local machine.
            /// </summary>
            [Obsolete(kDiscover)]
            public static IList<string> DiscoverServers(ApplicationConfiguration configuration)
            {
                return MigrationShim.Wait(CoreClientUtils.DiscoverServersAsync(
                    configuration,
                    CoreClientUtils.DefaultDiscoverTimeout,
                    MigrationShim.Telemetry!));
            }

            /// <summary>
            /// Discovers the servers on the local machine.
            /// </summary>
            [Obsolete(kDiscover)]
            public static IList<string> DiscoverServers(
                ApplicationConfiguration configuration,
                int discoverTimeout)
            {
                return MigrationShim.Wait(CoreClientUtils.DiscoverServersAsync(
                    configuration,
                    discoverTimeout,
                    MigrationShim.Telemetry!));
            }

            /// <summary>
            /// Selects the best endpoint of a server on a reverse connection.
            /// </summary>
            [Obsolete(kSelect)]
            public static EndpointDescription? SelectEndpoint(
                ApplicationConfiguration application,
                ITransportWaitingConnection connection,
                bool useSecurity)
            {
                return MigrationShim.Wait(CoreClientUtils.SelectEndpointAsync(
                    application,
                    connection,
                    useSecurity,
                    CoreClientUtils.DefaultDiscoverTimeout,
                    MigrationShim.Telemetry!));
            }

            /// <summary>
            /// Selects the best endpoint of a server on a reverse connection.
            /// </summary>
            [Obsolete(kSelect)]
            public static EndpointDescription? SelectEndpoint(
                ApplicationConfiguration application,
                ITransportWaitingConnection connection,
                bool useSecurity,
                int discoverTimeout)
            {
                return MigrationShim.Wait(CoreClientUtils.SelectEndpointAsync(
                    application,
                    connection,
                    useSecurity,
                    discoverTimeout,
                    MigrationShim.Telemetry!));
            }

            /// <summary>
            /// Selects the best endpoint of a server.
            /// </summary>
            [Obsolete(kSelect)]
            public static EndpointDescription? SelectEndpoint(
                ApplicationConfiguration application,
                string discoveryUrl,
                bool useSecurity)
            {
                return MigrationShim.Wait(CoreClientUtils.SelectEndpointAsync(
                    application,
                    discoveryUrl,
                    useSecurity,
                    CoreClientUtils.DefaultDiscoverTimeout,
                    MigrationShim.Telemetry!));
            }

            /// <summary>
            /// Selects the best endpoint of a server.
            /// </summary>
            [Obsolete(kSelect)]
            public static EndpointDescription? SelectEndpoint(
                ApplicationConfiguration application,
                string discoveryUrl,
                bool useSecurity,
                int discoverTimeout)
            {
                return MigrationShim.Wait(CoreClientUtils.SelectEndpointAsync(
                    application,
                    discoveryUrl,
                    useSecurity,
                    discoverTimeout,
                    MigrationShim.Telemetry!));
            }

            /// <summary>
            /// Selects the best endpoint of a server on a reverse connection.
            /// </summary>
            [Obsolete(kTelemetry)]
            public static ValueTask<EndpointDescription?> SelectEndpointAsync(
                ApplicationConfiguration application,
                ITransportWaitingConnection connection,
                bool useSecurity,
                CancellationToken ct = default)
            {
                return CoreClientUtils.SelectEndpointAsync(
                    application,
                    connection,
                    useSecurity,
                    CoreClientUtils.DefaultDiscoverTimeout,
                    MigrationShim.Telemetry!,
                    ct);
            }

            /// <summary>
            /// Selects the best endpoint of a server on a reverse connection.
            /// </summary>
            [Obsolete(kTelemetry)]
            public static ValueTask<EndpointDescription?> SelectEndpointAsync(
                ApplicationConfiguration application,
                ITransportWaitingConnection connection,
                bool useSecurity,
                int discoverTimeout,
                CancellationToken ct = default)
            {
                return CoreClientUtils.SelectEndpointAsync(
                    application,
                    connection,
                    useSecurity,
                    discoverTimeout,
                    MigrationShim.Telemetry!,
                    ct);
            }

            /// <summary>
            /// Selects the best endpoint of a server.
            /// </summary>
            [Obsolete(kTelemetry)]
            public static ValueTask<EndpointDescription?> SelectEndpointAsync(
                ApplicationConfiguration application,
                string discoveryUrl,
                bool useSecurity,
                int discoverTimeout,
                CancellationToken ct = default)
            {
                return CoreClientUtils.SelectEndpointAsync(
                    application,
                    discoveryUrl,
                    useSecurity,
                    discoverTimeout,
                    MigrationShim.Telemetry!,
                    ct);
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="Browser"/> members removed in 2.1.
    /// </summary>
    public static class BrowserShims
    {
        extension(Browser browser)
        {
            /// <summary>
            /// Browses the references of a node.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use BrowseAsync(NodeId) instead." + MigrationShim.Guide)]
            public ArrayOf<ReferenceDescription> Browse(NodeId nodeId)
            {
                return MigrationShim.Wait(browser.BrowseAsync(nodeId));
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="DefaultSessionFactory"/> members
    /// removed in 2.1.
    /// </summary>
    public static class DefaultSessionFactoryShims
    {
        private static readonly Lazy<DefaultSessionFactory> s_instance =
            new(() => new DefaultSessionFactory(MigrationShim.Telemetry!), true);

        extension(DefaultSessionFactory)
        {
            /// <summary>
            /// A process-wide session factory, created on first use with
            /// <see cref="MigrationShim.Telemetry"/>.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use new DefaultSessionFactory(ITelemetryContext) instead." +
                MigrationShim.Guide)]
            public static DefaultSessionFactory Instance => s_instance.Value;
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="ReverseConnectManager"/> members
    /// removed in 2.1.
    /// </summary>
    public static class ReverseConnectManagerShims
    {
        extension(ReverseConnectManager manager)
        {
            /// <summary>
            /// Starts the reverse connect service, blocking until it has
            /// started.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use StartServiceAsync(ApplicationConfiguration, CancellationToken) instead." +
                MigrationShim.Guide)]
            public void StartService(ApplicationConfiguration configuration)
            {
                // Run off any captured synchronization context, as 2.0 did.
                Task.Run(() => manager.StartServiceAsync(configuration)).GetAwaiter().GetResult();
            }

            /// <summary>
            /// Starts the reverse connect service, blocking until it has
            /// started.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use StartServiceAsync(ReverseConnectClientConfiguration, CancellationToken) instead." +
                MigrationShim.Guide)]
            public void StartService(ReverseConnectClientConfiguration configuration)
            {
                Task.Run(() => manager.StartServiceAsync(configuration)).GetAwaiter().GetResult();
            }

            /// <summary>
            /// Waits for a reverse connection of a server.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use WaitForConnectionAsync instead." + MigrationShim.Guide)]
            public Task<ITransportWaitingConnection> WaitForConnection(
                Uri endpointUrl,
                string serverUri,
                CancellationToken ct = default)
            {
                return manager.WaitForConnectionAsync(endpointUrl, serverUri, ct);
            }

            /// <summary>
            /// Registers a callback for reverse connections of a server,
            /// blocking until it is registered.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use RegisterWaitingConnectionAsync instead." +
                MigrationShim.Guide)]
            public int RegisterWaitingConnection(
                Uri endpointUrl,
                string? serverUri,
                EventHandler<ConnectionWaitingEventArgs> onConnectionWaiting,
                ReverseConnectManager.ReverseConnectStrategy reverseConnectStrategy)
            {
                return Task.Run(() => manager.RegisterWaitingConnectionAsync(
                    endpointUrl,
                    serverUri,
                    onConnectionWaiting,
                    reverseConnectStrategy)).GetAwaiter().GetResult();
            }
        }
    }
}
