// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Opc.Ua.Server.AliasNames;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The factory that creates the node managers every server has: the server node manager,
    /// which owns namespace 0 and hosts the server configuration, and the core node manager.
    /// </summary>
    public class MainNodeManagerFactory : IMainNodeManagerFactory
    {
        /// <summary>
        /// Creates a factory whose server configuration uses the default push collaborators.
        /// </summary>
        public MainNodeManagerFactory(
            ApplicationConfiguration applicationConfiguration,
            IServerInternal server)
            : this(applicationConfiguration, server, pushConfiguration: null, aliasNameOptions: null)
        {
        }

        /// <summary>
        /// Creates a factory with explicit push configuration collaborators and alias-name options.
        /// </summary>
        /// <param name="applicationConfiguration">The application configuration.</param>
        /// <param name="server">The server.</param>
        /// <param name="pushConfiguration">
        /// The push configuration collaborators, or <see langword="null"/> to use the defaults.
        /// </param>
        /// <param name="aliasNameOptions">
        /// The alias-name address-space options, or <see langword="null"/> to leave materialization disabled.
        /// </param>
        public MainNodeManagerFactory(
            ApplicationConfiguration applicationConfiguration,
            IServerInternal server,
            PushConfigurationDependencies? pushConfiguration,
            AliasNameServerOptions? aliasNameOptions)
        {
            m_applicationConfiguration = applicationConfiguration;
            m_server = server;
            m_pushConfiguration = pushConfiguration ?? new PushConfigurationDependencies();
            m_aliasNameOptions = aliasNameOptions;
        }

        /// <inheritdoc/>
        public IDiagnosticsNodeManager CreateServerNodeManager()
        {
            return new DiagnosticsNodeManager(
                m_server,
                m_applicationConfiguration,
                m_server.Telemetry.CreateLogger<DiagnosticsNodeManager>(),
                timeProvider: null,
                m_aliasNameOptions,
                m_pushConfiguration);
        }

        /// <inheritdoc/>
        public ICoreNodeManager CreateCoreNodeManager(ushort dynamicNamespaceIndex)
        {
            return new CoreNodeManager(m_server, m_applicationConfiguration, dynamicNamespaceIndex);
        }

        private readonly ApplicationConfiguration m_applicationConfiguration;
        private readonly IServerInternal m_server;
        private readonly PushConfigurationDependencies m_pushConfiguration;
        private readonly AliasNameServerOptions? m_aliasNameOptions;
    }
}
