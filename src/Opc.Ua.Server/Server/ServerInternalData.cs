// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Identity;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A class that stores the globally accessible state of a server instance.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is a readonly class that is initialized when the server starts up. It provides
    /// access to global objects and data that different parts of the server may require.
    /// It also defines some global methods.
    /// </para>
    /// <para>
    /// This object is constructed is three steps:
    /// - the configuration is provided.
    /// - the node managers et. al. are provided.
    /// - the session/subscription managers are provided.
    /// </para>
    /// <para>The server is not running until all three steps are complete.</para>
    /// <para>
    /// The references returned from this object do not change after all three states are complete.
    /// This ensures the object is thread safe even though it does not use a lock.
    /// Objects returned from this object can be assumed to be threadsafe unless otherwise stated.
    /// </para>
    /// </remarks>
    public class ServerInternalData :
        IServerInternal,
        AliasNames.IAliasNameStoreRegistryProvider,
        Historian.IHistorianRegistryProvider,
        Historian.IHistorianBuilderRegistry,
        IHistoryContinuationPointStoreProvider,
        ITransportListenerRegistryProvider,
        IServerEndpointRegistryProvider,
        IServerNamespaceDefaultPermissionsProvider,
        IConformanceUnitsManagerProvider,
        IAsyncDisposable,
        ITimeProviderProvider,
        ISecurityPolicyRegistryProvider,
        ICertificateValidatorProvider,
        INodeIdFactoryProvider,
        IServerServiceLevelControl,
        IServerServiceLevelControlRevocation,
        IServerAuthorizationPolicyProvider
    {
        /// <summary>
        /// Initializes the datastore with the server configuration.
        /// </summary>
        /// <param name="serverDescription">The server description.</param>
        /// <param name="configuration">The configuration.</param>
        /// <param name="messageContext">The message context.</param>
        public ServerInternalData(
            ServerProperties serverDescription,
            ApplicationConfiguration configuration,
            IServiceMessageContext messageContext)
            : this(serverDescription, configuration, messageContext, null)
        {
        }

        /// <summary>
        /// Initializes the datastore with the server configuration.
        /// </summary>
        /// <param name="serverDescription">The server description.</param>
        /// <param name="configuration">The configuration.</param>
        /// <param name="messageContext">The message context.</param>
        /// <param name="timeProvider">The time provider used for all
        /// time / duration calculations performed by the server, or
        /// <c>null</c> to use <see cref="TimeProvider.System"/>.</param>
        public ServerInternalData(
            ServerProperties serverDescription,
            ApplicationConfiguration configuration,
            IServiceMessageContext messageContext,
            TimeProvider? timeProvider)
            : this(serverDescription, configuration, messageContext, timeProvider, null)
        {
        }

        /// <summary>
        /// Initializes the datastore with the server configuration.
        /// </summary>
        /// <param name="serverDescription">The server description.</param>
        /// <param name="configuration">The configuration.</param>
        /// <param name="messageContext">The message context.</param>
        /// <param name="timeProvider">The time provider used for all
        /// time / duration calculations performed by the server, or
        /// <c>null</c> to use <see cref="TimeProvider.System"/>.</param>
        /// <param name="securityPolicies">The policy set the server resolves
        /// security policy URIs against, or <c>null</c> to use
        /// <see cref="SecurityPolicies.Default"/>.</param>
        public ServerInternalData(
            ServerProperties serverDescription,
            ApplicationConfiguration configuration,
            IServiceMessageContext messageContext,
            TimeProvider? timeProvider,
            ISecurityPolicyRegistry? securityPolicies)
        {
            TimeProvider = timeProvider ?? TimeProvider.System;
            SecurityPolicyRegistry = securityPolicies ?? SecurityPolicies.Default;
            m_serverDescription = serverDescription;
            m_configuration = configuration;
            MessageContext = messageContext;

            m_endpointAddresses = [];

            foreach (string baseAddresses in m_configuration.ServerConfiguration!.BaseAddresses)
            {
                Uri? url = Utils.ParseUri(baseAddresses);

                if (url != null)
                {
                    m_endpointAddresses.Add(url);
                }
            }

            NamespaceUris = MessageContext.NamespaceUris;
            Factory = MessageContext.Factory;

            // the transports decode and encode the messages with the same table
            ServerUris = MessageContext.ServerUris;
            TypeTree = new TypeTable(NamespaceUris);
            HistorianRegistry = new Historian.HistorianProviderRegistry(NamespaceUris);

            // the server uri is the first one in the server table.
            if (ServerUris.Count > 0)
            {
                ServerUris.Update([]);
            }
            ServerUris.Append(m_configuration.ApplicationUri!);

            // create the default system context.
            DefaultSystemContext = new ServerSystemContext(this);
        }

        /// <summary>
        /// Initializes server internals with a preconstructed status owner, without starting runtime workers.
        /// </summary>
        /// <param name="serverDescription">The server description.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="messageContext">The message context.</param>
        /// <param name="timeProvider">The server time provider, or null for the system clock.</param>
        /// <param name="securityPolicies">The security policies, or null for the default registry.</param>
        /// <param name="status">The status owned by these internals.</param>
        internal ServerInternalData(
            ServerProperties serverDescription,
            ApplicationConfiguration configuration,
            IServiceMessageContext messageContext,
            TimeProvider? timeProvider,
            ISecurityPolicyRegistry? securityPolicies,
            ServerStatusValue status)
            : this(serverDescription, configuration, messageContext, timeProvider, securityPolicies)
        {
            m_status = status ?? throw new ArgumentNullException(nameof(status));
        }

        /// <summary>
        /// Frees resources by running the asynchronous disposal core synchronously.
        /// </summary>
        /// <remarks>
        /// Callers should prefer <see cref="DisposeAsync"/>. If <see cref="DisposeAsync"/> has already run,
        /// this method is a no-op.
        /// </remarks>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Frees resources asynchronously.
        /// </summary>
        /// <remarks>
        /// This is the preferred disposal path. A subsequent call to <see cref="Dispose()"/> is a no-op.
        /// </remarks>
        public async ValueTask DisposeAsync()
        {
            await DisposeAsyncCore().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Runs the asynchronous disposal core synchronously when disposing managed resources.
        /// </summary>
        /// <param name="disposing">
        /// <c>true</c> to release managed resources; <c>false</c> to release only unmanaged resources.
        /// </param>
        /// <remarks>
        /// If <see cref="DisposeAsyncCore"/> has already run, this method is a no-op.
        /// </remarks>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing && Volatile.Read(ref m_disposed) == 0)
            {
#pragma warning disable CA2012 // Owner-approved sync dispose path blocks here; TODO: remove if contract changes.
                DisposeAsyncCore().GetAwaiter().GetResult();
#pragma warning restore CA2012
            }
        }

        /// <summary>
        /// An overrideable version of asynchronous dispose.
        /// </summary>
        /// <remarks>
        /// This method performs the full managed-resource cleanup. <see cref="Dispose()"/> calls this method
        /// synchronously when callers use the synchronous disposal path.
        /// </remarks>
        /// <exception cref="AggregateException"></exception>
        protected virtual async ValueTask DisposeAsyncCore()
        {
            if (Interlocked.Exchange(ref m_disposed, 1) != 0)
            {
                return;
            }

            List<Exception>? disposalErrors = null;
            Historian.HistorianBuilder[] historianBuilders;
            lock (m_historianBuildersLock)
            {
                historianBuilders = [.. m_historianBuilders];
                m_historianBuilders.Clear();
            }
            foreach (Historian.HistorianBuilder builder in historianBuilders)
            {
                try
                {
                    await builder.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    disposalErrors ??= [];
                    disposalErrors.Add(exception);
                }
            }

            try
            {
                await DrainRoleStateBindingAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                disposalErrors ??= [];
                disposalErrors.Add(exception);
            }

            try
            {
                if (m_nodeManager is IAsyncDisposable asyncNodeManager)
                {
                    await asyncNodeManager.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    (m_nodeManager as IDisposable)?.Dispose();
                }
            }
            catch (Exception exception)
            {
                disposalErrors ??= [];
                disposalErrors.Add(exception);
            }

            // a failing role manager must not skip the cleanup below; a registered
            // role manager stays with its owner.
            try
            {
                if (m_ownsRoleManager)
                {
                    (RoleManager as IDisposable)?.Dispose();
                }
            }
            catch (Exception exception)
            {
                disposalErrors ??= [];
                disposalErrors.Add(exception);
            }
            RoleManager = null!;
            // a factory-created resource manager may throw; the cleanup below still runs.
            try
            {
                if (m_ownsResourceManager)
                {
                    m_resourceManager?.Dispose();
                }
            }
            catch (Exception exception)
            {
                disposalErrors ??= [];
                disposalErrors.Add(exception);
            }
            m_resourceManager = null;
            m_requestManager?.Dispose();
            m_requestManager = null;
            m_aggregateManager?.Dispose();
            m_aggregateManager = null;
            m_modellingRulesManager?.Dispose();
            m_modellingRulesManager = null;
            m_conformanceUnitsManager?.Dispose();
            m_conformanceUnitsManager = null;
            m_nodeManager = null;
            Volatile.Write(ref m_master, null);
            m_serverNodeManager = null;
            m_diagnostics = null;
            m_capabilities = null;
            ServerConfiguration = null;
            NamespaceMetadata = null;
            // each consumer is disposed on its own, so a failure of one still disposes
            // the others and the owned components below; disposal runs once.
            // The session count handlers are detached in any case, so a registered
            // session manager reused by a later start does not keep these internals.
            if (m_sessionManager != null)
            {
                m_sessionManager.SessionCreated -= OnSessionCountChanged;
                m_sessionManager.SessionClosing -= OnSessionCountChanged;
            }
            try
            {
                if (m_ownsSessionManager)
                {
                    (m_sessionManager as IDisposable)?.Dispose();
                }
            }
            catch (Exception exception)
            {
                disposalErrors ??= [];
                disposalErrors.Add(exception);
            }
            m_sessionManager = null;
            try
            {
                ISubscriptionManager? ownedSubscriptionManager =
                    m_ownsSubscriptionManager ? m_subscriptionManager : null;
                if (ownedSubscriptionManager is IAsyncDisposable asyncSubscriptionManager)
                {
                    await asyncSubscriptionManager.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    (ownedSubscriptionManager as IDisposable)?.Dispose();
                }
            }
            catch (Exception exception)
            {
                disposalErrors ??= [];
                disposalErrors.Add(exception);
            }
            m_subscriptionManager = null;
            try
            {
                if (m_ownsMonitoredItemQueueFactory)
                {
                    m_monitoredItemQueueFactory?.Dispose();
                }
            }
            catch (Exception exception)
            {
                disposalErrors ??= [];
                disposalErrors.Add(exception);
            }
            m_monitoredItemQueueFactory = null;

            // components a factory created for this start, disposed after their
            // consumers (the session and subscription managers) have drained.
            object[] ownedComponents;
            lock (m_ownedComponents)
            {
                ownedComponents = [.. m_ownedComponents];
                m_ownedComponents.Clear();
            }
            for (int ii = ownedComponents.Length - 1; ii >= 0; ii--)
            {
                try
                {
                    if (ownedComponents[ii] is IAsyncDisposable asyncComponent)
                    {
                        await asyncComponent.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        (ownedComponents[ii] as IDisposable)?.Dispose();
                    }
                }
                catch (Exception exception)
                {
                    disposalErrors ??= [];
                    disposalErrors.Add(exception);
                }
            }
            (AliasNameStoreRegistry as IDisposable)?.Dispose();
            (HistorianRegistry as IDisposable)?.Dispose();
            if (disposalErrors != null)
            {
                throw new AggregateException(
                    "One or more server resources failed during shutdown.",
                    disposalErrors);
            }
        }

        void Historian.IHistorianBuilderRegistry.RegisterHistorianBuilder(
            Historian.HistorianBuilder builder)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            lock (m_historianBuildersLock)
            {
                if (Volatile.Read(ref m_disposed) != 0)
                {
                    throw new ObjectDisposedException(nameof(ServerInternalData));
                }
                if (!m_historianBuilders.Contains(builder))
                {
                    m_historianBuilders.Add(builder);
                }
            }
        }

        void Historian.IHistorianBuilderRegistry.UnregisterHistorianBuilder(
            Historian.HistorianBuilder builder)
        {
            if (builder == null)
            {
                throw new ArgumentNullException(nameof(builder));
            }
            lock (m_historianBuildersLock)
            {
                m_historianBuilders.Remove(builder);
            }
        }

        /// <summary>
        /// Stops role reconciliation before shutdown deletes the address space.
        /// </summary>
        internal async ValueTask DrainRoleStateBindingAsync()
        {
            RoleStateBinding? binding = m_roleStateBinding;
            if (binding != null)
            {
                await binding.DisposeAsync().ConfigureAwait(false);
                Interlocked.CompareExchange(ref m_roleStateBinding, null, binding);
            }
        }

        /// <summary>
        /// The server-wide registry of OPC UA Part 17 alias-name stores.
        /// Surfaces through the optional
        /// <see cref="AliasNames.IAliasNameStoreRegistryProvider"/>
        /// interface so consumers can discover it without any change to
        /// <see cref="IServerInternal"/>; never <c>null</c>.
        /// </summary>
        public AliasNames.IAliasNameStoreRegistry AliasNameStoreRegistry { get; }
            = new AliasNames.AliasNameStoreRegistry();

        /// <summary>
        /// A snapshot of the transport listeners currently bound to the
        /// server. Populated by <see cref="StandardServer"/> once
        /// listeners are opened so consumers such as
        /// <see cref="ServerConfigurationService"/> can fan-out post-
        /// response channel cuts per OPC UA Part 12 §7.10.9.
        /// </summary>
        /// <remarks>
        /// Returns an empty list before listeners are bound or after the
        /// server has shut them down. Surfaced through the optional
        /// <see cref="ITransportListenerRegistryProvider"/> interface so
        /// external/mocked <see cref="IServerInternal"/> implementations
        /// remain unaffected.
        /// </remarks>
        public IReadOnlyList<ITransportListener> TransportListeners
            => m_transportListeners ?? [];

        /// <summary>
        /// Called by <see cref="StandardServer"/> after listeners are
        /// bound (or torn down) to make them visible to downstream
        /// consumers via <see cref="ITransportListenerRegistryProvider"/>.
        /// </summary>
        /// <param name="listeners">
        /// The current listener registry. Passing <c>null</c> resets to
        /// an empty snapshot.
        /// </param>
        public void SetTransportListenerRegistry(IReadOnlyList<ITransportListener>? listeners)
        {
            m_transportListeners = listeners;
        }

        /// <summary>
        /// A snapshot of the endpoints currently advertised by the server,
        /// populated by <see cref="StandardServer"/> once endpoints are
        /// created so <see cref="ServerConfigurationService"/> can enforce the
        /// OPC UA Part 12 §7.10.7 endpoint-reference rule for
        /// <c>DeleteCertificate</c>. Surfaced through the optional
        /// <see cref="IServerEndpointRegistryProvider"/> interface so
        /// external/mocked <see cref="IServerInternal"/> implementations
        /// remain unaffected.
        /// </summary>
        public ArrayOf<EndpointDescription> ServerEndpoints => m_serverEndpoints;

        /// <summary>
        /// Called by <see cref="StandardServer"/> after the endpoints are
        /// created (or torn down) to make them visible to downstream
        /// consumers via <see cref="IServerEndpointRegistryProvider"/>.
        /// </summary>
        /// <param name="endpoints">The current endpoint set.</param>
        public void SetServerEndpoints(ArrayOf<EndpointDescription> endpoints)
        {
            m_serverEndpoints = endpoints;
        }

        /// <summary>
        /// The role permissions of the nodes without <c>RolePermissions</c> in
        /// a namespace without <c>DefaultRolePermissions</c>, set by
        /// <see cref="StandardServer"/> before the node managers start. Empty
        /// when the server applies no default.
        /// </summary>
        public ArrayOf<RolePermissionType> NamespaceDefaultRolePermissions { get; init; }

        /// <summary>
        /// The server-wide registry of Part 11 historian providers.
        /// Surfaces through the optional
        /// <see cref="Historian.IHistorianRegistryProvider"/> interface so
        /// consumers can discover it without any change to
        /// <see cref="IServerInternal"/>; never <c>null</c>.
        /// </summary>
        public Historian.IHistorianProviderRegistry HistorianRegistry { get; }

        /// <summary>
        /// The time provider used for all time / duration calculations
        /// performed by the server. Surfaces through the optional
        /// <see cref="ITimeProviderProvider"/> interface so consumers can
        /// discover it without any change to <see cref="IServerInternal"/>;
        /// never <c>null</c>.
        /// </summary>
        public TimeProvider TimeProvider { get; }

        /// <summary>
        /// The policy set the server resolves security policy URIs against.
        /// Surfaces through the optional
        /// <see cref="ISecurityPolicyRegistryProvider"/> interface so consumers
        /// can discover it without any change to
        /// <see cref="IServerInternal"/>; never <c>null</c>.
        /// </summary>
        public ISecurityPolicyRegistry SecurityPolicyRegistry { get; }

        /// <summary>
        /// The validator the server checks peer certificates with. Surfaces
        /// through the optional <see cref="ICertificateValidatorProvider"/>
        /// interface; <c>null</c> until the hosting server supplies one.
        /// </summary>
        public ICertificateValidatorEx? CertificateValidator { get; set; }

        /// <summary>
        /// The session manager to use with the server.
        /// </summary>
        /// <value>The session manager.</value>
        /// <remarks>
        /// Bound while the server starts, before any node manager is created, so node
        /// manager constructors and startup callbacks see it.
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// The server is not bound yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public ISessionManager SessionManager => m_sessionManager ?? throw NotBound(nameof(SessionManager));

        /// <summary>
        /// The session manager, or <see langword="null"/> before it is bound and after
        /// the server shut down. For code that may run outside the bound lifetime.
        /// </summary>
        internal ISessionManager? BoundSessionManager => m_sessionManager;

        /// <inheritdoc/>
        public IRoleManager RoleManager { get; private set; } = new RoleManager();

        /// <inheritdoc/>
        public IServerIdentityRegistry IdentityRegistry { get; } = new ServerIdentityRegistry();

        /// <inheritdoc/>
        public UserManagement.IUserManagement? UserManagement { get; private set; }

        /// <summary>
        /// The subscription manager to use with the server.
        /// </summary>
        /// <value>The subscription manager.</value>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public ISubscriptionManager SubscriptionManager => m_subscriptionManager ?? throw NotBound(nameof(SubscriptionManager));

        /// <summary>
        /// <see cref="SubscriptionManager"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal ISubscriptionManager? BoundSubscriptionManager => m_subscriptionManager;

        /// <summary>
        /// Closes the bind phase. Subsystems are bound once, while the server starts;
        /// every attempt to bind one after this fails.
        /// </summary>
        /// <remarks>
        /// Calling this more than once is harmless. It is deliberately not on
        /// <see cref="IServerInternal"/>: only the server that owns the startup sequence
        /// decides when binding is over.
        /// </remarks>
        public void CompleteBindPhase()
        {
            m_bindPhaseComplete = true;
        }

        /// <summary>
        /// Stores the MasterNodeManager and the server node manager
        /// </summary>
        /// <remarks>
        /// Binding the master node manager also binds the server node manager and its components, because
        /// they are reached through it and have no independent lifetime.
        /// </remarks>
        /// <param name="nodeManager">The node manager.</param>
        [MemberNotNull(
            nameof(m_nodeManager),
            nameof(m_serverNodeManager),
            nameof(m_diagnostics),
            nameof(m_capabilities))]
        public void SetNodeManager(IMasterNodeManager nodeManager)
        {
            ThrowIfBindPhaseComplete();
            // The stack's master registers its capabilities when it is created; a custom IMasterNodeManager
            // has none, which leaves BoundMasterServices null.
            Volatile.Write(ref m_master, NodeManagerGenerationRegistry.ServicesOf(nodeManager));
            m_nodeManager = nodeManager;
            m_serverNodeManager = nodeManager.ServerNodeManager!;
            m_diagnostics = nodeManager.ServerNodeManager?.Diagnostics!;
            m_capabilities = nodeManager.ServerNodeManager?.Capabilities!;
            ServerConfiguration = nodeManager.ServerNodeManager?.ServerConfiguration;
            NamespaceMetadata = nodeManager.ServerNodeManager?.NamespaceMetadata;
        }

        /// <summary>
        /// Stores the MainNodeManagerFactory
        /// </summary>
        /// <param name="mainNodeManagerFactory">The main node manager factory.</param>
        [MemberNotNull(nameof(m_mainNodeManagerFactory))]
        public void SetMainNodeManagerFactory(IMainNodeManagerFactory mainNodeManagerFactory)
        {
            ThrowIfBindPhaseComplete();
            m_mainNodeManagerFactory = mainNodeManagerFactory;
        }

        /// <summary>
        /// Sets the EventManager, the ResourceManager, the RequestManager and the AggregateManager.
        /// </summary>
        /// <param name="eventManager">The event manager.</param>
        /// <param name="resourceManager">The resource manager.</param>
        /// <param name="requestManager">The request manager.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        [MemberNotNull(
            nameof(m_eventManager),
            nameof(m_resourceManager),
            nameof(m_requestManager),
            nameof(m_serverObject),
            nameof(m_status),
            nameof(m_serverDiagnostics))]
        public async ValueTask CreateServerObjectAsync(
            EventManager eventManager,
            ResourceManager resourceManager,
            RequestManager requestManager,
            CancellationToken cancellationToken = default)
        {
            ThrowIfBindPhaseComplete();
            m_eventManager = eventManager;
            m_resourceManager = resourceManager;
            m_requestManager = requestManager;

            // create the server object.
            await CreateServerObjectAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Stores the SessionManager, the SubscriptionManager in the datastore.
        /// </summary>
        /// <param name="sessionManager">The session manager.</param>
        /// <param name="subscriptionManager">The subscription manager.</param>
        /// <exception cref="ArgumentNullException"><paramref name="sessionManager"/> is <c>null</c>.</exception>
        [MemberNotNull(nameof(m_sessionManager), nameof(m_subscriptionManager))]
        public void SetSessionManager(
            ISessionManager sessionManager,
            ISubscriptionManager subscriptionManager)
        {
            SetSessionManager(sessionManager, subscriptionManager, ownsSubscriptionManager: true);
        }

        /// <summary>
        /// Stores the session and subscription managers, with the ownership of the
        /// subscription manager. A session manager bound before keeps its ownership.
        /// </summary>
        /// <param name="sessionManager">The session manager.</param>
        /// <param name="subscriptionManager">The subscription manager.</param>
        /// <param name="ownsSubscriptionManager"><c>true</c> to dispose the subscription
        /// manager with the datastore; <c>false</c> when the caller owns it.</param>
        [MemberNotNull(nameof(m_sessionManager), nameof(m_subscriptionManager))]
        internal void SetSessionManager(
            ISessionManager sessionManager,
            ISubscriptionManager subscriptionManager,
            bool ownsSubscriptionManager)
        {
            ThrowIfBindPhaseComplete();
            BindSessionManagerCore(
                sessionManager ?? throw new ArgumentNullException(nameof(sessionManager)),
                ownsSessionManager: true);
            m_subscriptionManager = subscriptionManager ?? throw new ArgumentNullException(nameof(subscriptionManager));
            m_ownsSubscriptionManager = ownsSubscriptionManager;
            UpdateServerServiceLevel();
        }

        /// <summary>
        /// Binds the session manager on its own, before the node managers start.
        /// </summary>
        /// <remarks>
        /// The node managers start before the subscription manager exists, because a
        /// subscription manager restores durable subscriptions into their address
        /// space. Their startup callbacks still see the session manager, which has no
        /// such dependency. <see cref="SetSessionManager(ISessionManager, ISubscriptionManager)"/> later binds the same
        /// session manager together with the subscription manager.
        /// </remarks>
        /// <param name="sessionManager">The started session manager.</param>
        /// <param name="ownsSessionManager"><c>true</c> to dispose the session manager
        /// with the datastore; <c>false</c> when the caller owns it.</param>
        [MemberNotNull(nameof(m_sessionManager))]
        internal void BindSessionManager(ISessionManager sessionManager, bool ownsSessionManager = true)
        {
            ThrowIfBindPhaseComplete();
            BindSessionManagerCore(
                sessionManager ?? throw new ArgumentNullException(nameof(sessionManager)),
                ownsSessionManager);
        }

        /// <summary>
        /// Binds a session manager; rebinding the bound one keeps its ownership.
        /// </summary>
        [MemberNotNull(nameof(m_sessionManager))]
        private void BindSessionManagerCore(ISessionManager sessionManager, bool ownsSessionManager)
        {
            if (ReferenceEquals(m_sessionManager, sessionManager))
            {
                return;
            }

            m_ownsSessionManager = ownsSessionManager;

            if (m_sessionManager != null)
            {
                m_sessionManager.SessionCreated -= OnSessionCountChanged;
                m_sessionManager.SessionClosing -= OnSessionCountChanged;
            }

            m_sessionManager = sessionManager;
            sessionManager.SessionCreated += OnSessionCountChanged;
            sessionManager.SessionClosing += OnSessionCountChanged;
        }

        /// <summary>
        /// Stores the MonitoredItemQueueFactory in the datastore.
        /// </summary>
        /// <param name="monitoredItemQueueFactory">The MonitoredItemQueueFactory.</param>
        [MemberNotNull(nameof(m_monitoredItemQueueFactory))]
        public void SetMonitoredItemQueueFactory(
            IMonitoredItemQueueFactory monitoredItemQueueFactory)
        {
            SetMonitoredItemQueueFactory(monitoredItemQueueFactory, ownsFactory: true);
        }

        /// <summary>
        /// Stores the MonitoredItemQueueFactory in the datastore.
        /// </summary>
        /// <param name="monitoredItemQueueFactory">The MonitoredItemQueueFactory.</param>
        /// <param name="ownsFactory"><c>true</c> to dispose the factory with the datastore;
        /// <c>false</c> when the caller owns it.</param>
        [MemberNotNull(nameof(m_monitoredItemQueueFactory))]
        public void SetMonitoredItemQueueFactory(
            IMonitoredItemQueueFactory monitoredItemQueueFactory,
            bool ownsFactory)
        {
            ThrowIfBindPhaseComplete();
            m_monitoredItemQueueFactory = monitoredItemQueueFactory;
            m_ownsMonitoredItemQueueFactory = ownsFactory;
        }

        /// <summary>
        /// Stores the Subscriptionstore in the datastore.
        /// </summary>
        /// <param name="subscriptionStore">The subscriptionstore.</param>
        [MemberNotNull(nameof(m_subscriptionStore))]
        public void SetSubscriptionStore(ISubscriptionStore subscriptionStore)
        {
            ThrowIfBindPhaseComplete();
            m_subscriptionStore = subscriptionStore;
        }

        /// <summary>
        /// Sets the portable HistoryRead continuation store.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        [MemberNotNull(nameof(HistoryContinuationPointStore))]
        public void SetHistoryContinuationPointStore(
            IHistoryContinuationPointStore historyContinuationPointStore)
        {
            ThrowIfBindPhaseComplete();
            HistoryContinuationPointStore = historyContinuationPointStore ?? throw new ArgumentNullException(nameof(historyContinuationPointStore));
        }

        /// <inheritdoc/>
        public void SetRoleManager(IRoleManager roleManager)
        {
            SetRoleManager(roleManager, ownsRoleManager: true);
        }

        /// <summary>
        /// Sets the role manager with its ownership.
        /// </summary>
        /// <param name="roleManager">The role manager.</param>
        /// <param name="ownsRoleManager"><c>true</c> to dispose the role manager with
        /// the datastore; <c>false</c> when the caller owns it.</param>
        internal void SetRoleManager(IRoleManager roleManager, bool ownsRoleManager)
        {
            ThrowIfBindPhaseComplete();
            RoleManager = roleManager ?? throw new ArgumentNullException(nameof(roleManager));
            m_ownsRoleManager = ownsRoleManager;
        }

        /// <inheritdoc/>
        public void SetUserManagement(UserManagement.IUserManagement userManagement)
        {
            ThrowIfBindPhaseComplete();
            UserManagement = userManagement ?? throw new ArgumentNullException(nameof(userManagement));
        }

        /// <inheritdoc/>
        public IServerAuthorizationPolicy AuthorizationPolicy { get; private set; } = ServerAuthorizationPolicy.Default;

        /// <summary>
        /// Sets the authorization policy that every administrator check of the server consults.
        /// </summary>
        /// <param name="authorizationPolicy">The policy.</param>
        /// <exception cref="ArgumentNullException"><paramref name="authorizationPolicy"/> is <c>null</c>.</exception>
        public void SetAuthorizationPolicy(IServerAuthorizationPolicy authorizationPolicy)
        {
            ThrowIfBindPhaseComplete();
            AuthorizationPolicy = authorizationPolicy ?? throw new ArgumentNullException(nameof(authorizationPolicy));
        }

        /// <summary>
        /// The sink that receives every audit event the server reports while
        /// <see cref="Auditing"/> is enabled. The default publishes the event in the address space.
        /// </summary>
        public IAuditEventSink AuditEventSink => m_auditEventSink ??= new AddressSpaceAuditEventSink(this);

        /// <summary>
        /// Keeps the UrisVersion while the server is not running, or <see langword="null"/>.
        /// </summary>
        internal IUrisVersionStore? UrisVersionStore { get; private set; }

        /// <summary>
        /// The least UrisVersion the server may start with: greater than any it had in a
        /// previous run, or 0 if none is known.
        /// </summary>
        internal uint FirstUrisVersion { get; private set; }

        /// <summary>
        /// Sets the store for the UrisVersion, before the Server object is created.
        /// </summary>
        /// <param name="urisVersionStore">The store.</param>
        /// <param name="firstUrisVersion">The least value to start with, or 0.</param>
        internal void SetUrisVersionStore(IUrisVersionStore urisVersionStore, uint firstUrisVersion)
        {
            ThrowIfBindPhaseComplete();
            UrisVersionStore = urisVersionStore;
            FirstUrisVersion = firstUrisVersion;
        }

        /// <summary>
        /// Sets the sink that receives the audit events of the server.
        /// </summary>
        /// <param name="auditEventSink">The sink.</param>
        /// <exception cref="ArgumentNullException"><paramref name="auditEventSink"/> is <c>null</c>.</exception>
        public void SetAuditEventSink(IAuditEventSink auditEventSink)
        {
            ThrowIfBindPhaseComplete();
            m_auditEventSink = auditEventSink ?? throw new ArgumentNullException(nameof(auditEventSink));
        }

        /// <summary>
        /// Publishes an audit event in the address space of the server, through the Server object
        /// and its notifiers. This is the default <see cref="AuditEventSink"/>.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="e">The audit event.</param>
        public void PublishAuditEvent(ISystemContext context, AuditEventState e)
        {
            PublishEvent(context, e);
        }

        /// <summary>
        /// Publishes an audit event in the address space of the server asynchronously, through
        /// the Server object and its notifiers, without blocking on a full event channel.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="e">The audit event.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public ValueTask PublishAuditEventAsync(
            ISystemContext context,
            AuditEventState e,
            CancellationToken cancellationToken = default)
        {
            return PublishEventAsync(context, e, cancellationToken);
        }

        /// <inheritdoc/>
        public IRebasableNodeIdFactory? NodeIdFactory { get; private set; }

        /// <summary>
        /// Binds the factory that NodeManagers mint runtime NodeIds with.
        /// </summary>
        /// <remarks>
        /// Bound before the NodeManagers are created, so that each one picks
        /// the factory up in its constructor. Passing <c>null</c> leaves every
        /// NodeManager on its own default.
        /// </remarks>
        /// <param name="nodeIdFactory">The factory, or <c>null</c>.</param>
        public void SetNodeIdFactory(IRebasableNodeIdFactory? nodeIdFactory)
        {
            ThrowIfBindPhaseComplete();
            NodeIdFactory = nodeIdFactory;
        }

        /// <inheritdoc/>
        public bool? DetectNodeIdCollisions { get; private set; }

        /// <summary>
        /// Binds the server-wide answer to whether NodeManagers watch for
        /// NodeId collisions.
        /// </summary>
        /// <param name="detectNodeIdCollisions">
        /// Whether to watch, or <c>null</c> to leave each factory on its own
        /// default.
        /// </param>
        public void SetNodeIdCollisionDetection(bool? detectNodeIdCollisions)
        {
            ThrowIfBindPhaseComplete();
            DetectNodeIdCollisions = detectNodeIdCollisions;
        }

        /// <summary>
        /// Refuses a bind once the server has finished starting. A subsystem that could be
        /// swapped underneath a running server would leave every component that already
        /// resolved it holding the previous instance.
        /// </summary>
        /// <param name="member">The bind operation being attempted.</param>
        /// <exception cref="ServiceResultException">The bind phase is over.</exception>
        private void ThrowIfBindPhaseComplete([CallerMemberName] string member = "")
        {
            if (m_bindPhaseComplete)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidState,
                    "{0} ran after the server finished starting. Subsystems are bound once, " +
                    "during startup; supply one through the matching StandardServer.Create* " +
                    "override or by registering it in the service container.",
                    member);
            }
        }

        /// <summary>
        /// Stores the AggregateManager in the datastore.
        /// </summary>
        /// <param name="aggregateManager">The AggregateManager.</param>
        [MemberNotNull(nameof(m_aggregateManager))]
        public void SetAggregateManager(AggregateManager aggregateManager)
        {
            ThrowIfBindPhaseComplete();
            m_aggregateManager = aggregateManager;
        }

        /// <summary>
        /// Stores the ModellingRulesManager in the datastore.
        /// </summary>
        /// <param name="modellingRulesManager">The ModellingRulesManager.</param>
        [MemberNotNull(nameof(m_modellingRulesManager))]
        public void SetModellingRulesManager(ModellingRulesManager modellingRulesManager)
        {
            ThrowIfBindPhaseComplete();
            m_modellingRulesManager = modellingRulesManager;
        }

        /// <summary>
        /// Stores the ConformanceUnitsManager in the datastore.
        /// </summary>
        /// <param name="conformanceUnitsManager">The ConformanceUnitsManager.</param>
        [MemberNotNull(nameof(m_conformanceUnitsManager))]
        public void SetConformanceUnitsManager(ConformanceUnitsManager conformanceUnitsManager)
        {
            ThrowIfBindPhaseComplete();
            m_conformanceUnitsManager = conformanceUnitsManager;
        }

        /// <summary>
        /// The endpoint addresses used by the server.
        /// </summary>
        /// <value>The endpoint addresses.</value>
        public IEnumerable<Uri> EndpointAddresses => m_endpointAddresses;

        /// <summary>
        /// The context to use when serializing/deserializing extension objects.
        /// </summary>
        /// <value>The message context.</value>
        public IServiceMessageContext MessageContext { get; }

        /// <summary>
        /// The default system context for the server.
        /// </summary>
        /// <value>The default system context.</value>
        public ServerSystemContext DefaultSystemContext { get; }

        /// <inheritdoc/>
        public ServerSystemContext CreateSystemContext(ISession session)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }

            return DefaultSystemContext.Copy(session);
        }

        /// <inheritdoc/>
        public T? FindPredefinedNode<T>(NodeId nodeId) where T : NodeState
        {
            return m_serverNodeManager?.FindPredefinedNode<T>(nodeId);
        }

        /// <inheritdoc/>
        public IEnumerable<T> FindNodeManagers<T>() where T : class
        {
            IMasterNodeManager? nodeManager = m_nodeManager;
            if (nodeManager == null)
            {
                return [];
            }

            return [.. nodeManager.AsyncNodeManagers.OfType<T>()];
        }

        /// <summary>
        /// The table of namespace uris known to the server.
        /// </summary>
        /// <value>The namespace URIs.</value>
        public NamespaceTable NamespaceUris { get; }

        /// <summary>
        /// The table of remote server uris known to the server.
        /// </summary>
        /// <value>The server URIs.</value>
        public StringTable ServerUris { get; }

        /// <summary>
        /// The factory used to create encodeable objects that the server understands.
        /// </summary>
        /// <value>The factory.</value>
        public IEncodeableFactory Factory { get; }

        /// <summary>
        /// The datatypes, object types and variable types known to the server.
        /// </summary>
        /// <value>The type tree.</value>
        /// <remarks>
        /// The type tree table is a global object that all components of a server have access to.
        /// Node managers must populate this table with all types that they define.
        /// This object is thread safe.
        /// </remarks>
        public TypeTable TypeTree { get; }

        /// <summary>
        /// The master node manager for the server.
        /// </summary>
        /// <value>The node manager.</value>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public IMasterNodeManager NodeManager => m_nodeManager ?? throw NotBound(nameof(NodeManager));

        /// <summary>
        /// <see cref="NodeManager"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal IMasterNodeManager? BoundNodeManager => m_nodeManager;

        /// <summary>
        /// The capabilities of the bound <see cref="NodeManager"/> when it is the stack's master node manager,
        /// otherwise <see langword="null"/>, also when the server was given a custom <see cref="IMasterNodeManager"/>.
        /// </summary>
        internal IMasterNodeManagerServices? BoundMasterServices =>
            Volatile.Read(ref m_master) is { } master && ReferenceEquals(master, m_nodeManager) ? master : null;

        /// <inheritdoc/>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public IMainNodeManagerFactory MainNodeManagerFactory => m_mainNodeManagerFactory ?? throw NotBound(nameof(MainNodeManagerFactory));

        /// <summary>
        /// <see cref="MainNodeManagerFactory"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal IMainNodeManagerFactory? BoundMainNodeManagerFactory => m_mainNodeManagerFactory;

        /// <inheritdoc/>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public IServerNodeManager ServerNodeManager => m_serverNodeManager ?? throw NotBound(nameof(ServerNodeManager));

        /// <summary>
        /// <see cref="ServerNodeManager"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal IServerNodeManager? BoundServerNodeManager => m_serverNodeManager;

        /// <inheritdoc/>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public IServerDiagnostics Diagnostics => m_diagnostics ?? throw NotBound(nameof(Diagnostics));

        /// <summary>
        /// <see cref="Diagnostics"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal IServerDiagnostics? BoundDiagnostics => m_diagnostics;

        /// <inheritdoc/>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public IServerCapabilitiesRegistry Capabilities => m_capabilities ?? throw NotBound(nameof(Capabilities));

        /// <summary>
        /// <see cref="Capabilities"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal IServerCapabilitiesRegistry? BoundCapabilities => m_capabilities;

        /// <inheritdoc/>
        public IServerConfigurationService? ServerConfiguration { get; private set; }

        /// <inheritdoc/>
        public INamespaceMetadataService? NamespaceMetadata { get; private set; }

        /// <summary>
        /// The manager for events that all components use to queue events that occur.
        /// </summary>
        /// <value>The event manager.</value>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public EventManager EventManager => m_eventManager ?? throw NotBound(nameof(EventManager));

        /// <summary>
        /// <see cref="EventManager"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal EventManager? BoundEventManager => m_eventManager;

        /// <summary>
        /// A manager for localized resources that components can use to localize text.
        /// </summary>
        /// <value>The resource manager.</value>
        /// <remarks>
        /// Bound while the server starts, before any node manager is created.
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// The server is not bound yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public ResourceManager ResourceManager => m_resourceManager ?? throw NotBound(nameof(ResourceManager));

        /// <summary>
        /// The resource manager, or <see langword="null"/> before it is bound and after
        /// the server shut down.
        /// </summary>
        internal ResourceManager? BoundResourceManager => m_resourceManager;

        /// <summary>
        /// A manager for outstanding requests that allows components to receive notifications if the timeout or are cancelled.
        /// </summary>
        /// <value>The request manager.</value>
        /// <remarks>
        /// Bound while the server starts, before any node manager is created.
        /// </remarks>
        /// <exception cref="InvalidOperationException">
        /// The server is not bound yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public RequestManager RequestManager => m_requestManager ?? throw NotBound(nameof(RequestManager));

        /// <summary>
        /// The request manager, or <see langword="null"/> before it is bound and after
        /// the server shut down.
        /// </summary>
        internal RequestManager? BoundRequestManager => m_requestManager;

        /// <summary>
        /// Takes ownership of a component a factory created for this start: it is
        /// disposed when these internals are, after the session and subscription
        /// managers have drained. A component added twice is disposed once.
        /// </summary>
        /// <param name="component">The component.</param>
        internal void AddOwnedComponent(object component)
        {
            if (component is not IDisposable and not IAsyncDisposable)
            {
                return;
            }
            lock (m_ownedComponents)
            {
                foreach (object owned in m_ownedComponents)
                {
                    if (ReferenceEquals(owned, component))
                    {
                        return;
                    }
                }
                m_ownedComponents.Add(component);
            }
        }

        /// <summary>
        /// Binds the resource and request managers as soon as they are created, before
        /// any node manager is created. <see cref="CreateServerObjectAsync(EventManager, ResourceManager, RequestManager, CancellationToken)"/>
        /// binds the same instances again.
        /// </summary>
        /// <param name="resourceManager">The resource manager.</param>
        /// <param name="requestManager">The request manager.</param>
        [MemberNotNull(nameof(m_resourceManager), nameof(m_requestManager))]
        internal void BindRequestManagers(ResourceManager resourceManager, RequestManager requestManager)
        {
            BindRequestManagers(resourceManager, requestManager, ownsResourceManager: true);
        }

        /// <summary>
        /// Binds the resource and request managers.
        /// </summary>
        /// <param name="resourceManager">The resource manager.</param>
        /// <param name="requestManager">The request manager.</param>
        /// <param name="ownsResourceManager"><c>false</c> when the caller owns the
        /// resource manager, so shutdown does not dispose it.</param>
        [MemberNotNull(nameof(m_resourceManager), nameof(m_requestManager))]
        internal void BindRequestManagers(
            ResourceManager resourceManager,
            RequestManager requestManager,
            bool ownsResourceManager)
        {
            ThrowIfBindPhaseComplete();
            m_ownsResourceManager = ownsResourceManager;
            m_resourceManager = resourceManager ?? throw new ArgumentNullException(nameof(resourceManager));
            m_requestManager = requestManager ?? throw new ArgumentNullException(nameof(requestManager));
        }

        /// <summary>
        /// The failure of a read of a manager outside the lifetime it is bound for.
        /// </summary>
        private InvalidOperationException NotBound(string member)
        {
            if (Volatile.Read(ref m_disposed) != 0)
            {
                return new ObjectDisposedException(
                    nameof(ServerInternalData),
                    $"The server has shut down; its {member} is no longer available.");
            }
            return new InvalidOperationException(
                $"The server is not bound yet; its {member} is bound while the server starts.");
        }

        /// <summary>
        /// A manager for aggregate calculators supported by the server.
        /// </summary>
        /// <value>The aggregate manager.</value>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public AggregateManager AggregateManager => m_aggregateManager ?? throw NotBound(nameof(AggregateManager));

        /// <summary>
        /// <see cref="AggregateManager"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal AggregateManager? BoundAggregateManager => m_aggregateManager;

        /// <summary>
        /// A manager for modelling rules supported by the server.
        /// </summary>
        /// <value>The modelling rules manager.</value>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public ModellingRulesManager ModellingRulesManager => m_modellingRulesManager ?? throw NotBound(nameof(ModellingRulesManager));

        /// <summary>
        /// <see cref="ModellingRulesManager"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal ModellingRulesManager? BoundModellingRulesManager => m_modellingRulesManager;

        /// <summary>
        /// A manager for the conformance units and server profiles the server
        /// advertises.
        /// </summary>
        /// <value>The conformance units manager.</value>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public ConformanceUnitsManager ConformanceUnitsManager => m_conformanceUnitsManager ?? throw NotBound(nameof(ConformanceUnitsManager));

        /// <summary>
        /// <see cref="ConformanceUnitsManager"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal ConformanceUnitsManager? BoundConformanceUnitsManager => m_conformanceUnitsManager;

        /// <inheritdoc/>
        /// <remarks>
        /// Null until the catalog is bound, as the provider contract allows; startup
        /// cleanup and generation reclaim read it before that.
        /// </remarks>
        ConformanceUnitsManager? IConformanceUnitsManagerProvider.ConformanceUnitsManager => m_conformanceUnitsManager;

        /// <summary>
        /// The manager for active sessions.
        /// </summary>
        /// <value>The session manager.</value>
        ISessionManager IServerInternal.SessionManager => SessionManager;

        /// <summary>
        /// The manager for active subscriptions.
        /// </summary>
        ISubscriptionManager IServerInternal.SubscriptionManager => SubscriptionManager;

        /// <summary>
        /// The factory for durable monitored item queues
        /// </summary>
        /// <remarks>
        /// Optional: <see langword="null"/> when the server has no durable queue
        /// factory, and before it is bound. It does not throw, because null is a valid
        /// bound value; the non-nullable type is kept for compatibility.
        /// </remarks>
        public IMonitoredItemQueueFactory MonitoredItemQueueFactory => m_monitoredItemQueueFactory!;

        /// <summary>
        /// <see cref="MonitoredItemQueueFactory"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal IMonitoredItemQueueFactory? BoundMonitoredItemQueueFactory => m_monitoredItemQueueFactory;

        /// <summary>
        /// The store to persist and retrieve subscriptions
        /// </summary>
        /// <remarks>
        /// Optional: <see langword="null"/> when the server keeps no durable
        /// subscriptions, and before it is bound. It does not throw, because null is a
        /// valid bound value; the non-nullable type is kept for compatibility.
        /// </remarks>
        public ISubscriptionStore SubscriptionStore => m_subscriptionStore!;

        /// <summary>
        /// <see cref="SubscriptionStore"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal ISubscriptionStore? BoundSubscriptionStore => m_subscriptionStore;

        /// <inheritdoc/>
        public IHistoryContinuationPointStore? HistoryContinuationPointStore { get; private set; }

        /// <inheritdoc/>
        public ITelemetryContext Telemetry => MessageContext.Telemetry;

        /// <summary>
        /// Gets or sets the current state of the server.
        /// </summary>
        /// <value>The state of the current.</value>
        public ServerState CurrentState
        {
            get
            {
                lock (m_diagnosticsLock)
                {
                    return NonThreadSafeStatus.Value.State;
                }
            }
            set
            {
                lock (m_diagnosticsLock)
                {
                    NonThreadSafeStatus.Value.State = value;
                }
            }
        }

        /// <summary>
        /// Returns the Server object node
        /// </summary>
        /// <value>
        /// The Server object node, or <see langword="null"/> before startup creates it.
        /// </value>
        /// <remarks>
        /// Not guarded: startup creates the Server object after the node managers have
        /// built their address spaces, and node managers read it as
        /// <see langword="null"/> while they do (they link their roots to
        /// <c>Server</c> by NodeId instead).
        /// </remarks>
        public ServerObjectState ServerObject => m_serverObject!;

        /// <summary>
        /// <see cref="ServerObject"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal ServerObjectState? BoundServerObject => m_serverObject;

        /// <summary>
        /// Applies an update to the server diagnostics while holding the server's
        /// diagnostics lock.
        /// </summary>
        /// <remarks>
        /// Replaces the former <c>DiagnosticsLock</c> and <c>DiagnosticsWriteLock</c>
        /// properties. The server owns its lock and never hands it out, so callers cannot
        /// participate in - or deadlock against - the server's locking order. The
        /// diagnostic nodes are marked dirty inside the critical section; the old
        /// <c>DiagnosticsWriteLock</c> getter did that outside the lock it then returned.
        /// </remarks>
        /// <param name="update">The mutation to apply to the diagnostics.</param>
        /// <exception cref="ArgumentNullException">Thrown if update is null.</exception>
        public void UpdateServerDiagnostics(
            Action<ServerDiagnosticsSummaryDataType> update)
        {
            if (update == null)
            {
                throw new ArgumentNullException(nameof(update));
            }

            lock (m_diagnosticsLock)
            {
                // The diagnostics are created with the server object during startup; a request
                // rejected before that (e.g. Bad_ServerHalted) has nothing to count yet.
                if (m_serverDiagnostics == null)
                {
                    return;
                }

                update.Invoke(ServerDiagnostics);

                // mark diagnostic nodes dirty
                m_diagnostics?.ForceDiagnosticsScan();
            }
        }

        /// <summary>
        /// Guards the server diagnostics and the server status value, which is constructed
        /// with this same lock so the two stay mutually exclusive. Never exposed: callers
        /// reach the diagnostics through <see cref="UpdateServerDiagnostics"/>, and the
        /// status through <see cref="CurrentState"/> and <see cref="UpdateServerStatus"/>.
        /// </summary>
        private readonly Lock m_diagnosticsLock = new();

        /// <summary>
        /// Whether the startup sequence has finished binding subsystems.
        /// </summary>
        private volatile bool m_bindPhaseComplete;

        /// <summary>
        /// Returns the diagnostics structure for the server.
        /// </summary>
        /// <value>The server diagnostics.</value>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        public ServerDiagnosticsSummaryDataType ServerDiagnostics => m_serverDiagnostics ?? throw NotBound(nameof(ServerDiagnostics));

        /// <summary>
        /// <see cref="ServerDiagnostics"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal ServerDiagnosticsSummaryDataType? BoundServerDiagnostics => m_serverDiagnostics;

        /// <summary>
        /// Whether the server is currently running.
        /// </summary>
        /// <value>
        /// <c>true</c> if this instance is running; otherwise, <c>false</c>.
        /// </value>
        /// <remarks>
        /// This flag is set to false when the server shuts down. Threads running should check this flag whenever
        /// they return from a blocking operation. If it is false the thread should clean up and terminate.
        /// </remarks>
        public bool IsRunning
        {
            get
            {
                if (m_status == null)
                {
                    return false;
                }

                lock (m_diagnosticsLock)
                {
                    // NoConfiguration (OPC 10000-5 §12.6, OPC 10000-12 G.2):
                    // the server is running but waits for its configuration;
                    // it still serves requests, for example to be provisioned.
                    if (NonThreadSafeStatus.Value.State is ServerState.Running or ServerState.NoConfiguration)
                    {
                        return true;
                    }

                    if (NonThreadSafeStatus.Value.State == ServerState.Shutdown &&
                        NonThreadSafeStatus.Value.SecondsTillShutdown > 0)
                    {
                        return true;
                    }

                    return false;
                }
            }
        }

        /// <summary>
        /// Whether the server is collecting diagnostics.
        /// </summary>
        /// <value><c>true</c> if diagnostics are enabled; otherwise, <c>false</c>.</value>
        public bool DiagnosticsEnabled
        {
            get
            {
                if (m_diagnostics == null)
                {
                    return false;
                }

                return m_diagnostics.DiagnosticsEnabled;
            }
        }

        /// <summary>
        /// Status but non thread safe - internal so not part of public api
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The server has not bound it yet, or has shut down
        /// (<see cref="ObjectDisposedException"/>).
        /// </exception>
        internal ServerStatusValue NonThreadSafeStatus => m_status ?? throw NotBound(nameof(NonThreadSafeStatus));

        /// <summary>
        /// <see cref="NonThreadSafeStatus"/>, or <see langword="null"/> while it is not bound.
        /// </summary>
        internal ServerStatusValue? BoundNonThreadSafeStatus => m_status;

        /// <summary>
        /// Closes the specified session.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="sessionId">The session identifier.</param>
        /// <param name="deleteSubscriptions">if set to <c>true</c> subscriptions are to be deleted.</param>
        /// <param name="cancellationToken">The cancellationToken</param>
        public async ValueTask CloseSessionAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            CancellationToken cancellationToken = default)
        {
            await TryCloseSessionAsync(context, sessionId, deleteSubscriptions, false, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Closes the specified session and reports whether this call performed the teardown.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="sessionId">The session identifier.</param>
        /// <param name="deleteSubscriptions">if set to <c>true</c> subscriptions are to be deleted.</param>
        /// <param name="alreadyClaimed">
        /// <c>true</c> when the caller has already marked the session closing itself.
        /// </param>
        /// <param name="cancellationToken">The cancellationToken</param>
        /// <returns>
        /// <c>false</c> when another close of the same session was already in progress.
        /// </returns>
        internal async ValueTask<bool> TryCloseSessionAsync(
            OperationContext context,
            NodeId sessionId,
            bool deleteSubscriptions,
            bool alreadyClaimed = false,
            CancellationToken cancellationToken = default)
        {
            // Only the first caller to mark the session closing performs the teardown. If the
            // session is already closing another close is in progress, so return without racing it.
            if (!alreadyClaimed && !MarkSessionClosing(sessionId))
            {
                return false;
            }

            CancellationToken closeCancellationToken = CancellationToken.None;

            try
            {
                // OPC 10000-4 5.7.2.1: when a Session is terminated, all outstanding requests on
                // the Session are aborted with Bad_SessionClosed. The CloseSession request that
                // drives this close is the one request that must still complete normally. This
                // runs inside the try, so a failure here cannot leave the Session marked closing
                // but still registered.
                m_requestManager?.CancelSessionRequests(
                    sessionId,
                    GetRequestId(context),
                    StatusCodes.BadSessionClosed);

                await NodeManager.SessionClosingAsync(
                    context,
                    sessionId,
                    deleteSubscriptions,
                    closeCancellationToken)
                    .ConfigureAwait(false);
                // A subscription manager view (a test double) owns no subscriptions.
                if (Opc.Ua.Server.SubscriptionManager.Resolve(SubscriptionManager) is { } subscriptionManager)
                {
                    await subscriptionManager
                        .SessionClosingAsync(
                            context,
                            sessionId,
                            deleteSubscriptions,
                            closeCancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                // The Session is marked closing for good, so it must not be left registered and
                // serving when a NodeManager or the SubscriptionManager fails to tear its state
                // down. The original failure still propagates to the caller.
                await Opc.Ua.Server.SessionManager.Require(SessionManager)
                    .CloseSessionAsync(sessionId, closeCancellationToken)
                    .ConfigureAwait(false);
            }

            return true;
        }

        /// <summary>
        /// Returns the id of the request a server-internal close runs for, or 0 when the close
        /// was not requested by a client (timeout or termination pass no context).
        /// </summary>
        private static uint GetRequestId(OperationContext? context)
        {
            return context?.RequestId ?? 0;
        }

        /// <summary>
        /// Marks the session as closing so that nothing creates new state for it while it is being
        /// torn down. The mark lives on the Session itself, because every caller that has to test
        /// it already holds the Session, and it is never cleared: a Session that started closing is
        /// on its way out.
        /// </summary>
        /// <param name="sessionId">The session being closed.</param>
        /// <returns>
        /// <c>true</c> when this call marked the session closing (or the session is unknown and the
        /// teardown should still proceed); <c>false</c> when the session was already closing.
        /// </returns>
        private bool MarkSessionClosing(NodeId sessionId)
        {
            foreach (ISession session in SessionManager.GetSessions())
            {
                if (session.Id == sessionId)
                {
                    return SessionTermination.TryClaimClose(session);
                }
            }

            return true;
        }

        /// <summary>
        /// Deletes the specified subscription.
        /// </summary>
        /// <param name="subscriptionId">The subscription identifier.</param>
        /// <param name="cancellationToken">The cancellation token</param>
        public async ValueTask DeleteSubscriptionAsync(uint subscriptionId, CancellationToken cancellationToken = default)
        {
            // the server deletes it on its own (an expired or abandoned subscription), not
            // on behalf of the owning Session.
            using OperationContext context = OperationContext.CreateServerInitiated();
            await Opc.Ua.Server.SubscriptionManager.Require(SubscriptionManager)
                .DeleteSubscriptionAsync(context, subscriptionId, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Called by any component to report a global event.
        /// </summary>
        /// <param name="e">The event.</param>
        public void ReportEvent(IFilterTarget e)
        {
            ReportEvent(DefaultSystemContext, e);
        }

        /// <summary>
        /// Called by any component to report a global event.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="e">The event.</param>
        /// <remarks>
        /// An audit event (an <see cref="AuditEventState"/>) is not published directly: it is
        /// dropped while <see cref="Auditing"/> is off and otherwise handed to
        /// <see cref="AuditEventSink"/>, like the events of the <c>AuditEvents.Report*</c>
        /// helpers, so a host sink also sees the audit events that node managers raise
        /// (condition, program and configuration audit events). An occurrence that reaches the
        /// server through several root notifiers within one publication is delivered to the sink
        /// once, as the Server object publishes it once.
        /// </remarks>
        public void ReportEvent(ISystemContext context, IFilterTarget e)
        {
            if (e is AuditEventState auditEvent)
            {
                if (!Auditing)
                {
                    // do not report auditing events if server Auditing flag is false
                    return;
                }

                bool firstVisit = m_auditSinkVisit.TryBeginEventDelivery(auditEvent, out IDisposable scope);
                using (scope)
                {
                    if (firstVisit)
                    {
                        AuditEventSink.ReportAuditEvent(context, auditEvent);
                    }
                }
                return;
            }

            PublishEvent(context, e);
        }

        /// <summary>
        /// Publishes an event through the event manager and the Server object.
        /// </summary>
        private void PublishEvent(ISystemContext context, IFilterTarget e)
        {
            m_eventManager?.AdmitEvent(context, e);
            m_serverObject?.ReportEvent(context, e);
        }

        /// <summary>
        /// Publishes an event through the event manager and the Server object asynchronously.
        /// </summary>
        private ValueTask PublishEventAsync(ISystemContext context, IFilterTarget e, CancellationToken cancellationToken)
        {
            NodeState? serverObject = m_serverObject;
            if (serverObject == null)
            {
                return default;
            }

            EventManager.AdmitEvent(context, e);
            return serverObject.ReportEventAsync(context, e, cancellationToken);
        }

        /// <summary>
        /// Called by any component to asynchronously report a global event.
        /// </summary>
        /// <param name="e">The event.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public ValueTask ReportEventAsync(IFilterTarget e, CancellationToken cancellationToken = default)
        {
            return ReportEventAsync(DefaultSystemContext, e, cancellationToken);
        }

        /// <summary>
        /// Called by any component to asynchronously report a global event, awaiting an asynchronous
        /// report sink so the caller is never blocked.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="e">The event.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public ValueTask ReportEventAsync(
            ISystemContext context,
            IFilterTarget e,
            CancellationToken cancellationToken = default)
        {
            if (e is AuditEventState auditEvent)
            {
                if (!Auditing)
                {
                    // do not report auditing events if server Auditing flag is false
                    return default;
                }

                return ReportAuditEventFromNotifierAsync(context, auditEvent, cancellationToken);
            }

            return PublishEventAsync(context, e, cancellationToken);
        }

        /// <summary>
        /// Delivers an audit event reported through <see cref="ReportEventAsync(ISystemContext, IFilterTarget, CancellationToken)"/>
        /// to the sink once per publication, awaiting an <see cref="IAsyncAuditEventSink"/> (the
        /// default sink, and a composite that contains it) so a full event channel never blocks
        /// the caller and the caller's cancellation is observed.
        /// </summary>
        private async ValueTask ReportAuditEventFromNotifierAsync(
            ISystemContext context,
            AuditEventState auditEvent,
            CancellationToken cancellationToken)
        {
            bool firstVisit = m_auditSinkVisit.TryBeginEventDelivery(auditEvent, out IDisposable scope);
            using (scope)
            {
                if (!firstVisit)
                {
                    return;
                }

                IAuditEventSink sink = AuditEventSink;
                if (sink is IAsyncAuditEventSink asyncSink)
                {
                    await asyncSink.ReportAuditEventAsync(context, auditEvent, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    sink.ReportAuditEvent(context, auditEvent);
                }
            }
        }

        /// <summary>
        /// Updates the server status safely.
        /// </summary>
        /// <param name="action">Action to perform on the server status object.</param>
        /// <exception cref="ArgumentNullException"><paramref name="action"/> is <c>null</c>.</exception>
        public void UpdateServerStatus(Action<ServerStatusValue> action)
        {
            if (action == null)
            {
                throw new ArgumentNullException(nameof(action));
            }

            lock (m_diagnosticsLock)
            {
                action.Invoke(NonThreadSafeStatus);
            }
        }

        /// <inheritdoc/>
        public bool Auditing { get; private set; }

        /// <inheritdoc/>
        public ISystemContext DefaultAuditContext => DefaultSystemContext.Copy();

        /// <inheritdoc/>
        public void ReportAuditEvent(ISystemContext context, AuditEventState e)
        {
            if (!Auditing)
            {
                // do not report auditing events if server Auditing flag is false
                return;
            }

            AuditEventSink.ReportAuditEvent(context, e);
        }

        /// <summary>
        /// Sets the startup level before the Server object is created and listeners are opened.
        /// </summary>
        internal void SetInitialServiceLevel(byte level)
        {
            if (m_serverObject != null)
            {
                throw new InvalidOperationException("Set the initial level before creating the Server object.");
            }
            m_initialServiceLevel = level;
        }

        /// <inheritdoc/>
        public Action<byte> ClaimServiceLevelControl()
        {
            lock (m_serviceLevelLock)
            {
                if (m_serviceLevelOwner is not null)
                {
                    throw new InvalidOperationException("Server.ServiceLevel already has an explicit provider.");
                }
                if (m_serverObject?.ServiceLevel == null)
                {
                    throw new InvalidOperationException("Server.ServiceLevel is not available.");
                }
                var owner = new ServiceLevelWriter(this);
                m_serviceLevelOwner = owner;
                return owner.Publish;
            }
        }

        void IServerServiceLevelControlRevocation.ReleaseServiceLevelControl(Action<byte> writer)
        {
            if (writer is null)
            {
                throw new ArgumentNullException(nameof(writer));
            }
            if (writer.Target is not ServiceLevelWriter owner)
            {
                throw new ArgumentException("The writer was not issued by this server.", nameof(writer));
            }
            lock (m_serviceLevelLock)
            {
                if (ReferenceEquals(m_serviceLevelOwner, owner))
                {
                    m_serviceLevelOwner = null;
                }
            }
        }

        private void PublishServiceLevel(ServiceLevelWriter owner, byte level)
        {
            lock (m_serviceLevelLock)
            {
                if (!ReferenceEquals(m_serviceLevelOwner, owner))
                {
                    throw new InvalidOperationException(
                        "The service-level writer no longer owns publication.");
                }
                ServerObjectState serverObject = m_serverObject ?? throw NotBound(nameof(ServerObject));
                serverObject.ServiceLevel!.Value = level;
                serverObject.ServiceLevel.Timestamp = TimeProvider.GetUtcNow().UtcDateTime;
                serverObject.ServiceLevel.ClearChangeMasks(DefaultSystemContext, false);
            }
        }

        ///<summary>
        /// Updates Server.ServiceLevel after the session count changes.
        /// </summary>
        private void OnSessionCountChanged(ISession session, SessionEventReason reason)
        {
            UpdateServerServiceLevel();
        }

        /// <summary>
        /// Recomputes Server.ServiceLevel from current session-establishment headroom.
        /// </summary>
        private void UpdateServerServiceLevel()
        {
            if (m_serverObject?.ServiceLevel == null || m_sessionManager is not { } sessionManager)
            {
                return;
            }

            int currentSessionCount = sessionManager.GetSessions().Count;
            int maxSessionCount = m_configuration.ServerConfiguration!.MaxSessionCount;
            byte targetServiceLevel = ServerServiceLevelCalculator.CalculateTarget(
                currentSessionCount,
                maxSessionCount);

            lock (m_serviceLevelLock)
            {
                if (m_serviceLevelOwner is not null)
                {
                    return;
                }
                byte currentServiceLevel = m_serverObject.ServiceLevel.Value;

                if (currentServiceLevel < ServiceLevels.HealthyMinimum)
                {
                    return;
                }

                if (!ServerServiceLevelCalculator.ShouldUpdate(currentServiceLevel, targetServiceLevel))
                {
                    return;
                }

                m_serverObject.ServiceLevel.Value = targetServiceLevel;
                m_serverObject.ServiceLevel.Timestamp = TimeProvider.GetUtcNow().UtcDateTime;
                m_serverObject.ServiceLevel.ClearChangeMasks(DefaultSystemContext, false);
            }
        }

        /// <summary>
        /// Creates the ServerObject and attaches it to the NodeManager.
        /// </summary>
        [MemberNotNull(
            nameof(m_serverObject),
            nameof(m_status),
            nameof(m_serverDiagnostics))]
        private async ValueTask CreateServerObjectAsync(CancellationToken cancellationToken = default)
        {
            // get the server object.
            ServerObjectState serverObject = m_serverObject =
                ServerNodeManager.FindPredefinedNode<ServerObjectState>(ObjectIds.Server);

            // update server capabilities.
            ServerCapabilitiesState serverCapabilities = serverObject.ServerCapabilities!;
            serverObject.ServiceLevel!.Value = m_initialServiceLevel;
            serverCapabilities.LocaleIdArray!.Value = ResourceManager
                .GetAvailableLocales();
            serverCapabilities.ServerProfileArray!.Value =
            [
                .. m_configuration.ServerConfiguration!.ServerProfileArray
            ];

            BaseVariableState conformanceUnits = ServerNodeManager.FindPredefinedNode<BaseVariableState>(
                VariableIds.Server_ServerCapabilities_ConformanceUnits);
            conformanceUnits?.Value = Variant.From(Array.Empty<QualifiedName>().ToArrayOf());

            serverCapabilities.MinSupportedSampleRate!.Value = m_configuration.ServerConfiguration
                .MinSupportedSamplingInterval;
            serverCapabilities.MaxBrowseContinuationPoints!.Value = (ushort)
                m_configuration.ServerConfiguration.MaxBrowseContinuationPoints;
            serverCapabilities.MaxQueryContinuationPoints!.Value = (ushort)
                m_configuration.ServerConfiguration.MaxQueryContinuationPoints;
            serverCapabilities.MaxHistoryContinuationPoints!.Value = (ushort)
                m_configuration.ServerConfiguration.MaxHistoryContinuationPoints;
            serverCapabilities.MaxArrayLength!.Value = (uint)
                m_configuration.TransportQuotas!.MaxArrayLength;
            serverCapabilities.MaxStringLength!.Value = (uint)
                m_configuration.TransportQuotas.MaxStringLength;
            serverCapabilities.MaxByteStringLength!.Value = (uint)
                m_configuration.TransportQuotas.MaxByteStringLength;
            serverCapabilities.MaxSessions!.Value = (uint)
                m_configuration.ServerConfiguration.MaxSessionCount;
            serverCapabilities.MaxSubscriptions!.Value = (uint)
                m_configuration.ServerConfiguration.MaxSubscriptionCount;

            // Expose MaxSubscriptionsPerSession (Optional property on
            // ServerCapabilitiesType per Part 5 §6.3) using the configured
            // global MaxSubscriptionCount as the per-session ceiling — the
            // SDK doesn't track per-session limits separately at this
            // layer. The node itself is lazy-added by
            // ServerNodeManager.LoadPredefinedNodesAsync.
            serverCapabilities.MaxSubscriptionsPerSession!.Value = (uint)Math.Max(1,
                m_configuration.ServerConfiguration.MaxSubscriptionCount);

            // Monitored item limits enforced by the SubscriptionManager (zero means the
            // server does not impose a limit) and the data queue cap applied when the
            // queue size of a monitored item is revised (Part 5 §6.3.2).
            serverCapabilities.MaxMonitoredItems?.Value = (uint)Math.Max(0,
                m_configuration.ServerConfiguration.MaxMonitoredItemCount);
            serverCapabilities.MaxMonitoredItemsPerSubscription?.Value = (uint)Math.Max(0,
                m_configuration.ServerConfiguration.MaxMonitoredItemsPerSubscription);
            // EventFilter limits enforced when an event item is created or modified (zero
            // means no limit): the select clauses by configuration, the where clause
            // elements by ContentFilter.MaxElementCount.
            serverCapabilities.MaxSelectClauseParameters?.Value = (uint)Math.Max(0,
                m_configuration.ServerConfiguration.MaxSelectClauseParameters);
            serverCapabilities.MaxWhereClauseParameters?.Value = ContentFilter.MaxElementCount;
            serverCapabilities.MaxMonitoredItemsQueueSize?.Value = (uint)Math.Max(0,
                m_configuration.ServerConfiguration.DurableSubscriptionsEnabled
                    ? Math.Max(
                        m_configuration.ServerConfiguration.MaxNotificationQueueSize,
                        m_configuration.ServerConfiguration.MaxDurableNotificationQueueSize)
                    : m_configuration.ServerConfiguration.MaxNotificationQueueSize);

            // Operational-limit Properties: per Part 5 §6.3.4, any exposed
            // operational-limit Property shall have a non-zero value.
            // ServerNodeManager.LoadPredefinedNodesAsync lazy-adds the
            // typed slots for every Property; here we either set the value
            // when the configured value is non-zero, or null out the typed
            // slot so the Property is not exposed in the address space.
            OperationLimitsState? operationLimits = serverCapabilities.OperationLimits;
            OperationLimits configOperationLimits = m_configuration.ServerConfiguration
                .OperationLimits;
            if (operationLimits != null && configOperationLimits != null)
            {
                operationLimits.MaxNodesPerRead = ApplyOrHide(
                    operationLimits.MaxNodesPerRead, configOperationLimits.MaxNodesPerRead);
                operationLimits.MaxNodesPerHistoryReadData = ApplyOrHide(
                    operationLimits.MaxNodesPerHistoryReadData,
                    configOperationLimits.MaxNodesPerHistoryReadData);
                operationLimits.MaxNodesPerHistoryReadEvents = ApplyOrHide(
                    operationLimits.MaxNodesPerHistoryReadEvents,
                    configOperationLimits.MaxNodesPerHistoryReadEvents);
                operationLimits.MaxNodesPerWrite = ApplyOrHide(
                    operationLimits.MaxNodesPerWrite, configOperationLimits.MaxNodesPerWrite);
                operationLimits.MaxNodesPerHistoryUpdateData = ApplyOrHide(
                    operationLimits.MaxNodesPerHistoryUpdateData,
                    configOperationLimits.MaxNodesPerHistoryUpdateData);
                operationLimits.MaxNodesPerHistoryUpdateEvents = ApplyOrHide(
                    operationLimits.MaxNodesPerHistoryUpdateEvents,
                    configOperationLimits.MaxNodesPerHistoryUpdateEvents);
                operationLimits.MaxNodesPerMethodCall = ApplyOrHide(
                    operationLimits.MaxNodesPerMethodCall,
                    configOperationLimits.MaxNodesPerMethodCall);
                operationLimits.MaxNodesPerBrowse = ApplyOrHide(
                    operationLimits.MaxNodesPerBrowse, configOperationLimits.MaxNodesPerBrowse);
                operationLimits.MaxNodesPerRegisterNodes = ApplyOrHide(
                    operationLimits.MaxNodesPerRegisterNodes,
                    configOperationLimits.MaxNodesPerRegisterNodes);
                operationLimits.MaxNodesPerTranslateBrowsePathsToNodeIds = ApplyOrHide(
                    operationLimits.MaxNodesPerTranslateBrowsePathsToNodeIds,
                    configOperationLimits.MaxNodesPerTranslateBrowsePathsToNodeIds);
                operationLimits.MaxNodesPerNodeManagement = ApplyOrHide(
                    operationLimits.MaxNodesPerNodeManagement,
                    configOperationLimits.MaxNodesPerNodeManagement);
                operationLimits.MaxMonitoredItemsPerCall = ApplyOrHide(
                    operationLimits.MaxMonitoredItemsPerCall,
                    configOperationLimits.MaxMonitoredItemsPerCall);
            }

            // setup PublishSubscribe Status State value
            const PubSubState pubSubState = PubSubState.Disabled;

            BaseVariableState default_PubSubState =
                ServerNodeManager.FindPredefinedNode<BaseVariableState>(
                    VariableIds.PublishSubscribe_Status_State);
            default_PubSubState.Value = Variant.From(pubSubState);

            // setup value for SupportedTransportProfiles
            BaseVariableState default_SupportedTransportProfiles =
                ServerNodeManager.FindPredefinedNode<BaseVariableState>(
                    VariableIds.PublishSubscribe_SupportedTransportProfiles);
            default_SupportedTransportProfiles.Value = "uadp";

            // setup callbacks for dynamic values.
            serverObject.NamespaceArray!.ValueSource = VariableValueSource.Callback(OnReadNamespaceArray);
            serverObject.NamespaceArray.MinimumSamplingInterval = 1000;

            serverObject.ServerArray!.ValueSource = VariableValueSource.Callback(OnReadServerArray);
            serverObject.ServerArray.MinimumSamplingInterval = 1000;

            // UrisVersion starts at the startup time (Part 5 §6.3.1, Part 4 §7.43) and is raised
            // on every change of the tables; a read catches up with a change no caller reported.
            // Like NamespaceArray and ServerArray it is sampled, so monitored items see a table
            // change no caller reported as well.
            if (serverObject.UrisVersion is { } urisVersion)
            {
                urisVersion.ValueSource = VariableValueSource.Callback(OnReadUrisVersion);
                urisVersion.MinimumSamplingInterval = 1000;
                ServerUrisVersion.Update(this);
            }

            // LocalTime is the offset of the server time zone and whether it includes the
            // daylight saving correction (Part 5 §6.3.1, Part 3 §8.28); it is computed on
            // every read so a daylight saving change is reported without a restart.
            if (serverObject.LocalTime is { } localTime)
            {
                localTime.Value = GetLocalTimeZone();
                // nothing reports a daylight saving change, so monitored items sample the value.
                localTime.ValueSource = new CallbackValueSource(
                    CallbackValueSource.FromHandlers(OnReadLocalTime).Read)
                {
                    ReportsChanges = false
                };
                localTime.MinimumSamplingInterval = 1000;
            }

            // the diagnostics collection can be enabled and disabled by an administrator
            // (Part 5 §6.3.3); the user access level grants the write access.
            serverObject.ServerDiagnostics!.EnabledFlag!.AccessLevel = AccessLevels.CurrentReadOrWrite;
            serverObject.ServerDiagnostics.EnabledFlag.UserAccessLevel = AccessLevels
                .CurrentReadOrWrite;
            serverObject.ServerDiagnostics.EnabledFlag.OnReadUserAccessLevel
                = OnReadDiagnosticsEnabledFlagUserAccessLevel;
            serverObject.ServerDiagnostics.EnabledFlag.ValueSource = new CallbackValueSource(
                CallbackValueSource.FromHandlers(OnReadDiagnosticsEnabledFlag).Read,
                OnWriteDiagnosticsEnabledFlagAsync);
            serverObject.ServerDiagnostics.EnabledFlag.MinimumSamplingInterval = 1000;

            // initialize status.
            DateTime nowUtc = TimeProvider.GetUtcNow().UtcDateTime;
            var serverStatus = new ServerStatusDataType
            {
                StartTime = nowUtc,
                CurrentTime = nowUtc,
                State = ServerState.Shutdown
            };

            var buildInfo = new BuildInfo
            {
                ProductName = m_serverDescription.ProductName,
                ProductUri = m_serverDescription.ProductUri,
                ManufacturerName = m_serverDescription.ManufacturerName,
                SoftwareVersion = m_serverDescription.SoftwareVersion,
                BuildNumber = m_serverDescription.BuildNumber,
                BuildDate = m_serverDescription.BuildDate
            };
            BuildInfoVariableState buildInfoVariableState =
                ServerNodeManager.FindPredefinedNode<BuildInfoVariableState>(
                    VariableIds.Server_ServerStatus_BuildInfo);
            var buildInfoVariable = new BuildInfoVariableValue(
                buildInfoVariableState,
                buildInfo,
                null);
            serverStatus.BuildInfo = buildInfoVariable.Value;

            serverObject.ServerStatus!.MinimumSamplingInterval = 1000;
            serverObject.ServerStatus.CurrentTime!.MinimumSamplingInterval = 1000;

            m_status = new ServerStatusValue(
                serverObject.ServerStatus,
                serverStatus,
                m_diagnosticsLock)
            {
                Timestamp = nowUtc,
                OnBeforeRead = OnReadServerStatus
            };

            // initialize diagnostics.
            m_serverDiagnostics = new ServerDiagnosticsSummaryDataType
            {
                ServerViewCount = 0,
                CurrentSessionCount = 0,
                CumulatedSessionCount = 0,
                SecurityRejectedSessionCount = 0,
                RejectedSessionCount = 0,
                SessionTimeoutCount = 0,
                SessionAbortCount = 0,
                PublishingIntervalCount = 0,
                CurrentSubscriptionCount = 0,
                CumulatedSubscriptionCount = 0,
                SecurityRejectedRequestsCount = 0,
                RejectedRequestsCount = 0
            };

            await Diagnostics.CreateServerDiagnosticsAsync(
                DefaultSystemContext,
                ServerDiagnostics,
                OnUpdateDiagnostics,
                cancellationToken).ConfigureAwait(false);

            // set the diagnostics enabled state.
            await Diagnostics.SetDiagnosticsEnabledAsync(
                DefaultSystemContext,
                m_configuration.ServerConfiguration.DiagnosticsEnabled,
                cancellationToken).ConfigureAwait(false);

            IServerConfigurationService? serverConfiguration = ServerConfiguration;
            if (serverConfiguration != null)
            {
                await serverConfiguration.CreateServerConfigurationAsync(
                    DefaultSystemContext,
                    m_configuration,
                    cancellationToken).ConfigureAwait(false);
            }
            if (serverConfiguration != null)
            {
                await serverConfiguration.RecoverConfigurationFileUpdateAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            // Initialize history capabilities and update Server EventNotifier accordingly
            await Capabilities.UpdateServerEventNotifierAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (IAsyncNodeManager nodeManager in NodeManager.AsyncNodeManagers)
            {
                if (nodeManager is AsyncCustomNodeManager customNodeManager)
                {
                    await customNodeManager.PublishRootNotifierReferencesAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            Auditing = m_configuration.ServerConfiguration.AuditingEnabled;
            PropertyState<bool>? auditing = serverObject.Auditing;
            auditing!.ValueSource = VariableValueSource.Callback(OnReadAuditing, OnWriteAuditing);
            auditing.Value = Auditing;
            auditing.AccessLevel = AccessLevels.CurrentRead;
            auditing.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
            auditing.MinimumSamplingInterval = 1000;

            // Wire RoleManager into the well-known role nodes per Part 18 §4.
            // The binding upgrades RoleSet to the typed RoleSetState proxy,
            // wires typed OnCall delegates on each Role's method-state
            // children, applies the SecurityAdmin + SignAndEncrypt
            // authorization gate, and raises RoleMappingRuleChangedAuditEvent
            // on every successful mutation.
            if (ServerNodeManager is AsyncCustomNodeManager serverNodeManager)
            {
                m_roleStateBinding = await RoleStateBinding
                    .BindAsync(serverNodeManager, RoleManager, this, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Per Part 5 §6.3.4, any exposed operational-limit Property shall
        /// have a non-zero value. Returns the slot unchanged with its
        /// <see cref="PropertyState{T}.Value"/> set when
        /// <paramref name="value"/> is non-zero, or <c>null</c> when the
        /// value is zero so the Property is hidden from the address space.
        /// </summary>
        private static PropertyState<uint>? ApplyOrHide(
            PropertyState<uint>? slot, uint value)
        {
            if (slot == null)
            {
                return null;
            }
            if (value == 0)
            {
                return null;
            }
            slot.Value = value;
            return slot;
        }

        /// <summary>
        /// Updates the server status before a read.
        /// </summary>
        private void OnReadServerStatus(
            ISystemContext context,
            BaseVariableValue variable,
            NodeState component)
        {
            lock (m_diagnosticsLock)
            {
                DateTime now = TimeProvider.GetUtcNow().UtcDateTime;
                NonThreadSafeStatus.Timestamp = now;
                NonThreadSafeStatus.Value.CurrentTime = now;

                // update other timestamps in NodeState objects which are used to derive the source timestamp
                if (variable is ServerStatusValue serverStatusValue &&
                    serverStatusValue.Variable is ServerStatusState serverStatusState)
                {
                    serverStatusState.Timestamp = now;
                    serverStatusState.CurrentTime!.Timestamp = now;
                    serverStatusState.State!.Timestamp = now;
                }
            }
        }

        /// <summary>
        /// Returns a copy of the namespace array.
        /// </summary>
        private ServiceResult OnReadNamespaceArray(
            NodeCallbackContext context,
            BaseVariableState node,
            ref Variant value)
        {
            value = NamespaceUris.ToArrayOf();
            return ServiceResult.Good;
        }

        /// <summary>
        /// Returns a copy of the server array.
        /// </summary>
        private ServiceResult OnReadServerArray(
            NodeCallbackContext context,
            BaseVariableState node,
            ref Variant value)
        {
            value = ServerUris.ToArrayOf();
            return ServiceResult.Good;
        }

        /// <summary>
        /// Returns the UrisVersion, raised first when a table changed since the last update.
        /// </summary>
        private ServiceResult OnReadUrisVersion(
            NodeCallbackContext context,
            BaseVariableState node,
            ref Variant value)
        {
            ServerUrisVersion.Update(this);
            value = ((PropertyState<uint>)node).Value;
            return ServiceResult.Good;
        }

        /// <summary>
        /// Returns Server.LocalTime for the current time.
        /// </summary>
        private ServiceResult OnReadLocalTime(
            NodeCallbackContext context,
            BaseVariableState node,
            ref Variant value)
        {
            value = Variant.FromStructure(GetLocalTimeZone());
            return ServiceResult.Good;
        }

        /// <summary>
        /// The offset in minutes of the server time zone at the current time and
        /// whether daylight saving time is in effect and included in the offset.
        /// </summary>
        private TimeZoneDataType GetLocalTimeZone()
        {
            DateTime nowUtc = TimeProvider.GetUtcNow().UtcDateTime;
            // a mocked TimeProvider may return no time zone.
            TimeZoneInfo timeZone = TimeProvider.LocalTimeZone ?? TimeZoneInfo.Local;
            return new TimeZoneDataType
            {
                Offset = (short)timeZone.GetUtcOffset(nowUtc).TotalMinutes,
                DaylightSavingInOffset = timeZone.IsDaylightSavingTime(nowUtc)
            };
        }

        /// <summary>
        /// Returns Diagnostics.EnabledFlag
        /// </summary>
        private ServiceResult OnReadDiagnosticsEnabledFlag(
            NodeCallbackContext context,
            BaseVariableState node,
            ref Variant value)
        {
            value = Diagnostics.DiagnosticsEnabled;
            return ServiceResult.Good;
        }

        /// <summary>
        /// Sets the Diagnostics.EnabledFlag
        /// </summary>
        private async ValueTask<AttributeWriteResult> OnWriteDiagnosticsEnabledFlagAsync(
            NodeCallbackContext context,
            BaseVariableState node,
            ValueWriteRequest request)
        {
            if (!request.Value.TryGetValue(out bool enabled))
            {
                return new AttributeWriteResult(StatusCodes.BadTypeMismatch);
            }

            await Diagnostics.SetDiagnosticsEnabledAsync(
                DefaultSystemContext,
                enabled,
                context.CancellationToken).ConfigureAwait(false);

            return new AttributeWriteResult(ServiceResult.Good);
        }

        /// <summary>
        /// Grants write access to Diagnostics.EnabledFlag only to a user with the
        /// SecurityAdmin or ConfigureAdmin role on an encrypted channel.
        /// </summary>
        private static ServiceResult OnReadDiagnosticsEnabledFlagUserAccessLevel(
            ISystemContext context,
            NodeState node,
            ref byte value)
        {
            if (!HasDiagnosticsAdminAccess(context))
            {
                value &= unchecked((byte)~AccessLevels.CurrentWrite);
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Returns true if the session of the context may change the diagnostics settings.
        /// </summary>
        private static bool HasDiagnosticsAdminAccess(ISystemContext context)
        {
            return ServiceResult.IsGood(
                RoleAuthorizationGate.Check(context, ServerAuthorizationDecision.DiagnosticsConfiguration));
        }

        /// <summary>
        /// Updates the Server.Auditing flag.
        /// </summary>
        private ServiceResult OnWriteAuditing(
            NodeCallbackContext context,
            BaseVariableState node,
            ref Variant value)
        {
            // Variant is no IConvertible: Convert.ToBoolean(object) threw here.
            if (!value.TryGetValue(out bool auditing))
            {
                return StatusCodes.BadTypeMismatch;
            }
            Auditing = auditing;
            return ServiceResult.Good;
        }

        /// <summary>
        /// Reads the Server.Auditing flag.
        /// </summary>
        private ServiceResult OnReadAuditing(
            NodeCallbackContext context,
            BaseVariableState node,
            ref Variant value)
        {
            value = Auditing;
            return ServiceResult.Good;
        }

        /// <summary>
        /// Returns a copy of the current diagnostics.
        /// </summary>
        /// <remarks>
        /// Takes the same lock every writer takes through
        /// <see cref="UpdateServerDiagnostics"/>. Locking the payload instead - which is what
        /// this callback did - meant the snapshot a client reads from the ServerDiagnostics
        /// node was never excluded from a concurrent writer.
        /// <para>
        /// <c>copy: true</c> is what makes it a snapshot. The default overload wraps the live
        /// structure in the <see cref="ExtensionObject"/> without copying it, so the caller
        /// would read the fields long after the lock was released and see them change under
        /// it - the lock would exclude nothing at all.
        /// </para>
        /// </remarks>
        private ServiceResult OnUpdateDiagnostics(
            ISystemContext context,
            NodeState node,
            ref Variant value)
        {
            lock (m_diagnosticsLock)
            {
                value = Variant.FromStructure(ServerDiagnostics, copy: true);
            }

            return ServiceResult.Good;
        }

        private readonly ServerProperties m_serverDescription;
        private readonly ApplicationConfiguration m_configuration;
        private readonly List<Uri> m_endpointAddresses;
        private readonly List<Historian.HistorianBuilder> m_historianBuilders = [];
        private readonly Lock m_historianBuildersLock = new();
        private readonly Lock m_serviceLevelLock = new();
        private byte m_initialServiceLevel = ServiceLevels.Maximum;
        private ServiceLevelWriter? m_serviceLevelOwner;
        private IAuditEventSink? m_auditEventSink;

        /// <summary>
        /// Marks the audit event sink as visited within one event publication, so an audit event
        /// that reaches the server through several root notifiers is delivered to the sink once.
        /// It is not part of the address space.
        /// </summary>
        private readonly BaseObjectState m_auditSinkVisit = new(null);

        /// <summary>
        /// Provides a revocable service-level writer tied to the current explicit owner.
        /// </summary>
        private sealed class ServiceLevelWriter(ServerInternalData owner)
        {
            /// <summary>
            /// Publishes one service-level value while this writer still owns the claim.
            /// </summary>
            /// <param name="level">The service level to publish.</param>
            public void Publish(byte level)
            {
                owner.PublishServiceLevel(this, level);
            }
        }

        private RoleStateBinding? m_roleStateBinding;
        private volatile IReadOnlyList<ITransportListener>? m_transportListeners;
        private ArrayOf<EndpointDescription> m_serverEndpoints;
        private int m_disposed;
        private bool m_ownsResourceManager = true;
        private bool m_ownsSessionManager = true;
        private bool m_ownsSubscriptionManager = true;
        private bool m_ownsRoleManager = true;
        private readonly List<object> m_ownedComponents = [];
        private ISessionManager? m_sessionManager;
        private ResourceManager? m_resourceManager;
        private RequestManager? m_requestManager;
        private ISubscriptionManager? m_subscriptionManager;
        private IMasterNodeManager? m_nodeManager;
        private IMasterNodeManagerServices? m_master;
        private IMainNodeManagerFactory? m_mainNodeManagerFactory;
        private IServerNodeManager? m_serverNodeManager;
        private IServerDiagnostics? m_diagnostics;
        private IServerCapabilitiesRegistry? m_capabilities;
        private EventManager? m_eventManager;
        private AggregateManager? m_aggregateManager;
        private ModellingRulesManager? m_modellingRulesManager;
        private ConformanceUnitsManager? m_conformanceUnitsManager;
        private IMonitoredItemQueueFactory? m_monitoredItemQueueFactory;
        private ISubscriptionStore? m_subscriptionStore;
        private ServerObjectState? m_serverObject;
        private ServerDiagnosticsSummaryDataType? m_serverDiagnostics;
        private ServerStatusValue? m_status;
        private bool m_ownsMonitoredItemQueueFactory;
    }
}
