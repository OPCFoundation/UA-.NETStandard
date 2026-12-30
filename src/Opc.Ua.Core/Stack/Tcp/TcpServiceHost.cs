// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Creates a new Tcp service host.
    /// </summary>
    /// <remarks>
    /// This class can be used by a transport which
    /// implements the <see cref="ITransportListenerFactory"/>
    /// </remarks>
    public abstract class TcpServiceHost : ITransportListenerFactory
    {
        /// <inheritdoc/>
        public abstract string UriScheme { get; }

        /// <inheritdoc/>
        public abstract ITransportListener Create(ITelemetryContext telemetry);

        /// <summary>
        /// The <c>TransportProfileUri</c> reported on the
        /// <see cref="EndpointDescription"/>s created for the base addresses of
        /// this factory. Defaults to <see cref="Profiles.UaTcpTransport"/>.
        /// </summary>
        protected virtual string TransportProfileUri => Profiles.UaTcpTransport;

        /// <summary>
        /// The name the service host of this factory is registered under.
        /// </summary>
        protected virtual string HostName => "/Tcp";

        /// <summary>
        /// Create a new service host for UA TCP.
        /// </summary>
        public async ValueTask<List<EndpointDescription>> CreateServiceHostAsync(
            ServerBase serverBase,
            IDictionary<string, ServiceHost> hosts,
            ApplicationConfiguration configuration,
            ArrayOf<string> baseAddresses,
            ApplicationDescription serverDescription,
            ArrayOf<ServerSecurityPolicy> securityPolicies,
            ICertificateRegistry serverCertificates,
            ICertificateValidatorEx clientCertificateValidator,
            CancellationToken ct = default)
        {
            // generate a unique host name.
            string hostName = HostName;

            if (hosts.ContainsKey(hostName))
            {
                hostName += Utils.Format("/{0}", hosts.Count);
            }

            // build list of uris.
            var uris = new List<Uri>();
            var endpoints = new List<EndpointDescription>();

            // create the endpoint configuration to use.
            var endpointConfiguration = EndpointConfiguration.Create(configuration);
            string computerName = Utils.GetHostName();

            // create intermediate logger for just this call.
            // This is needed because the binding always requires a default
            // constructor construction. So the telemetry context is not available
            // until we are here.
            ILogger logger = serverBase.MessageContext.Telemetry.CreateLogger<TcpServiceHost>();

            for (int ii = 0; ii < baseAddresses.Count; ii++)
            {
                // UA TCP and HTTPS endpoints support multiple policies.
                if (!baseAddresses[ii].StartsWith(UriScheme, StringComparison.Ordinal))
                {
                    continue;
                }

                var uri = new UriBuilder(baseAddresses[ii]);

                if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    uri.Host = computerName;
                }

                _ = serverCertificates.SendCertificateChain;
                ITransportListener listener = Create(serverBase.MessageContext.Telemetry);
                if (listener != null)
                {
                    var listenerEndpoints = new List<EndpointDescription>();
                    uris.Add(uri.Uri);

                    foreach (ServerSecurityPolicy policy in securityPolicies)
                    {
                        // create the endpoint description.
                        var description = new EndpointDescription
                        {
                            EndpointUrl = uri.ToString(),
                            Server = serverDescription,
                            TransportProfileUri = TransportProfileUri,
                            SecurityMode = policy.SecurityMode,
                            SecurityPolicyUri = policy.SecurityPolicyUri,
                            SecurityLevel = ServerSecurityPolicy.CalculateSecurityLevel(
                                policy.SecurityMode,
                                policy.SecurityPolicyUri,
                                logger)
                        };
                        description.UserIdentityTokens = serverBase.GetUserTokenPolicies(
                            configuration,
                            description);

                        // fail closed: an endpoint whose configured user token policies were
                        // all rejected is not offered with an empty (anonymous) policy list.
                        if (ServerBase.HasNoUsableUserTokenPolicy(configuration, description))
                        {
                            logger.EndpointWithoutUsableUserTokenPolicy(
                                description.SecurityMode,
                                description.EndpointUrl,
                                description.SecurityPolicyUri);
                            continue;
                        }

                        ServerBase.SetServerCertificateInEndpointDescription(
                            description,
                            serverCertificates,
                            checkRequireEncryption: true,
                            serverBase.SecurityPolicyRegistry);

                        listenerEndpoints.Add(description);
                    }

                    await serverBase.CreateServiceHostEndpointAsync(
                        uri.Uri,
                        listenerEndpoints,
                        endpointConfiguration,
                        listener,
                        clientCertificateValidator,
                        ct).ConfigureAwait(false);

                    endpoints.AddRange(listenerEndpoints);
                }
                else if (logger.IsEnabled(LogLevel.Error))
                {
                    logger.TcpServiceHostLogMessage0(uri);
                }
            }

            hosts[hostName] = serverBase.CreateServiceHost(serverBase, [.. uris])!;
            return endpoints;
        }
    }

    /// <summary>
    /// Source-generated log messages for TcpServiceHost.
    /// </summary>
    internal static partial class TcpServiceHostLog
    {
        [LoggerMessage(EventId = CoreEventIds.TcpServiceHost + 0, Level = LogLevel.Error,
            Message = "Failed to create endpoint {Uri} because the transport profile is unsupported.")]
        public static partial void TcpServiceHostLogMessage0(
            this ILogger logger,
            [NetworkAddress] global::System.UriBuilder uri);
    }

}
