// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Opc.Ua.Bindings;
using Opc.Ua.Schema;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.AliasNames;
using Opc.Ua.Server.Hosting;

namespace Opc.Ua.Server
{
    public partial class StandardServer
    {
        /// <summary>
        /// The services the server resolves its components from: the registrations of
        /// the server itself, then the host's service provider (<see cref="UseServices"/>).
        /// </summary>
        /// <remarks>
        /// <para>
        /// This is the one extension path for the subsystems of the server. Each
        /// component is resolved when the server starts, in this order (see
        /// <see cref="IServerComponentFactory{TComponent}"/>): a factory, an instance,
        /// the legacy property of the server where one exists, the built-in default.
        /// The server's own factory and instance are tried before the host's. The server
        /// owns and disposes what a factory creates; it never disposes a registered
        /// instance.
        /// </para>
        /// <list type="table">
        /// <listheader><term>Component</term><description>Built-in default</description></listheader>
        /// <item><term><see cref="ISessionManager"/></term><description><see cref="ISessionManagerFactory"/>, then <see cref="SessionManager"/></description></item>
        /// <item><term><see cref="ISubscriptionManager"/></term><description><see cref="SubscriptionManager"/></description></item>
        /// <item><term><see cref="IMonitoredItemQueueFactory"/></term><description><see cref="Server.MonitoredItemQueueFactory"/></description></item>
        /// <item><term><see cref="ISubscriptionStore"/></term><description>none</description></item>
        /// <item><term><see cref="IHistoryContinuationPointStore"/></term><description>the subscription store when it is one</description></item>
        /// <item><term><see cref="IRoleManager"/></term><description>the role manager of the server internals</description></item>
        /// <item><term><see cref="UserManagement.IUserManagement"/></term><description>none</description></item>
        /// <item><term><see cref="IServerAuthorizationPolicy"/></term><description><see cref="ServerAuthorizationPolicy.Default"/></description></item>
        /// <item><term><see cref="IAuditEventSink"/></term><description>every registration is added to the address-space sink</description></item>
        /// <item><term><see cref="IMainNodeManagerFactory"/></term><description><see cref="MainNodeManagerFactory"/>, with the push configuration services</description></item>
        /// <item><term><see cref="ResourceManager"/></term><description>default status code texts, then the registered resource configurations</description></item>
        /// </list>
        /// </remarks>
        public ServerServices Services => m_services;

        /// <summary>
        /// Uses the host's service provider for the components of the server. Call once,
        /// before the server starts. The hosting layer calls it for the server it creates.
        /// </summary>
        /// <remarks>
        /// Also stages the historian providers and pre-startup tasks registered in
        /// <paramref name="services"/>, and takes the security policy registry and the
        /// NodeId factory settings from it.
        /// </remarks>
        /// <param name="services">The host's service provider.</param>
        /// <exception cref="ArgumentNullException"><paramref name="services"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException">
        /// The server already uses another service provider, or it is running.
        /// </exception>
        public void UseServices(IServiceProvider services)
        {
            if (services is null)
            {
                throw new ArgumentNullException(nameof(services));
            }
            IServiceProvider? current = m_services.Parent;
            if (ReferenceEquals(current, services))
            {
                return;
            }
            if (current is not null)
            {
                throw new InvalidOperationException("The server already uses a service provider.");
            }
            if (m_serverInternal is not null)
            {
                throw new InvalidOperationException("The service provider must be set before the server starts.");
            }

            m_services.SetParent(services);
            if (services.GetService<ISecurityPolicyRegistry>() is { } securityPolicyRegistry)
            {
                SecurityPolicyRegistry = securityPolicyRegistry;
            }
            if (services.GetService<IRebasableNodeIdFactory>() is { } nodeIdFactory)
            {
                NodeIdFactory = nodeIdFactory;
            }
            if (services.GetService<NodeIdCollisionDetection>() is { } collisionDetection)
            {
                DetectNodeIdCollisions = collisionDetection.Enabled;
            }
            OpcUaServerRegistrationStaging.Apply(this, services);
        }

        /// <summary>
        /// The reverse connect component of the server.
        /// </summary>
        /// <remarks>
        /// Created on first use, or when the server starts with a
        /// <see cref="ServerConfiguration.ReverseConnect"/> section. A server that uses
        /// neither has no reverse connect component.
        /// </remarks>
        public IReverseConnectService ReverseConnect => GetOrCreateReverseConnect();

        /// <summary>
        /// Applies the settings registered in <see cref="Services"/> to the server when it
        /// starts, before any startup callback runs. A registration wins over the value of
        /// the property; without one the property keeps its value.
        /// </summary>
        /// <remarks>
        /// Covers <see cref="IRedundantServerSetProvider"/>, <see cref="IGetEndpointsDirector"/>,
        /// <see cref="IRequestParkingPolicy"/>, <see cref="ITransportBindingRegistry"/>,
        /// <see cref="IServerRateLimiterProvider"/>, <see cref="ChunkReassemblyBudget"/>,
        /// <see cref="IServerSessionBindingProvider"/>, the resource isolation options,
        /// classifier and provider, and the complex type settings.
        /// </remarks>
        internal void ApplyServiceSettings()
        {
            if (m_services.GetService<IRedundantServerSetProvider>() is { } redundantServerSet)
            {
                RedundantServerSetProvider = redundantServerSet;
            }
            if (m_services.GetService<IGetEndpointsDirector>() is { } getEndpointsDirector)
            {
                GetEndpointsDirector = getEndpointsDirector;
            }
            if (m_services.GetService<IRequestParkingPolicy>() is { } parkingPolicy)
            {
                RequestParkingPolicy = parkingPolicy;
            }
            if (m_services.GetService<ITransportBindingRegistry>() is { } transportBindings &&
                !ReferenceEquals(TransportBindings, transportBindings))
            {
                TransportBindings = transportBindings;
            }
            if (m_services.GetService<IServerRateLimiterProvider>() is { } rateLimiterProvider)
            {
                RateLimiterProvider = rateLimiterProvider;
            }
            if (m_services.GetService<global::Opc.Ua.Bindings.ChunkReassemblyBudget>() is { } chunkReassemblyBudget)
            {
                ChunkReassemblyBudget = chunkReassemblyBudget;
            }
            if (m_services.GetService<IServerSessionBindingProvider>() is { } sessionBindingProvider)
            {
                SessionBindingProvider = sessionBindingProvider;
            }

            // Resource isolation: a registered options instance, or the options-pattern
            // value when something configures it.
            ServerResourceIsolationOptions? isolation = m_services.GetService<ServerResourceIsolationOptions>();
            if (isolation is null &&
                (m_services.GetAll<IConfigureOptions<ServerResourceIsolationOptions>>().Count > 0 ||
                 m_services.GetAll<IPostConfigureOptions<ServerResourceIsolationOptions>>().Count > 0))
            {
                isolation = m_services.GetService<IOptions<ServerResourceIsolationOptions>>()?.Value;
            }
            if (isolation is not null)
            {
                ResourceIsolationOptions = isolation;
            }
            if (m_services.GetService<IResourceIsolationClassifier>() is { } classifier)
            {
                ResourceIsolationClassifier = classifier;
            }
            if (m_services.GetService<IServerResourceIsolationProvider>() is { } isolationProvider)
            {
                ResourceIsolationProvider = isolationProvider;
            }

            // Complex types: loading is on by default; registered options can tune or
            // disable it.
            if (m_services.GetService<ServerComplexTypeOptions>() is { } complexTypeOptions)
            {
                ComplexTypeOptions = complexTypeOptions;
                LoadComplexTypes = complexTypeOptions.Enabled;
            }
            if (m_services.GetService<DataTypeDefinitionRegistry>() is { } complexTypeRegistry)
            {
                ComplexTypeRegistry = complexTypeRegistry;
            }
            if (m_services.GetService<ServerDataTypeDefinitionResolver>() is { } complexTypeResolver)
            {
                ComplexTypeResolverHolder = complexTypeResolver;
            }
        }

        /// <inheritdoc/>
        protected override ServerProperties LoadServerProperties()
        {
            ServerProperties? properties = m_services.GetService<ServerProperties>() ??
                m_services.GetService<IOptions<ServerProperties>>()?.Value;
            if (properties is null && m_services.Parent is null)
            {
                return base.LoadServerProperties();
            }

            // A hosted server, or one with registered properties, fills what is not set
            // from the application configuration and the assembly.
            ApplicationConfiguration configuration = Configuration ??
                throw new InvalidOperationException("The server configuration has not been assigned.");
            return new ServerProperties
            {
                ProductName = string.IsNullOrEmpty(properties?.ProductName)
                    ? configuration.ApplicationName ?? string.Empty : properties!.ProductName,
                ProductUri = string.IsNullOrEmpty(properties?.ProductUri)
                    ? configuration.ProductUri ?? string.Empty : properties!.ProductUri,
                ManufacturerName = properties?.ManufacturerName ?? string.Empty,
                SoftwareVersion = string.IsNullOrEmpty(properties?.SoftwareVersion)
                    ? Utils.GetAssemblySoftwareVersion() : properties!.SoftwareVersion,
                BuildNumber = string.IsNullOrEmpty(properties?.BuildNumber)
                    ? Utils.GetAssemblyBuildNumber() : properties!.BuildNumber,
                BuildDate = properties?.BuildDate ?? DateTime.MinValue
            };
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

        private static RequestManager CreateRequestManager(IServerInternal server)
        {
            return new RequestManager(server);
        }

        private static async ValueTask<AggregateManager> CreateAggregateManagerAsync(
            IServerInternal server,
            CancellationToken cancellationToken)
        {
            var manager = new AggregateManager(server);
            await manager.RegisterStandardAggregatesAsync(cancellationToken).ConfigureAwait(false);
            return manager;
        }

        private static async ValueTask<ModellingRulesManager> CreateModellingRulesManagerAsync(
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
        private static async ValueTask<ConformanceUnitsManager> CreateConformanceUnitsManagerAsync(
            IServerInternal server,
            CancellationToken cancellationToken)
        {
            var manager = new ConformanceUnitsManager(server);
            await manager.PublishAsync(cancellationToken).ConfigureAwait(false);
            return manager;
        }

        private EventManager CreateEventManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return new EventManager(
                server,
                (uint)configuration.ServerConfiguration!.MaxEventQueueSize,
                (uint)configuration.ServerConfiguration.MaxDurableEventQueueSize,
                m_services.GetService<EventIdentityAdmissionOptions>() ?? EventIdentityAdmissionOptions);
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

        private IMainNodeManagerFactory CreateMainNodeManagerFactory(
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
                : new MainNodeManagerFactory(configuration, server);
        }

        /// <summary>
        /// Resolves the role manager: <c>null</c> keeps the default of the server internals.
        /// </summary>
        /// <param name="server">The server internals.</param>
        /// <param name="configuration">The configuration.</param>
        /// <param name="owned"><c>false</c> for a registered instance, which the
        /// caller keeps and the server never disposes.</param>
        private IRoleManager? CreateRoleManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            out bool owned)
        {
            return ResolveComponent<IRoleManager>(server, configuration, out owned);
        }

        private UserManagement.IUserManagement? CreateUserManagement(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return ResolveComponent<UserManagement.IUserManagement>(server, configuration);
        }

        private IServerAuthorizationPolicy CreateAuthorizationPolicy(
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
        private IAuditEventSink CreateAuditEventSink(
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
                    manager = levelFactory.Create(server, configuration, TimeProvider, GetInstanceCertificateForPolicy);
                }
                if (manager is not null)
                {
                    break;
                }
            }
            if (manager is null)
            {
                return SessionManagerFactory is { } factory
                    ? ConfigureSessionManager(factory.Create(
                        server, configuration, TimeProvider, GetInstanceCertificateForPolicy))
                    : ConfigureSessionManager(new SessionManager(server, configuration, TimeProvider));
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
        /// Resolves the server's instance certificate for a security policy URI,
        /// for use by a custom session manager factory.
        /// </summary>
        private Certificate? GetInstanceCertificateForPolicy(string securityPolicyUri)
        {
            // Acquire a caller-owned handle for the policy's instance certificate
            // and return an independent ref-counted handle to the session manager,
            // which disposes it after the restored session takes its own reference
            // (the Session constructor AddRefs the server certificate).
            CertificateManager? certificates = CertificateManager;
            if (certificates == null)
            {
                return null;
            }
            EndpointDescription? endpoint = Endpoints.Find(
                candidate => candidate.SecurityPolicyUri == securityPolicyUri);
            using CertificateEntry? entry = endpoint == null
                ? certificates.AcquireApplicationCertificateBySecurityPolicy(securityPolicyUri)
                : AcquireEndpointCertificate(endpoint, certificates, SecurityPolicyRegistry);
            return entry?.Certificate?.AddRef();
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
            if (MonitoredItemQueueFactory is { } supplied)
            {
                owned = false;
                return supplied;
            }
            owned = true;
            return new MonitoredItemQueueFactory(MessageContext.Telemetry);
        }

        private ISubscriptionStore? CreateSubscriptionStore(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            return ResolveComponent<ISubscriptionStore>(server, configuration) ?? SubscriptionStore;
        }

        private IHistoryContinuationPointStore? CreateHistoryContinuationPointStore(
            IServerInternal server,
            ApplicationConfiguration configuration,
            ISubscriptionStore? subscriptionStore)
        {
            return ResolveComponent<IHistoryContinuationPointStore>(server, configuration) ??
                HistoryContinuationPointStore ??
                subscriptionStore as IHistoryContinuationPointStore;
        }

        /// <summary>
        /// The <see cref="ServerState"/> the configured
        /// <see cref="ServerConfigurationOptions.InApplicationSetup"/> asks for.
        /// </summary>
        private ServerState ConfiguredStartupServerState =>
            ResolveServerConfigurationOptions(m_services)?.InApplicationSetup == true
                ? ServerState.NoConfiguration
                : ServerState.Running;

        private ReverseConnectService GetOrCreateReverseConnect()
        {
            ReverseConnectService? reverseConnect = Volatile.Read(ref m_reverseConnect);
            if (reverseConnect is not null)
            {
                return reverseConnect;
            }
            // Start, stop and disposal change the state under the same lock, so a
            // component created while the server is stopped is stopped, and one created
            // during or after disposal is disposed: neither starts a timer.
            lock (m_reverseConnectLock)
            {
                reverseConnect = m_reverseConnect;
                if (reverseConnect is not null)
                {
                    return reverseConnect;
                }
                // the component is complete before it is published; the lock release
                // orders the publication after its construction.
                m_reverseConnect = new ReverseConnectService(
                    () => IsAcceptingConnections,
                    CreateConnection,
                    TimeProvider,
                    m_logger);
                if (m_reverseConnectClosed)
                {
                    m_reverseConnect.Dispose();
                }
                else if (m_reverseConnectStopped)
                {
                    m_reverseConnect.Stop();
                }
                return m_reverseConnect;
            }
        }

        /// <summary>
        /// Starts reverse connect when the server is started: when the component exists
        /// or the configuration has a reverse connect section.
        /// </summary>
        private void StartReverseConnect(ApplicationConfiguration configuration)
        {
            lock (m_reverseConnectLock)
            {
                m_reverseConnectStopped = false;
                ReverseConnectService? reverseConnect = configuration.ServerConfiguration?.ReverseConnect != null
                    ? GetOrCreateReverseConnect()
                    : m_reverseConnect;
                reverseConnect?.Start(configuration);
            }
        }

        /// <summary>
        /// Stops reverse connect when the server stops; a component created later
        /// starts stopped, until the server starts again.
        /// </summary>
        private void StopReverseConnect()
        {
            lock (m_reverseConnectLock)
            {
                m_reverseConnectStopped = true;
                m_reverseConnect?.Stop();
            }
        }

        /// <summary>
        /// Disposes reverse connect when the server is disposed; a component created
        /// later is disposed too.
        /// </summary>
        private void CloseReverseConnect()
        {
            lock (m_reverseConnectLock)
            {
                m_reverseConnectClosed = true;
                m_reverseConnect?.Dispose();
            }
        }

        /// <summary>
        /// Applies a reloaded configuration to reverse connect.
        /// </summary>
        private void ReloadReverseConnect(ApplicationConfiguration configuration)
        {
            ReverseConnectService? reverseConnect = configuration.ServerConfiguration?.ReverseConnect != null
                ? GetOrCreateReverseConnect()
                : Volatile.Read(ref m_reverseConnect);
            reverseConnect?.Reload(configuration);
        }

        /// <inheritdoc/>
        protected override void OnConnectionStatusChanged(object? sender, ConnectionStatusEventArgs e)
        {
            if (Volatile.Read(ref m_reverseConnect) is { } reverseConnect &&
                !reverseConnect.OnConnectionStatusChanged(e))
            {
                return;
            }
            base.OnConnectionStatusChanged(sender, e);
        }

        private static readonly bool[] s_levels = [false, true];
        private ReverseConnectService? m_reverseConnect;
        private readonly Lock m_reverseConnectLock = new();
        private bool m_reverseConnectStopped;
        private bool m_reverseConnectClosed;
        private readonly ServerServices m_services = new();
    }
}
