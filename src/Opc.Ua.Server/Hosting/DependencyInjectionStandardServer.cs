// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Opc.Ua.Server.AliasNames;

namespace Opc.Ua.Server.Hosting
{
    /// <summary>
    /// <see cref="StandardServer"/> variant that resolves supported server hooks from dependency injection.
    /// </summary>
    public class DependencyInjectionStandardServer : ReverseConnectServer
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="DependencyInjectionStandardServer"/> class.
        /// </summary>
        /// <param name="services">Service provider that supplies DI-backed hooks.</param>
        /// <param name="telemetry">Telemetry context used by the server.</param>
        /// <param name="timeProvider">Time provider used by the server.</param>
        public DependencyInjectionStandardServer(
            IServiceProvider services,
            ITelemetryContext telemetry,
            TimeProvider timeProvider)
            : base(telemetry, timeProvider)
        {
            m_services = services ?? throw new ArgumentNullException(nameof(services));
            SecurityPolicyRegistry = m_services.GetService<ISecurityPolicyRegistry>();
            NodeIdFactory = m_services.GetService<IRebasableNodeIdFactory>();
            DetectNodeIdCollisions = m_services.GetService<NodeIdCollisionDetection>()?.Enabled;
            OpcUaServerRegistrationStaging.Apply(this, m_services);
        }

        /// <inheritdoc/>
        protected override ServerProperties LoadServerProperties()
        {
            ServerProperties? properties = m_services.GetService<ServerProperties>() ??
                m_services.GetService<IOptions<ServerProperties>>()?.Value;
            ApplicationConfiguration configuration = Configuration ??
                throw new InvalidOperationException("The server configuration has not been assigned.");
            return new ServerProperties
            {
                ProductName = string.IsNullOrEmpty(properties?.ProductName)
                    ? configuration.ApplicationName ?? string.Empty : properties.ProductName,
                ProductUri = string.IsNullOrEmpty(properties?.ProductUri)
                    ? configuration.ProductUri ?? string.Empty : properties.ProductUri,
                ManufacturerName = properties?.ManufacturerName ?? string.Empty,
                SoftwareVersion = string.IsNullOrEmpty(properties?.SoftwareVersion)
                    ? Utils.GetAssemblySoftwareVersion() : properties.SoftwareVersion,
                BuildNumber = string.IsNullOrEmpty(properties?.BuildNumber)
                    ? Utils.GetAssemblyBuildNumber() : properties.BuildNumber,
                BuildDate = properties?.BuildDate ?? DateTime.MinValue
            };
        }

        /// <inheritdoc/>
        protected override ResourceManager CreateResourceManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            ResourceManager resources = base.CreateResourceManager(server, configuration);
            try
            {
                foreach (OpcUaServerResourceRegistration registration in
                    m_services.GetServices<OpcUaServerResourceRegistration>())
                {
                    registration.Apply(m_services, resources);
                }
                return resources;
            }
            catch
            {
                resources.Dispose();
                throw;
            }
        }

        /// <inheritdoc/>
        protected override ISessionManager CreateSessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            ISessionManager? manager = null;
            foreach (OpcUaServerSessionManagerRegistration registration in
                m_services.GetServices<OpcUaServerSessionManagerRegistration>())
            {
                manager = registration.CreateManager(m_services, server, configuration);
                break;
            }

            manager ??= m_services.GetService<ISessionManager>() ??
                base.CreateSessionManager(server, configuration);

            // AddSessionlessInvocation(...) enables OPC 10000-4 §6.3 on
            // whichever session manager is in use, unless it was configured
            // already.
            if (manager is SessionManager sessionManager &&
                m_services.GetService<SessionlessInvocationOptions>() is { } sessionless)
            {
                sessionManager.SessionlessInvocation ??= sessionless;
            }
            return manager;
        }

        /// <inheritdoc/>
        protected override ISubscriptionManager CreateSubscriptionManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            foreach (OpcUaServerSubscriptionManagerRegistration registration in
                m_services.GetServices<OpcUaServerSubscriptionManagerRegistration>())
            {
                return registration.CreateManager(m_services, server, configuration);
            }

            if (m_services.GetService<ISubscriptionManager>() is { } subscriptionManager)
            {
                return subscriptionManager;
            }

            return base.CreateSubscriptionManager(server, configuration);
        }

        /// <inheritdoc/>
        protected override IMonitoredItemQueueFactory? CreateMonitoredItemQueueFactory(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return m_services.GetService<IMonitoredItemQueueFactory>() ??
                base.CreateMonitoredItemQueueFactory(server, configuration);
        }

        /// <inheritdoc/>
        protected override bool OwnsMonitoredItemQueueFactory(IMonitoredItemQueueFactory factory)
        {
            // a factory resolved from the container is owned by the container.
            return !ReferenceEquals(factory, m_services.GetService<IMonitoredItemQueueFactory>()) &&
                base.OwnsMonitoredItemQueueFactory(factory);
        }

        /// <inheritdoc/>
        protected override ISubscriptionStore? CreateSubscriptionStore(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return m_services.GetService<ISubscriptionStore>() ??
                base.CreateSubscriptionStore(server, configuration);
        }

        /// <inheritdoc/>
        protected override IRoleManager CreateRoleManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return m_services.GetService<IRoleManager>() ??
                base.CreateRoleManager(server, configuration);
        }

        /// <inheritdoc/>
        protected override UserManagement.IUserManagement? CreateUserManagement(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return m_services.GetService<UserManagement.IUserManagement>() ??
                base.CreateUserManagement(server, configuration);
        }

        /// <inheritdoc/>
        protected override IServerAuthorizationPolicy CreateAuthorizationPolicy(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return m_services.GetService<IServerAuthorizationPolicy>() ??
                base.CreateAuthorizationPolicy(server, configuration);
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Every <see cref="IAuditEventSink"/> registered in the service container receives each
        /// audit event after the address space publication.
        /// </remarks>
        protected override IAuditEventSink CreateAuditEventSink(
            IServerInternal server,
            IAuditEventSink addressSpaceSink)
        {
            return CompositeAuditEventSink.Combine(
                base.CreateAuditEventSink(server, addressSpaceSink),
                m_services.GetServices<IAuditEventSink>(),
                server.Telemetry);
        }

        /// <inheritdoc/>
        protected override IMainNodeManagerFactory CreateMainNodeManagerFactory(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            // A custom coordinator (if any) is honored as-is. When none is
            // registered (the default), this resolves to null so each server's
            // server configuration creates and owns its own per-server
            // coordinator - the coordinator holds mutable per-transaction state
            // and must never be shared across servers built from one container.
            IPushConfigurationTransactionCoordinator? coordinator =
                m_services.GetService<IPushConfigurationTransactionCoordinator>();
            IPendingCertificateKeyStore? pendingKeyStore =
                m_services.GetService<IPendingCertificateKeyStore>();
            IPushCertificateKeyGenerator? keyGenerator =
                m_services.GetService<IPushCertificateKeyGenerator>();
            IPushConfigurationTrustListEffectHandler? trustListEffectHandler =
                m_services.GetService<IPushConfigurationTrustListEffectHandler>();

            // Resolve the Optional §7.10.3 ServerConfiguration surface. The
            // value options (HasSecureElement/InApplicationSetup/timers) come
            // from a directly-registered instance or the options pattern; the
            // providers may be registered either as standalone DI services or
            // set on the options. A DI-registered provider takes precedence.
            ServerConfigurationOptions? serverConfigurationOptions =
                ResolveServerConfigurationOptions(m_services);
            AliasNameServerOptions? aliasNameOptions =
                m_services.GetService<AliasNameServerOptions>() ??
                m_services.GetService<IOptions<AliasNameServerOptions>>()?.Value;

            bool hasSurface = serverConfigurationOptions != null;

            return coordinator != null || pendingKeyStore != null || keyGenerator != null ||
                    trustListEffectHandler != null || hasSurface || aliasNameOptions != null
                ? new MainNodeManagerFactory(
                    configuration,
                    server,
                    new PushConfigurationDependencies
                    {
                        Coordinator = coordinator,
                        PendingKeyStore = pendingKeyStore,
                        KeyGenerator = keyGenerator,
                        TrustListEffectHandler = trustListEffectHandler,
                        Options = serverConfigurationOptions
                    },
                    aliasNameOptions)
                : base.CreateMainNodeManagerFactory(server, configuration);
        }

        /// <summary>
        /// Builds the <see cref="ServerConfigurationOptions"/> for the
        /// configuration node manager by selecting the value options and merging
        /// any standalone provider services into them. Returns
        /// <see langword="null"/> when nothing configures the Optional surface,
        /// so the default (identity Properties only) behaviour is preserved.
        /// </summary>
        /// <param name="services">
        /// The service provider that supplies the options and providers.
        /// </param>
        /// <remarks>
        /// The value options are selected using the following precedence:
        /// <list type="number">
        /// <item>
        /// a directly-registered <see cref="ServerConfigurationOptions"/>
        /// instance (for example via <c>AddSingleton</c>);
        /// </item>
        /// <item>
        /// the options-pattern value resolved from
        /// <see cref="IOptions{TOptions}"/> (for example via the fluent
        /// <c>ConfigureServerConfiguration</c>);
        /// </item>
        /// <item>
        /// a new default options object, created only when a standalone
        /// <see cref="IServerConfigurationResetProvider"/> or
        /// <see cref="IApplicationConfigurationFileProvider"/> is registered and
        /// needs a container to be merged into.
        /// </item>
        /// </list>
        /// A directly-registered instance is resolved before
        /// <see cref="IOptions{TOptions}.Value"/> so a host that registers its
        /// own configured instance is not shadowed by a default
        /// <see cref="IOptions{TOptions}"/> materialised by the options
        /// infrastructure that is typically present in a host.
        /// </remarks>
        internal static ServerConfigurationOptions? ResolveServerConfigurationOptions(IServiceProvider services)
        {
            ServerConfigurationOptions? options =
                services.GetService<ServerConfigurationOptions>()
                ?? services.GetService<IOptions<ServerConfigurationOptions>>()?.Value;

            IServerConfigurationResetProvider? resetProvider =
                services.GetService<IServerConfigurationResetProvider>();
            IApplicationConfigurationFileProvider? configurationFileProvider =
                services.GetService<IApplicationConfigurationFileProvider>();
            IPushConfigurationAuthorization? pushAuthorization =
                services.GetService<IPushConfigurationAuthorization>();

            if (options == null && resetProvider == null && configurationFileProvider == null &&
                pushAuthorization == null)
            {
                return null;
            }

            options ??= new ServerConfigurationOptions();
            options.ResetProvider ??= resetProvider;
            options.ConfigurationFileProvider ??= configurationFileProvider;
            options.PushAuthorization ??= pushAuthorization;
            return options;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// <see cref="ServerState.NoConfiguration"/> when the registered
        /// <see cref="ServerConfigurationOptions.InApplicationSetup"/> is
        /// <see langword="true"/> (OPC 10000-12 Annex G.2).
        /// </remarks>
        protected override ServerState StartupServerState =>
            ResolveServerConfigurationOptions(m_services)?.InApplicationSetup == true
                ? ServerState.NoConfiguration
                : base.StartupServerState;

        private readonly IServiceProvider m_services;
    }
}
