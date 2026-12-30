// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server.AliasNames;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The 2.0.3 configuration node manager, restored as a
    /// <see cref="ServerNodeManager"/> that hosts the Part 12 server
    /// configuration.
    /// </summary>
    /// <remarks>
    /// The constructors keep their 2.0.3 shapes and pass the push
    /// collaborators to the <see cref="ServerNodeManager"/> as
    /// <see cref="PushConfigurationDependencies"/>. The members of the 2.0.3
    /// <c>IConfigurationNodeManager</c> interface forward to
    /// <see cref="ServerNodeManager.ServerConfiguration"/> and
    /// <see cref="ServerNodeManager.NamespaceMetadata"/>.
    /// </remarks>
    [Obsolete(MigrationShim.Removed +
        "Derive from ServerNodeManager and pass PushConfigurationDependencies " +
        "(Coordinator, PendingKeyStore, KeyGenerator, TrustListEffectHandler, Options)." +
        MigrationShim.ServerNodeManagerGuide)]
    public class ConfigurationNodeManager : DiagnosticsNodeManager
    {
        /// <summary>
        /// Initializes the configuration and diagnostics manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        public ConfigurationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
            : this(server, configuration, server.Telemetry.CreateLogger<ConfigurationNodeManager>(), timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes the configuration and diagnostics manager.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        public ConfigurationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger)
            : this(server, configuration, logger, timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes the configuration and diagnostics manager with an
        /// explicit <see cref="TimeProvider"/>.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">The time provider, or
        /// <see langword="null"/> for the server's.</param>
        public ConfigurationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            TimeProvider? timeProvider)
            : this(server, configuration, logger, timeProvider, coordinator: null, pendingKeyStore: null)
        {
        }

        /// <summary>
        /// Initializes the configuration and diagnostics manager with
        /// explicit PushManagement collaborators.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">The time provider, or
        /// <see langword="null"/> for the server's.</param>
        /// <param name="coordinator">The transaction coordinator, or
        /// <see langword="null"/> for the default.</param>
        /// <param name="pendingKeyStore">The pending key store, or
        /// <see langword="null"/> for the default.</param>
        /// <param name="keyGenerator">The key generator, or
        /// <see langword="null"/> for the default.</param>
        /// <param name="trustListEffectHandler">The TrustList effect handler,
        /// or <see langword="null"/> for the default.</param>
        /// <param name="serverConfigurationOptions">The optional
        /// ServerConfiguration surface, or <see langword="null"/>.</param>
        public ConfigurationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            TimeProvider? timeProvider,
            IPushConfigurationTransactionCoordinator? coordinator,
            IPendingCertificateKeyStore? pendingKeyStore,
            IPushCertificateKeyGenerator? keyGenerator = null,
            IPushConfigurationTrustListEffectHandler? trustListEffectHandler = null,
            ServerConfigurationOptions? serverConfigurationOptions = null)
            : this(
                server,
                configuration,
                logger,
                timeProvider,
                coordinator,
                pendingKeyStore,
                keyGenerator,
                trustListEffectHandler,
                serverConfigurationOptions,
                aliasNameOptions: null)
        {
        }

        /// <summary>
        /// Initializes the configuration and diagnostics manager with
        /// explicit PushManagement collaborators and alias-name options.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="timeProvider">The time provider, or
        /// <see langword="null"/> for the server's.</param>
        /// <param name="coordinator">The transaction coordinator, or
        /// <see langword="null"/> for the default.</param>
        /// <param name="pendingKeyStore">The pending key store, or
        /// <see langword="null"/> for the default.</param>
        /// <param name="keyGenerator">The key generator, or
        /// <see langword="null"/> for the default.</param>
        /// <param name="trustListEffectHandler">The TrustList effect handler,
        /// or <see langword="null"/> for the default.</param>
        /// <param name="serverConfigurationOptions">The optional
        /// ServerConfiguration surface, or <see langword="null"/>.</param>
        /// <param name="aliasNameOptions">The alias-name options, or
        /// <see langword="null"/> to leave materialization disabled.</param>
        public ConfigurationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ILogger logger,
            TimeProvider? timeProvider,
            IPushConfigurationTransactionCoordinator? coordinator,
            IPendingCertificateKeyStore? pendingKeyStore,
            IPushCertificateKeyGenerator? keyGenerator,
            IPushConfigurationTrustListEffectHandler? trustListEffectHandler,
            ServerConfigurationOptions? serverConfigurationOptions,
            AliasNameServerOptions? aliasNameOptions)
            : base(
                server,
                configuration,
                logger,
                timeProvider,
                aliasNameOptions,
                new PushConfigurationDependencies
                {
                    Coordinator = coordinator,
                    PendingKeyStore = pendingKeyStore,
                    KeyGenerator = keyGenerator,
                    TrustListEffectHandler = trustListEffectHandler,
                    Options = serverConfigurationOptions
                })
        {
        }

        /// <summary>
        /// Raised when the default permissions of a namespace change.
        /// </summary>
        [Obsolete(kNamespaceMetadata)]
        public event EventHandler DefaultPermissionsChanged
        {
            add => ServerNodeManagerShims.NamespaceMetadata(this).DefaultPermissionsChanged += value;
            remove => ServerNodeManagerShims.NamespaceMetadata(this).DefaultPermissionsChanged -= value;
        }

        /// <summary>
        /// Creates the namespace metadata object of a namespace.
        /// </summary>
        /// <param name="namespaceUri">The namespace URI.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        [Obsolete(kNamespaceMetadata)]
        public ValueTask<NamespaceMetadataState?> CreateNamespaceMetadataStateAsync(
            string namespaceUri,
            CancellationToken cancellationToken = default)
        {
            return ServerNodeManagerShims.NamespaceMetadata(this).CreateNamespaceMetadataStateAsync(
                namespaceUri, cancellationToken);
        }

        /// <summary>
        /// Returns the namespace metadata object of a namespace.
        /// </summary>
        /// <param name="namespaceUri">The namespace URI.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        [Obsolete(kNamespaceMetadata)]
        public ValueTask<NamespaceMetadataState?> GetNamespaceMetadataStateAsync(
            string namespaceUri,
            CancellationToken cancellationToken = default)
        {
            return ServerNodeManagerShims.NamespaceMetadata(this).GetNamespaceMetadataStateAsync(
                namespaceUri, cancellationToken);
        }

        /// <summary>
        /// Returns the namespace metadata object of a namespace.
        /// </summary>
        /// <param name="namespaceIndex">The namespace index.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        [Obsolete(kNamespaceMetadata)]
        public ValueTask<NamespaceMetadataState?> GetNamespaceMetadataStateAsync(
            ushort namespaceIndex,
            CancellationToken cancellationToken = default)
        {
            return ServerNodeManagerShims.NamespaceMetadata(this).GetNamespaceMetadataStateAsync(
                namespaceIndex, cancellationToken);
        }

        /// <summary>
        /// Creates the Part 12 ServerConfiguration object synchronously.
        /// </summary>
        /// <param name="systemContext">The system context.</param>
        /// <param name="configuration">The application configuration.</param>
        [Obsolete(MigrationShim.Removed +
            "Use await ServerConfiguration.CreateServerConfigurationAsync(...)." +
            MigrationShim.ServerNodeManagerGuide)]
        public void CreateServerConfiguration(
            ServerSystemContext systemContext,
            ApplicationConfiguration configuration)
        {
            MigrationShim.Wait(ServerNodeManagerShims.ServerConfiguration(this).CreateServerConfigurationAsync(
                systemContext, configuration));
        }

        /// <summary>
        /// Binds the KeyCredential push methods of a subject.
        /// </summary>
        /// <param name="subject">The push subject.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        [Obsolete(kConfiguration)]
        public ValueTask BindKeyCredentialPushAsync(
            KeyCredentialPushSubject subject,
            CancellationToken cancellationToken = default)
        {
            return ServerNodeManagerShims.ServerConfiguration(this).BindKeyCredentialPushAsync(
                subject, cancellationToken);
        }

        /// <summary>
        /// Throws when the caller has no secure administrative access.
        /// </summary>
        /// <param name="context">The system context.</param>
        [Obsolete(kConfiguration)]
        public void HasApplicationSecureAdminAccess(ISystemContext context)
        {
            ServerNodeManagerShims.ServerConfiguration(this).HasApplicationSecureAdminAccess(context);
        }

        /// <summary>
        /// Throws when the caller has no secure administrative access to a
        /// trust list.
        /// </summary>
        /// <param name="context">The system context.</param>
        /// <param name="trustedStore">The trusted store.</param>
        [Obsolete(kConfiguration)]
        public void HasApplicationSecureAdminAccess(ISystemContext context, CertificateStoreIdentifier trustedStore)
        {
            ServerNodeManagerShims.ServerConfiguration(this).HasApplicationSecureAdminAccess(context, trustedStore);
        }

        /// <summary>
        /// Starts the certificate expiration alarm monitoring.
        /// </summary>
        /// <param name="interval">The check interval.</param>
        [Obsolete(kConfiguration)]
        public void StartAlarmMonitoring(TimeSpan interval)
        {
            ServerNodeManagerShims.ServerConfiguration(this).StartAlarmMonitoring(interval);
        }

        /// <summary>
        /// Stops the certificate expiration alarm monitoring.
        /// </summary>
        [Obsolete(kConfiguration)]
        public void StopAlarmMonitoring()
        {
            ServerNodeManagerShims.ServerConfiguration(this).StopAlarmMonitoring();
        }

        /// <summary>
        /// The delay between the ApplyChanges response and the
        /// reconfiguration it triggers.
        /// </summary>
        [Obsolete(kConfiguration)]
        public TimeSpan ApplyChangesGracePeriod
        {
            get => ServerNodeManagerShims.ServerConfiguration(this).ApplyChangesGracePeriod;
            set => ServerNodeManagerShims.ServerConfiguration(this).ApplyChangesGracePeriod = value;
        }

        /// <summary>
        /// Waits until the pending ApplyChanges reconfigurations ran.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        [Obsolete(kConfiguration)]
        public Task DrainPendingApplyChangesAsync(CancellationToken cancellationToken = default)
        {
            return ServerNodeManagerShims.ServerConfiguration(this).DrainPendingApplyChangesAsync(cancellationToken);
        }

        private const string kConfiguration = MigrationShim.Removed +
            "Use ServerNodeManager.ServerConfiguration (IServerConfigurationService)." +
            MigrationShim.ServerNodeManagerGuide;

        private const string kNamespaceMetadata = MigrationShim.Removed +
            "Use ServerNodeManager.NamespaceMetadata (INamespaceMetadataService)." +
            MigrationShim.ServerNodeManagerGuide;
    }
}
