// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Connects session-less clients over the channels of an <see cref="IClientChannelManager"/>.
    /// </summary>
    public sealed class SessionlessClientFactory : ISessionlessClientFactory
    {
        /// <summary>
        /// Creates the factory.
        /// </summary>
        /// <param name="configuration">The configuration with the certificates of the client
        /// application. An encrypted endpoint needs one with a CertificateManager.</param>
        /// <param name="channelManager">The manager of the channels. The caller owns it. Clients
        /// and Sessions that use the same manager share the channel to an endpoint. Its
        /// configuration needs a CertificateManager as well.</param>
        /// <param name="telemetry">The telemetry context.</param>
        /// <exception cref="ArgumentNullException">A parameter is <c>null</c>.</exception>
        public SessionlessClientFactory(
            ApplicationConfiguration configuration,
            IClientChannelManager channelManager,
            ITelemetryContext telemetry)
        {
            m_configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            m_channelFactory = new ChannelManagerSessionFactory(channelManager, telemetry)
            {
                // an access token must not go to another Server
                RequiresHostNameCheck = true
            };
        }

        /// <inheritdoc/>
        public async Task<SessionlessClient> CreateAsync(
            ConfiguredEndpoint endpoint,
            SessionlessInvokeOptions? options = null,
            bool checkDomain = true,
            CancellationToken ct = default)
        {
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            ITransportChannel channel = await m_channelFactory.CreateChannelAsync(
                m_configuration,
                connection: null,
                endpoint,
                endpoint.UpdateBeforeConnect,
                checkDomain,
                ct).ConfigureAwait(false);
            try
            {
                if (SessionlessInvokeChannel.IsEncrypted(channel.EndpointDescription))
                {
                    RequireServerAuthentication(channel);
                }
                return new SessionlessClient(channel, m_channelFactory.Telemetry, options);
            }
            catch
            {
                channel.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Makes sure that the channel checks whether the certificate of the Server is trusted. It
        /// does with every handshake if it was opened with a CertificateManager. Otherwise some
        /// channels accept every certificate and leave the check to a Session, which a session-less
        /// client does not have. A channel can be older than the CertificateManager of the
        /// configuration, and can be replaced later, so the lease checks the one it uses.
        /// </summary>
        /// <exception cref="ServiceResultException">Nothing authenticates the Server.</exception>
        private void RequireServerAuthentication(ITransportChannel channel)
        {
            if (m_configuration.CertificateManager == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The configuration has no CertificateManager to authenticate the Server at {0}.",
                    channel.EndpointDescription.EndpointUrl!);
            }
            (channel as ManagedTransportChannelLease)?.RequireCertificateValidator();
        }

        private readonly ApplicationConfiguration m_configuration;
        private readonly ChannelManagerSessionFactory m_channelFactory;
    }
}
