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
        /// application.</param>
        /// <param name="channelManager">The manager of the channels. The caller owns it. Clients
        /// and Sessions that use the same manager share the channel to an endpoint.</param>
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
                return new SessionlessClient(channel, m_channelFactory.Telemetry, options);
            }
            catch
            {
                channel.Dispose();
                throw;
            }
        }

        private readonly ApplicationConfiguration m_configuration;
        private readonly ChannelManagerSessionFactory m_channelFactory;
    }
}
