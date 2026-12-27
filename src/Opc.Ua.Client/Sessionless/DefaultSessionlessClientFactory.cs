// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Connects session-less clients with the configuration and the
    /// <see cref="IClientChannelManager"/> of the service container.
    /// </summary>
    internal sealed class DefaultSessionlessClientFactory : ISessionlessClientFactory
    {
        /// <summary>
        /// Creates the factory.
        /// </summary>
        public DefaultSessionlessClientFactory(IServiceProvider serviceProvider)
        {
            m_serviceProvider = serviceProvider;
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

            OpcUaClientOptions clientOptions = m_serviceProvider.GetRequiredService<OpcUaClientOptions>();
            if (clientOptions.ConfigurationProvider != null)
            {
                // the channel manager needs the configuration, which may not be loaded yet
                ApplicationConfiguration configuration = await clientOptions
                    .ConfigurationProvider.GetAsync(ct).ConfigureAwait(false);
                clientOptions.Configuration ??= configuration;
            }

            var factory = new SessionlessClientFactory(
                clientOptions.Configuration
                    ?? throw new InvalidOperationException(
                        "OpcUaClientOptions.Configuration is required to connect a session-less client."),
                m_serviceProvider.GetRequiredService<IClientChannelManager>(),
                m_serviceProvider.GetRequiredService<ITelemetryContext>());
            return await factory.CreateAsync(endpoint, options, checkDomain, ct).ConfigureAwait(false);
        }

        private readonly IServiceProvider m_serviceProvider;
    }
}
