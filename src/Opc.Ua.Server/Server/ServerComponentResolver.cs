// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Hosting;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Resolves the subsystems of a <see cref="StandardServer"/> when it starts: each
    /// component in the order the server documents at <see cref="StandardServer.Services"/>
    /// (a factory, an instance, the legacy property of the server where one exists, the
    /// built-in default), together with the ownership the server internals take of it.
    /// </summary>
    /// <remarks>
    /// The startup of the server is the consumer. The resolver
    /// reads the legacy properties of the server when a component is resolved, so a
    /// property set before the start is honoured.
    /// </remarks>
    internal sealed class ServerComponentResolver
    {
        /// <summary>
        /// Creates the component resolver of a server.
        /// </summary>
        /// <param name="server">The server whose legacy component properties are the fallback.</param>
        /// <param name="services">The registrations of the server and its host.</param>
        /// <param name="timeProvider">The time provider of the server.</param>
        /// <param name="instanceCertificate">Resolves the instance certificate of a security
        /// policy for a custom session manager factory.</param>
        public ServerComponentResolver(
            StandardServer server,
            ServerServices services,
            TimeProvider timeProvider,
            Func<string, Certificate?> instanceCertificate)
        {
            m_server = server;
            m_services = services;
            m_timeProvider = timeProvider;
            m_instanceCertificate = instanceCertificate;
        }

        /// <summary>
        /// Builds the <see cref="ServerConfigurationOptions"/> for the configuration node
        /// manager by selecting the value options and merging any standalone provider
        /// services into them. Returns <see langword="null"/> when nothing configures the
        /// Optional surface, so the default (identity Properties only) behaviour is kept.
        /// </summary>
        /// <param name="services">The service provider that supplies the options and providers.</param>
        /// <remarks>
        /// The value options are selected in this order:
        /// <list type="number">
        /// <item>a directly registered <see cref="ServerConfigurationOptions"/> instance;</item>
        /// <item>the options-pattern value resolved from <see cref="IOptions{TOptions}"/>;</item>
        /// <item>a new default options object, created only when a standalone
        /// <see cref="IServerConfigurationResetProvider"/>,
        /// <see cref="IApplicationConfigurationFileProvider"/> or
        /// <see cref="IPushConfigurationAuthorization"/> is registered.</item>
        /// </list>
        /// A directly registered instance is resolved before <see cref="IOptions{TOptions}.Value"/>
        /// so it is not shadowed by a default materialised by the options infrastructure.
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

        /// <summary>
        /// Resolves a component: the server's own <see cref="IServerComponentFactory{TComponent}"/>
        /// and instance, then the host's factory and instance.
        /// </summary>
        /// <typeparam name="TComponent">The component type.</typeparam>
        /// <param name="server">The server internals.</param>
        /// <param name="configuration">The configuration.</param>
        /// <param name="created"><c>true</c> when a factory created the component, so the
        /// server owns it; <c>false</c> for a registered instance or no component.</param>
        /// <returns>The component, or <c>null</c> for the caller's default.</returns>
        private TComponent? ResolveComponent<TComponent>(
            IServerInternal server,
            ApplicationConfiguration configuration,
            out bool created)
            where TComponent : class
        {
            return ResolveComponentAtLevel<TComponent>(server, configuration, host: false, out created) ??
                ResolveComponentAtLevel<TComponent>(server, configuration, host: true, out created);
        }

        private TComponent? ResolveComponentAtLevel<TComponent>(
            IServerInternal server,
            ApplicationConfiguration configuration,
            bool host,
            out bool created)
            where TComponent : class
        {
            if (m_services.GetLevelService<IServerComponentFactory<TComponent>>(host) is { } factory &&
                factory.Create(server, configuration) is { } component)
            {
                created = true;
                return component;
            }
            created = false;
            return m_services.GetLevelService<TComponent>(host);
        }

        /// <summary>
        /// Resolves a component whose consumer does not dispose it: the server internals
        /// take ownership of what a factory creates, so it is disposed on shutdown and
        /// on a failed start.
        /// </summary>
        /// <typeparam name="TComponent">The component type.</typeparam>
        private TComponent? ResolveComponent<TComponent>(
            IServerInternal server,
            ApplicationConfiguration configuration)
            where TComponent : class
        {
            TComponent? component = ResolveComponent<TComponent>(server, configuration, out bool created);
            if (created && server is ServerInternalData serverInternal)
            {
                serverInternal.AddOwnedComponent(component!);
            }
            return component;
        }

        internal static RequestManager CreateRequestManager(IServerInternal server)
        {
            return new RequestManager(server);
        }

        internal static async ValueTask<AggregateManager> CreateAggregateManagerAsync(
            IServerInternal server,
            CancellationToken cancellationToken)
        {
            var manager = new AggregateManager(server);
            await manager.RegisterStandardAggregatesAsync(cancellationToken).ConfigureAwait(false);
            return manager;
        }

        internal static async ValueTask<ModellingRulesManager> CreateModellingRulesManagerAsync(
            IServerInternal server,
            CancellationToken cancellationToken)
        {
            var manager = new ModellingRulesManager(server);

            await manager.RegisterModellingRuleAsync(ObjectIds.ModellingRule_Mandatory, BrowseNames.ModellingRule_Mandatory, cancellationToken)
                .ConfigureAwait(false);
            await manager.RegisterModellingRuleAsync(ObjectIds.ModellingRule_Optional, BrowseNames.ModellingRule_Optional, cancellationToken)
                .ConfigureAwait(false);
            await manager.RegisterModellingRuleAsync(ObjectIds.ModellingRule_ExposesItsArray, BrowseNames.ModellingRule_ExposesItsArray, cancellationToken)
                .ConfigureAwait(false);
            await manager.RegisterModellingRuleAsync(
                ObjectIds.ModellingRule_OptionalPlaceholder,
                BrowseNames.ModellingRule_OptionalPlaceholder,
                cancellationToken).ConfigureAwait(false);
            await manager.RegisterModellingRuleAsync(
                ObjectIds.ModellingRule_MandatoryPlaceholder,
                BrowseNames.ModellingRule_MandatoryPlaceholder,
                cancellationToken).ConfigureAwait(false);

            return manager;
        }

        /// <summary>
        /// Aggregates the conformance units and server profiles of every node manager
        /// implementing <see cref="IConformanceContributor"/> and publishes them.
        /// </summary>
        internal static async ValueTask<ConformanceUnitsManager> CreateConformanceUnitsManagerAsync(
            IServerInternal server,
            CancellationToken cancellationToken)
        {
            var manager = new ConformanceUnitsManager(server);
            await manager.PublishAsync(cancellationToken).ConfigureAwait(false);
            return manager;
        }

        internal EventManager CreateEventManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return new EventManager(
                server,
                (uint)configuration.ServerConfiguration!.MaxEventQueueSize,
                (uint)configuration.ServerConfiguration.MaxDurableEventQueueSize,
                m_services.GetService<EventIdentityAdmissionOptions>() ?? m_server.EventIdentityAdmissionOptions);
        }

        internal ResourceManager CreateResourceManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return CreateResourceManager(server, configuration, out _);
        }

        /// <summary>
        /// Creates the resource manager.
        /// </summary>
        /// <param name="server">The server internals.</param>
        /// <param name="configuration">The configuration.</param>
        /// <param name="owned"><c>false</c> for a registered instance, which the
        /// caller keeps and the server never disposes.</param>
        internal ResourceManager CreateResourceManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            out bool owned)
        {
            ResourceManager? resources = ResolveComponent<ResourceManager>(server, configuration, out owned);
            if (resources is null)
            {
                owned = true;
                resources = new ResourceManager(configuration);
                // load default text for all status codes.
                resources.LoadDefaultText();
            }
            try
            {
                foreach (OpcUaServerResourceRegistration registration in
                    m_services.GetAll<OpcUaServerResourceRegistration>())
                {
                    registration.Apply(m_services, resources);
                }
                return resources;
            }
            catch
            {
                if (owned)
                {
                    resources.Dispose();
                }
                throw;
            }
        }

        internal IMainNodeManagerFactory CreateMainNodeManagerFactory(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            if (ResolveComponent<IMainNodeManagerFactory>(server, configuration) is { } factory)
            {
                return factory;
            }

            // A custom coordinator (if any) is honored as-is. When none is registered
            // (the default), this resolves to null so each server's server configuration
            // creates and owns its own per-server coordinator - the coordinator holds
            // mutable per-transaction state and must never be shared across servers
            // built from one container.
            IPushConfigurationTransactionCoordinator? coordinator =
                m_services.GetService<IPushConfigurationTransactionCoordinator>();
            IPendingCertificateKeyStore? pendingKeyStore =
                m_services.GetService<IPendingCertificateKeyStore>();
            IPushCertificateKeyGenerator? keyGenerator =
                m_services.GetService<IPushCertificateKeyGenerator>();
            IPushConfigurationTrustListEffectHandler? trustListEffectHandler =
                m_services.GetService<IPushConfigurationTrustListEffectHandler>();

            // The Optional §7.10.3 ServerConfiguration surface. A registered provider
            // takes precedence over the one set on the options.
            ServerConfigurationOptions? serverConfigurationOptions =
                ResolveServerConfigurationOptions(m_services);
            AliasNameServerOptions? aliasNameOptions =
                m_services.GetService<AliasNameServerOptions>() ??
                m_services.GetService<IOptions<AliasNameServerOptions>>()?.Value;

            return coordinator != null || pendingKeyStore != null || keyGenerator != null ||
                    trustListEffectHandler != null || serverConfigurationOptions != null ||
                    aliasNameOptions != null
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
                {
                    StandardNodes = m_server.StandardNodes
                }
                : new MainNodeManagerFactory(configuration, server)
                {
                    StandardNodes = m_server.StandardNodes
                };
        }

        /// <summary>
        /// Resolves the role manager: <c>null</c> keeps the default of the server internals.
        /// </summary>
        /// <param name="server">The server internals.</param>
        /// <param name="configuration">The configuration.</param>
        /// <param name="owned"><c>false</c> for a registered instance, which the
        /// caller keeps and the server never disposes.</param>
        internal IRoleManager? CreateRoleManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            out bool owned)
        {
            return ResolveComponent<IRoleManager>(server, configuration, out owned);
        }

        internal UserManagement.IUserManagement? CreateUserManagement(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return ResolveComponent<UserManagement.IUserManagement>(server, configuration);
        }

        internal IServerAuthorizationPolicy CreateAuthorizationPolicy(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return ResolveComponent<IServerAuthorizationPolicy>(server, configuration) ??
                ServerAuthorizationPolicy.Default;
        }

        /// <summary>
        /// Every registered <see cref="IAuditEventSink"/> receives each audit event after
        /// the address space publication.
        /// </summary>
        internal IAuditEventSink CreateAuditEventSink(
            IServerInternal server,
            IAuditEventSink addressSpaceSink)
        {
            return CompositeAuditEventSink.Combine(
                addressSpaceSink,
                m_services.GetAll<IAuditEventSink>(),
                server.Telemetry);
        }

        internal SessionManager CreateSessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return CreateSessionManager(server, configuration, out _);
        }

        /// <summary>
        /// Creates the session manager.
        /// </summary>
        /// <param name="server">The server internals.</param>
        /// <param name="configuration">The configuration.</param>
        /// <param name="owned"><c>false</c> for a registered instance, which the
        /// caller keeps and the server never disposes; <c>true</c> for one a
        /// factory or the default created.</param>
        internal SessionManager CreateSessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            out bool owned)
        {
            // each level (the server's own registrations, then the host's) is tried in
            // full before the next: a component factory, an instance, a session manager factory.
            ISessionManager? manager = null;
            owned = true;
            foreach (bool host in s_levels)
            {
                manager = ResolveComponentAtLevel<ISessionManager>(server, configuration, host, out bool created);
                owned = manager is null || created;
                if (manager is null &&
                    m_services.GetLevelService<ISessionManagerFactory>(host) is { } levelFactory)
                {
                    manager = levelFactory.Create(server, configuration, m_timeProvider, m_instanceCertificate);
                }
                if (manager is not null)
                {
                    break;
                }
            }
            if (manager is null)
            {
                return m_server.SessionManagerFactory is { } factory
                    ? ConfigureSessionManager(factory.Create(
                        server, configuration, m_timeProvider, m_instanceCertificate))
                    : ConfigureSessionManager(new SessionManager(server, configuration, m_timeProvider));
            }

            // The runtime runs every session through the SessionManager that created it;
            // a manager of another type is a configuration error, refused at startup.
            if (manager is not SessionManager sessionManager)
            {
                if (owned && manager is IDisposable disposable)
                {
                    disposable.Dispose();
                }
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The session manager {0} does not derive from SessionManager; custom ISessionManager implementations are not supported.",
                    manager.GetType().FullName ?? manager.GetType().Name);
            }
            return ConfigureSessionManager(sessionManager);
        }

        /// <summary>
        /// Applies the server-wide session manager options to the session manager in use.
        /// </summary>
        private SessionManager ConfigureSessionManager(SessionManager sessionManager)
        {
            // AddSessionlessInvocation(...) enables OPC 10000-4 §6.3 on the session
            // manager, unless it was configured already.
            if (m_services.GetService<SessionlessInvocationOptions>() is { } sessionless)
            {
                sessionManager.SessionlessInvocation ??= sessionless;
            }
            return sessionManager;
        }

        /// <summary>
        /// Creates the subscription manager.
        /// </summary>
        /// <param name="server">The server internals.</param>
        /// <param name="configuration">The configuration.</param>
        /// <returns>The subscription manager, and <c>false</c> as <c>Owned</c> for a
        /// registered instance, which the caller keeps and the server never disposes.</returns>
        /// <exception cref="ServiceResultException">
        /// <see cref="StatusCodes.BadConfigurationError"/> when the registered subscription
        /// manager does not derive from <see cref="SubscriptionManager"/>.
        /// </exception>
        internal async ValueTask<(SubscriptionManager Manager, bool Owned)> CreateSubscriptionManagerAsync(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            ISubscriptionManager? manager = ResolveComponent<ISubscriptionManager>(
                server,
                configuration,
                out bool owned);
            if (manager is null)
            {
                return (new SubscriptionManager(server, configuration), true);
            }

            // The runtime runs every subscription through the SubscriptionManager that created
            // it; a manager of another type is a configuration error, refused at startup.
            if (SubscriptionManager.Resolve(manager) is not { } subscriptionManager)
            {
                if (owned)
                {
                    // ISubscriptionManager is not IDisposable: a factory can return a manager
                    // that is only asynchronously disposable.
                    if (manager is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                    else if (manager is IAsyncDisposable asyncDisposable)
                    {
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    }
                }
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The subscription manager {0} does not derive from SubscriptionManager; " +
                    "custom ISubscriptionManager implementations are not supported.",
                    manager.GetType().FullName ?? manager.GetType().Name);
            }
            return (subscriptionManager, owned);
        }

        /// <summary>
        /// Creates the monitored item queue factory. The server owns a factory that a
        /// registered component factory or the default created; a registered instance or
        /// <see cref="MonitoredItemQueueFactory"/> stays owned by the caller.
        /// </summary>
        internal IMonitoredItemQueueFactory CreateMonitoredItemQueueFactory(
            IServerInternal server,
            ApplicationConfiguration configuration,
            out bool owned)
        {
            if (ResolveComponent<IMonitoredItemQueueFactory>(server, configuration, out owned) is { } factory)
            {
                return factory;
            }
            if (m_server.MonitoredItemQueueFactory is { } supplied)
            {
                owned = false;
                return supplied;
            }
            owned = true;
            return new MonitoredItemQueueFactory(m_server.MessageContext.Telemetry);
        }

        internal IUrisVersionStore? CreateUrisVersionStore(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return ResolveComponent<IUrisVersionStore>(server, configuration);
        }

        internal ISubscriptionStore? CreateSubscriptionStore(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return ResolveComponent<ISubscriptionStore>(server, configuration) ?? m_server.SubscriptionStore;
        }

        internal IHistoryContinuationPointStore? CreateHistoryContinuationPointStore(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ISubscriptionStore? subscriptionStore)
        {
            return ResolveComponent<IHistoryContinuationPointStore>(server, configuration) ??
                m_server.HistoryContinuationPointStore ??
                subscriptionStore as IHistoryContinuationPointStore;
        }

        /// <summary>
        /// The <see cref="ServerState"/> the configured
        /// <see cref="ServerConfigurationOptions.InApplicationSetup"/> asks for.
        /// </summary>
        internal ServerState ConfiguredStartupServerState =>
            ResolveServerConfigurationOptions(m_services)?.InApplicationSetup == true
                ? ServerState.NoConfiguration
                : ServerState.Running;

        private static readonly bool[] s_levels = [false, true];
        private readonly StandardServer m_server;
        private readonly ServerServices m_services;
        private readonly TimeProvider m_timeProvider;
        private readonly Func<string, Certificate?> m_instanceCertificate;
    }
}
