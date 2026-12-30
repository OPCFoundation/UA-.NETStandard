// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Bindings;
using Opc.Ua.Identity;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Client
{
    /// <summary>
    /// A managed session that wraps a unmanaged <see cref="Session"/>
    /// and automatically handles connection lifecycle, reconnection
    /// with configurable policy, and server redundancy failover.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Service calls are gated during reconnect — callers transparently
    /// wait until the session is reconnected. The gating uses an
    /// <see cref="AsyncReaderWriterLock"/>: connected
    /// service calls take a reader lock (cheap, concurrent), while
    /// reconnect / failover holds the writer lock exclusively.
    /// </para>
    /// <para>
    /// This class uses composition, not inheritance, to wrap the unmanaged
    /// <see cref="Session"/>. All <see cref="ISession"/> members are
    /// delegated to the inner session.
    /// </para>
    /// </remarks>
    public partial class ManagedSession : IManagedSession,
        ModelChange.INamespaceTableRefresher
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ManagedSession"/>
        /// class. Use <c>CreateAsync</c> to create a connected
        /// instance.
        /// </summary>
        private ManagedSession(
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            ISessionFactory sessionFactory,
            IReconnectPolicy reconnectPolicy,
            IServerRedundancyHandler? redundancyHandler,
            ILogger logger,
            IUserIdentity? identity,
            IClientIdentityProvider? identityProvider,
            TimeProvider? timeProvider,
            ArrayOf<string> preferredLocales,
            string sessionName,
            uint sessionTimeout,
            bool checkDomain,
            bool transferSubscriptionsOnRecreate,
            bool poolNotifications,
            bool enableTokenReuseFailover,
            NetworkRedundancyOptions? networkRedundancy,
            ServerRedundancyOptions? serverRedundancy,
            IClientChannelManager? channelManager,
            IClientConnectGate? connectGate)
        {
            m_configuration = configuration
                ?? throw new ArgumentNullException(nameof(configuration));
            m_configuredEndpoint = endpoint
                ?? throw new ArgumentNullException(nameof(endpoint));
            m_publicationTarget = endpoint;
            SessionFactory = sessionFactory
                ?? throw new ArgumentNullException(nameof(sessionFactory));
            m_reconnectPolicy = reconnectPolicy
                ?? throw new ArgumentNullException(nameof(reconnectPolicy));
            m_redundancyHandler = redundancyHandler;
            ServerRedundancyOptions redundancyOptions = serverRedundancy ?? new ServerRedundancyOptions();
            redundancyOptions.Validate();
            m_requireRedundancyPeerIdentity = redundancyHandler != null ||
                enableTokenReuseFailover || redundancyOptions.ExpectedServerApplicationUri != null;
            m_configuredRedundancyPeerUri = redundancyOptions.ExpectedServerApplicationUri;
            m_redundancyRefreshTimeout = redundancyOptions.RefreshTimeout;
            m_peerProbeTimeout = redundancyOptions.PeerDiscoveryTimeout;
            m_probeMemberServiceLevel = redundancyHandler != null && redundancyOptions.ProbeMemberServiceLevel;
            m_maxConcurrentPeerProbes = redundancyOptions.MaxConcurrentPeerProbes;
            m_maxProbedMembers = redundancyOptions.MaxRedundantServers;
            m_probeIdentity = redundancyOptions.ProbeIdentity;
            m_memberConnections = redundancyOptions.MemberConnections;
            m_logger = logger
                ?? throw new ArgumentNullException(nameof(logger));
            m_identity = identity;
            m_identityProvider = identityProvider;
            m_timeProvider = timeProvider ?? TimeProvider.System;
            m_maxTotalReconnectTime = reconnectPolicy is ReconnectPolicy policy
                ? policy.MaxTotalReconnectTime
                : ReconnectPolicy.DefaultMaxTotalReconnectTime;
            m_preferredLocales = preferredLocales;
            m_sessionName = sessionName;
            m_sessionTimeout = sessionTimeout;
            m_checkDomain = checkDomain;
            m_transferSubscriptionsOnRecreate = transferSubscriptionsOnRecreate;
            m_poolNotifications = poolNotifications;
            m_enableTokenReuseFailover = enableTokenReuseFailover;
            m_networkEndpointSelector = networkRedundancy == null ||
                networkRedundancy.AlternateEndpoints.IsEmpty
                    ? null
                    : new NetworkRedundancyEndpointSelector(
                        endpoint,
                        networkRedundancy.AlternateEndpoints);
            m_channelManager = channelManager;
            m_connectGate = connectGate;

            StateMachine = new ConnectionStateMachine(
                reconnectPolicy,
                logger,
                m_maxTotalReconnectTime,
                m_timeProvider);
            m_serviceLock.BeforeReaderLockAsync = WaitForServiceAvailabilityAsync;

            WireStateMachineCallbacks();
            SubscribeCertificateChanges();
            if (redundancyHandler != null &&
                redundancyOptions.ServiceLevelMonitoringInterval is TimeSpan monitoringInterval)
            {
                m_monitorServiceLevel = true;
                m_backgroundWork.Run(
                    "MonitorServiceLevel",
                    shutdown => MonitorServiceLevelAsync(monitoringInterval, shutdown));
            }
        }

        /// <summary>
        /// Creates a new <see cref="ManagedSession"/> that is connected
        /// to the specified endpoint.
        /// </summary>
        /// <param name="configuration">The application configuration.
        /// </param>
        /// <param name="endpoint">The configured endpoint to connect to.
        /// </param>
        /// <param name="sessionFactory">The session factory to use for
        /// creating sessions.</param>
        /// <param name="identity">Optional user identity.</param>
        /// <param name="reconnectPolicy">Optional reconnect policy.
        /// Defaults to <see cref="ReconnectPolicy"/>.</param>
        /// <param name="redundancyHandler">Optional redundancy handler.
        /// </param>
        /// <param name="telemetry">Optional telemetry context.</param>
        /// <param name="sessionName">The session name.</param>
        /// <param name="sessionTimeout">Session timeout in ms.</param>
        /// <param name="preferredLocales">Preferred locales.</param>
        /// <param name="checkDomain">Whether to check the domain in
        /// the server certificate.</param>
        /// <param name="engineFactory">Optional subscription engine
        /// factory. Defaults to <see cref="DefaultSubscriptionEngineFactory"/>
        /// (V2 engine) so that the V2 subscription manager (see
        /// <see cref="ISession.TryGetSubscriptionManager"/>) is
        /// available. Pass <see cref="ClassicSubscriptionEngineFactory"/>
        /// for legacy classic-engine behavior.</param>
        /// <param name="transferSubscriptionsOnRecreate">When
        /// <c>true</c>, opt the V2 subscription engine into
        /// transfer-on-recreate. After a session re-create (e.g. a
        /// failover via <c>Session.RecreateInPlaceAsync</c>)
        /// the V2 manager attempts to transfer existing server-side
        /// subscriptions before falling back to per-subscription
        /// recreate. Default <c>false</c> — recreate is the universal
        /// fallback; transfer requires server support.</param>
        /// <param name="poolNotifications">When <c>true</c>, the V2
        /// subscription manager calls <see cref="IPooledEncodeable.Reuse"/>
        /// on notification payload instances after handler dispatch to
        /// release them back to their activator pools. Default
        /// <c>false</c>. See <c>ManagedSessionOptions.PoolNotifications</c>
        /// for the retain-by-copy contract.</param>
        /// <param name="enableTokenReuseFailover">When <c>true</c>, a failover
        /// to a redundant server re-activates the existing session by reusing
        /// the current <c>AuthenticationToken</c> instead of
        /// creating a new session, falling back to re-authentication if the
        /// standby rejects the token. Default <c>false</c>.</param>
        /// <param name="identityProvider">Optional lazy identity provider.</param>
        /// <param name="timeProvider">Optional time provider for proactive refresh.</param>
        /// <param name="channelManager">Optional central
        /// <see cref="IClientChannelManager"/>. When supplied, the
        /// inner Session shares its transport channel with any other
        /// session/discovery client targeting the same endpoint, and
        /// channel reconnect is coordinated centrally.</param>
        /// <param name="networkRedundancy">
        /// Optional alternate Endpoints for OPC 10000-4 §6.6.4 non-transparent network redundancy. Transparent network
        /// redundancy is handled by the infrastructure endpoint and does not require alternates.
        /// </param>
        /// <param name="serverRedundancy">
        /// Optional bounds for the best-effort server-redundancy refresh. Defaults to two seconds per operation.
        /// </param>
        /// <param name="reverseConnectManager">
        /// Optional reverse-connect manager. Required to obtain fresh reverse connections during recovery.
        /// </param>
        /// <param name="connectGate">Optional shared initial connect
        /// admission gate.</param>
        /// <param name="connection">
        /// Optional single-use reverse connection, consumed by the initial connect only.
        /// Without <paramref name="reverseConnectManager"/>, subsequent recovery cannot obtain another
        /// connection and fails through the reconnect policy; it never falls back to an outbound connection.
        /// </param>
        /// <param name="updateBeforeConnect">Overrides
        /// <see cref="ConfiguredEndpoint.UpdateBeforeConnect"/> when set.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>A connected <see cref="ManagedSession"/>.</returns>
        public static Task<ManagedSession> CreateAsync(
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            ISessionFactory sessionFactory,
            IUserIdentity? identity = null,
            IReconnectPolicy? reconnectPolicy = null,
            IServerRedundancyHandler? redundancyHandler = null,
            ITelemetryContext? telemetry = null,
            string sessionName = "ManagedSession",
            uint sessionTimeout = 60000,
            ArrayOf<string> preferredLocales = default,
            bool checkDomain = false,
            ISubscriptionEngineFactory? engineFactory = null,
            bool transferSubscriptionsOnRecreate = false,
            bool poolNotifications = false,
            bool enableTokenReuseFailover = false,
            IClientIdentityProvider? identityProvider = null,
            TimeProvider? timeProvider = null,
            IClientChannelManager? channelManager = null,
            NetworkRedundancyOptions? networkRedundancy = null,
            ServerRedundancyOptions? serverRedundancy = null,
            ReverseConnectManager? reverseConnectManager = null,
            IClientConnectGate? connectGate = null,
            ITransportWaitingConnection? connection = null,
            bool? updateBeforeConnect = null,
            CancellationToken ct = default)
        {
            return CreateCoreAsync(
                configuration,
                endpoint,
                sessionFactory,
                identity,
                reconnectPolicy,
                redundancyHandler,
                telemetry,
                sessionName,
                sessionTimeout,
                preferredLocales,
                checkDomain,
                engineFactory,
                transferSubscriptionsOnRecreate,
                poolNotifications,
                deferNotificationDecoding: true,
                enableTokenReuseFailover,
                identityProvider,
                timeProvider,
                channelManager,
                networkRedundancy,
                serverRedundancy,
                reverseConnectManager,
                reverseConnectionSource: null,
                connectGate,
                connection,
                updateBeforeConnect,
                channelReconnectTimeout: null,
                rediscoveredEndpointValidator: null,
                acknowledgements: null,
                takeoverFrom: null,
                takeoverOptions: null,
                ct);
        }

        /// <summary>
        /// Creates a connected managed session from an options snapshot and injectable collaborators.
        /// </summary>
        /// <param name="options">The session settings, including its endpoint and channel recovery deadline.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="sessionFactory">The session factory.</param>
        /// <param name="reconnectPolicy">An optional override for the outer reconnect policy.</param>
        /// <param name="redundancyHandler">An optional server redundancy handler.</param>
        /// <param name="telemetry">The telemetry context, defaulting to the factory's context.</param>
        /// <param name="channelManager">The optional shared channel manager.</param>
        /// <param name="reverseConnectManager">
        /// The optional reverse-connect manager, required to obtain fresh reverse connections during recovery
        /// unless <see cref="ManagedSessionOptions.ReverseConnectionSource"/> supplies them.
        /// </param>
        /// <param name="connection">
        /// The single-use reverse connection used only for the initial connect.
        /// Without <paramref name="reverseConnectManager"/> or
        /// <see cref="ManagedSessionOptions.ReverseConnectionSource"/>, subsequent recovery fails through the
        /// reconnect policy rather than falling back to an outbound connection.
        /// </param>
        /// <param name="updateBeforeConnect">An optional override for endpoint discovery.</param>
        /// <param name="ct">Cancellation for connecting.</param>
        /// <returns>The connected managed session.</returns>
        /// <exception cref="ArgumentNullException">A required argument or endpoint is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The channel recovery timeout is invalid.</exception>
        /// <exception cref="ArgumentException"><paramref name="reverseConnectManager"/> is passed together with
        /// <see cref="ManagedSessionOptions.ReverseConnectionSource"/>.</exception>
        public static async Task<ManagedSession> CreateAsync(
            ManagedSessionOptions options,
            ApplicationConfiguration configuration,
            ISessionFactory sessionFactory,
            IReconnectPolicy? reconnectPolicy = null,
            IServerRedundancyHandler? redundancyHandler = null,
            ITelemetryContext? telemetry = null,
            IClientChannelManager? channelManager = null,
            ReverseConnectManager? reverseConnectManager = null,
            ITransportWaitingConnection? connection = null,
            bool? updateBeforeConnect = null,
            CancellationToken ct = default)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }
            if (sessionFactory == null)
            {
                throw new ArgumentNullException(nameof(sessionFactory));
            }
            if (!ManagedSessionOptions.IsValidChannelReconnectTimeout(options.ChannelReconnectTimeout))
            {
                throw new ArgumentOutOfRangeException(nameof(options), "The channel recovery timeout is invalid.");
            }
            if (options.ReverseConnectionSource != null && reverseConnectManager != null)
            {
                throw new ArgumentException(
                    "A reverse connection source and a reverse connect manager cannot be combined.",
                    nameof(reverseConnectManager));
            }
            telemetry ??= sessionFactory.Telemetry;
            ConfiguredEndpoint endpoint;
            if (options.TakeoverFrom is SessionHandoff handoff)
            {
                ValidateTakeover(
                    handoff,
                    options.Takeover ?? new SessionTakeoverOptions(),
                    options.Endpoint?.Description,
                    telemetry);
                endpoint = options.Endpoint ?? CoreUtils.Clone(handoff.Session.ConfiguredEndpoint)
                    ?? throw new ArgumentNullException(nameof(options), "The handoff has no endpoint.");
            }
            else
            {
                endpoint = options.Endpoint
                    ?? throw new ArgumentNullException(nameof(options), "A session endpoint is required.");
            }
            ArrayOf<string> locales = default;
            if (options.PreferredLocales != null)
            {
                locales = (string[])[.. options.PreferredLocales];
            }
#pragma warning disable CS0618 // Preserve eager identities; TODO: remove when the compatibility option is retired.
            IUserIdentity? identity = options.Identity;
#pragma warning restore CS0618
            if (redundancyHandler == null && options.EnableServerRedundancy)
            {
                redundancyHandler = new DefaultServerRedundancyHandler(
                    DefaultServerRedundancyHandler.CreateEndpointResolver(options.ServerRedundancy, telemetry),
                    options.TimeProvider,
                    options.ServerRedundancy);
            }
            ManagedSession session = await CreateCoreAsync(
                configuration,
                endpoint,
                sessionFactory,
                identity,
                reconnectPolicy ?? new ReconnectPolicy(options.ReconnectPolicy),
                redundancyHandler,
                telemetry,
                options.SessionName,
                (uint)options.SessionTimeout.TotalMilliseconds,
                locales,
                options.CheckDomain,
                options.SubscriptionEngineFactory,
                options.TransferSubscriptionsOnRecreate,
                options.PoolNotifications,
                options.DeferNotificationDecoding,
                options.EnableTokenReuseFailover,
                options.IdentityProvider,
                options.TimeProvider,
                channelManager,
                options.NetworkRedundancy,
                options.ServerRedundancy,
                reverseConnectManager,
                options.ReverseConnectionSource,
                options.ConnectGate,
                connection,
                updateBeforeConnect,
                options.ChannelReconnectTimeout,
                options.ValidateRediscoveredEndpoint,
                CreateAcknowledgements(options),
                options.TakeoverFrom,
                options.Takeover,
                ct,
                options.ModelChangeTracking,
                options.LoadComplexTypes).ConfigureAwait(false);
            try
            {
                await InitializeAfterConnectAsync(
                    session,
                    options.ModelChangeTracking,
                    options.LoadComplexTypes,
                    telemetry,
                    ct).ConfigureAwait(false);
                return session;
            }
            catch
            {
                await session.DisposeAfterInitializationFailureAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static async Task<ManagedSession> CreateCoreAsync(
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            ISessionFactory sessionFactory,
            IUserIdentity? identity,
            IReconnectPolicy? reconnectPolicy,
            IServerRedundancyHandler? redundancyHandler,
            ITelemetryContext? telemetry,
            string sessionName,
            uint sessionTimeout,
            ArrayOf<string> preferredLocales,
            bool checkDomain,
            ISubscriptionEngineFactory? engineFactory,
            bool transferSubscriptionsOnRecreate,
            bool poolNotifications,
            bool deferNotificationDecoding,
            bool enableTokenReuseFailover,
            IClientIdentityProvider? identityProvider,
            TimeProvider? timeProvider,
            IClientChannelManager? channelManager,
            NetworkRedundancyOptions? networkRedundancy,
            ServerRedundancyOptions? serverRedundancy,
            ReverseConnectManager? reverseConnectManager,
            IReverseConnectionSource? reverseConnectionSource,
            IClientConnectGate? connectGate,
            ITransportWaitingConnection? connection,
            bool? updateBeforeConnect,
            TimeSpan? channelReconnectTimeout,
            RediscoveredEndpointValidator? rediscoveredEndpointValidator,
            SessionAcknowledgements? acknowledgements,
            SessionHandoff? takeoverFrom,
            SessionTakeoverOptions? takeoverOptions,
            CancellationToken ct,
            bool modelChangeTracking = false,
            bool loadComplexTypes = false)
        {
            if (sessionFactory == null)
            {
                throw new ArgumentNullException(nameof(sessionFactory));
            }
            telemetry ??= sessionFactory.Telemetry;
            ILogger<ManagedSession> logger = telemetry.CreateLogger<ManagedSession>();

            if (redundancyHandler != null || enableTokenReuseFailover)
            {
                RequirePeerUri(serverRedundancy?.ExpectedServerApplicationUri);
            }

            // Default the engine factory to V2 so callers get the new
            // ISubscriptionManager API by default. If the session factory has
            // no engine configured, propagate this choice so the inner
            // Session is constructed with the V2 engine. The factory returns
            // a copy, so a shared factory instance is never modified.
            engineFactory ??= timeProvider == null
                ? DefaultSubscriptionEngineFactory.Instance
                : new DefaultSubscriptionEngineFactory(timeProvider);
            if (sessionFactory.SubscriptionEngineFactory is null)
            {
                sessionFactory = sessionFactory.WithSubscriptionEngine(
                    engineFactory,
                    timeProvider);
            }

            var managed = new ManagedSession(
                configuration,
                endpoint,
                sessionFactory,
                reconnectPolicy ?? new ReconnectPolicy(),
                redundancyHandler,
                logger,
                identity,
                identityProvider,
                timeProvider,
                preferredLocales,
                sessionName,
                sessionTimeout,
                checkDomain,
                transferSubscriptionsOnRecreate,
                poolNotifications,
                enableTokenReuseFailover,
                networkRedundancy,
                serverRedundancy,
                channelManager,
                connectGate)
            {
                m_deferNotificationDecoding = deferNotificationDecoding,
                m_engineFactory = engineFactory,
                m_securityPolicies = ResolveSecurityPolicies(sessionFactory),
                m_reverseConnectManager = reverseConnectManager,
                m_reverseConnectionSource = reverseConnectionSource,
                m_initialServerUri = endpoint.ReverseConnect?.ServerUri ?? endpoint.Description?.Server?.ApplicationUri,
                m_initialConnection = connection,
                m_reverseConnectRequired = reverseConnectManager != null ||
                    reverseConnectionSource != null ||
                    connection != null,
                m_updateBeforeConnect = updateBeforeConnect,
                m_channelReconnectTimeout = channelReconnectTimeout,
                ValidateRediscoveredEndpoint = rediscoveredEndpointValidator,
                m_acknowledgements = acknowledgements,
                m_pendingHandoff = takeoverFrom,
                m_takeoverOptions = takeoverOptions ?? (takeoverFrom != null ? new SessionTakeoverOptions() : null),
                m_takeoverFailed = takeoverFrom != null
                    ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
                    : null
            };
            managed.m_takeoverFactory = async (handoff, options, requireIndependentPeerIdentity, token) =>
            {
                ServerRedundancyOptions? successorRedundancy = serverRedundancy;
                if (requireIndependentPeerIdentity || managed.m_requireRedundancyPeerIdentity)
                {
                    Session active = managed.InnerSession;
                    string expectedPeerUri = RequirePeerUri(
                        active.RedundantPeerUri ?? managed.m_configuredRedundancyPeerUri);
                    ServerPeerIdentity.Validate(active.TransportChannel, active.ConfiguredEndpoint, expectedPeerUri);
                    successorRedundancy = (serverRedundancy ?? new ServerRedundancyOptions()) with
                    {
                        ExpectedServerApplicationUri = expectedPeerUri
                    };
                }
                ManagedSession successor = await CreateCoreAsync(
                    configuration,
                    CoreUtils.Clone(handoff.Session.ConfiguredEndpoint)!,
                    sessionFactory,
                    identity,
                    reconnectPolicy,
                    redundancyHandler,
                    telemetry,
                    sessionName,
                    sessionTimeout,
                    preferredLocales,
                    checkDomain,
                    engineFactory,
                    transferSubscriptionsOnRecreate,
                    poolNotifications,
                    deferNotificationDecoding,
                    enableTokenReuseFailover,
                    identityProvider,
                    timeProvider,
                    channelManager,
                    networkRedundancy,
                    successorRedundancy,
                    reverseConnectManager,
                    reverseConnectionSource,
                    connectGate,
                    connection: null,
                    updateBeforeConnect: false,
                    channelReconnectTimeout,
                    rediscoveredEndpointValidator,
                    acknowledgements,
                    handoff,
                    options,
                    token,
                    modelChangeTracking,
                    loadComplexTypes).ConfigureAwait(false);
                try
                {
                    await InitializeAfterConnectAsync(
                        successor,
                        modelChangeTracking,
                        loadComplexTypes,
                        telemetry,
                        token).ConfigureAwait(false);
                    return successor;
                }
                catch
                {
                    await successor.DisposeAfterInitializationFailureAsync().ConfigureAwait(false);
                    throw;
                }
            };

            managed.StateMachine.Start();
            managed.StateMachine.RequestConnect();

            try
            {
                Task connected = managed.StateMachine.WaitForConnectedAsync(ct).AsTask();
                if (managed.m_takeoverFailed is TaskCompletionSource<bool> takeoverFailed &&
                    await Task.WhenAny(connected, takeoverFailed.Task).ConfigureAwait(false) != connected)
                {
                    // A takeover that must not fall back to a new server session failed: report it
                    // instead of waiting for reconnect attempts that can never succeed.
                    _ = connected.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    await takeoverFailed.Task.ConfigureAwait(false);
                }
                await connected.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                try
                {
                    await managed.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeException) when (
                    disposeException is not OutOfMemoryException)
                {
                    logger.ManagedSessionDisposalAfterConnectionFailureFailed(disposeException);
                }
                throw;
            }

            return managed;
        }

        private static async Task InitializeAfterConnectAsync(
            ManagedSession session,
            bool modelChangeTracking,
            bool loadComplexTypes,
            ITelemetryContext telemetry,
            CancellationToken ct)
        {
            if (modelChangeTracking)
            {
                await session.EnableModelChangeTrackingAsync(ct).ConfigureAwait(false);
            }
            if (loadComplexTypes)
            {
                using ComplexTypeSystem complexTypes =
                    ComplexTypes.ComplexTypeSystemClientExtensions.Create(session, telemetry);
                await complexTypes.LoadAsync(ct: ct).ConfigureAwait(false);
            }
        }

        private async ValueTask DisposeAfterInitializationFailureAsync()
        {
            if (Volatile.Read(ref m_serverSessionWasTakenOver) != 0)
            {
                InnerSession.AbandonServerSession();
            }
            await DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the inner unmanaged session.
        /// Throws if no session is available.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal Session InnerSession => m_session ??
            throw new ServiceResultException(
                StatusCodes.BadNotConnected,
                "The managed session is not connected.");

        /// <summary>
        /// Gets the connection state machine.
        /// </summary>
        internal ConnectionStateMachine StateMachine { get; }

        /// <summary>
        /// Waits until a proactive identity refresh attempt has completed.
        /// </summary>
        internal async Task EnsureRefreshAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            Task? task;
            long version;
            lock (m_identityRefreshLock)
            {
                if (m_identityRefreshCompletedVersion > m_identityRefreshObservedVersion)
                {
                    m_identityRefreshObservedVersion = m_identityRefreshCompletedVersion;
                    return;
                }

                task = m_identityRefreshAttemptCompletion?.Task;
                version = m_identityRefreshAttemptVersion;
            }

            if (task == null)
            {
                return;
            }

            await task.WaitAsync(ct).ConfigureAwait(false);
            MarkIdentityRefreshObserved(version);
        }

        /// <inheritdoc/>
        public ISessionFactory SessionFactory { get; }

        /// <summary>
        /// Validates the endpoint that a reconnect rediscovered before the
        /// session is recreated against it. When a reconnect is rejected with a
        /// status that requires the endpoint to be refreshed, the endpoint is
        /// read again from the server's discovery endpoint and replaces the one
        /// in use. A rediscovered endpoint that changes the security mode or
        /// policy is always rejected before the validator is called. The
        /// validator receives the endpoint this session last accepted and the
        /// rediscovered one, so that the application can add its own checks,
        /// such as pinning the server certificate. Only a Good result accepts
        /// the rediscovered endpoint: any other result, an exception or a
        /// cancellation keeps the endpoint in use and fails the reconnect
        /// attempt. When <c>null</c>, only the security mode and policy are
        /// checked.
        /// </summary>
        /// <remarks>
        /// Set it through <see cref="ManagedSessionOptions.ValidateRediscoveredEndpoint"/>,
        /// <c>ManagedSessionBuilder.WithRediscoveredEndpointValidator</c> or a
        /// <see cref="RediscoveredEndpointValidator"/> registered in the service
        /// collection so that it is installed before the session connects;
        /// setting this property later only affects reconnects that start
        /// afterwards.
        /// </remarks>
        public RediscoveredEndpointValidator? ValidateRediscoveredEndpoint { get; set; }

        /// <inheritdoc/>
        /// <remarks>
        /// Reports the endpoint of the current inner session, so it follows a
        /// server failover or network-path rotation like <see cref="Endpoint"/>;
        /// before the first connect it is the endpoint passed at creation.
        /// Once connected, the session works on its own copy of the endpoint
        /// passed at creation (or of the failover or alternate endpoint it
        /// switched to), so other sessions sharing that endpoint cannot change
        /// it. A rediscovered endpoint the session accepted is published to
        /// the endpoint it was copied from, but the session never reads it
        /// back.
        /// </remarks>
        public ConfiguredEndpoint ConfiguredEndpoint
            => m_session?.ConfiguredEndpoint ?? m_configuredEndpoint;

        /// <inheritdoc/>
        public RedundancySupport RedundancySupport => m_redundancyInfo?.Mode ?? RedundancySupport.None;

        /// <inheritdoc/>
        public ServerRedundancyInfo? RedundancyInfo => Volatile.Read(ref m_redundancyInfo);

        /// <inheritdoc/>
        public string SessionName
            => m_session?.SessionName ?? m_sessionName;

        /// <inheritdoc/>
        public double SessionTimeout
            => m_session?.SessionTimeout ?? m_sessionTimeout;

        /// <inheritdoc/>
        public object? Handle
        {
            get => m_session?.Handle;
            set => m_session?.Handle = value;
        }

        /// <inheritdoc/>
        public IUserIdentity Identity
            => m_session?.Identity ?? m_identity!;

        /// <inheritdoc/>
        public IEnumerable<IUserIdentity> IdentityHistory
            => m_session?.IdentityHistory ?? [];

        /// <inheritdoc/>
        public NamespaceTable NamespaceUris
            => InnerSession.NamespaceUris;

        /// <inheritdoc/>
        public StringTable ServerUris
            => InnerSession.ServerUris;

        /// <inheritdoc/>
        public ISystemContext SystemContext
            => InnerSession.SystemContext;

        /// <inheritdoc/>
        public IEncodeableFactory Factory
            => InnerSession.Factory;

        /// <inheritdoc/>
        public ITypeTable TypeTree
            => InnerSession.TypeTree;

        /// <inheritdoc/>
        public INodeCache NodeCache
            => InnerSession.NodeCache;

        /// <inheritdoc/>
        public IFilterContext FilterContext
            => InnerSession.FilterContext;

        /// <inheritdoc/>
        public ArrayOf<string> PreferredLocales
            => m_session?.PreferredLocales ?? m_preferredLocales;

        /// <inheritdoc/>
        public IEnumerable<Subscription> Subscriptions
            => m_session?.Subscriptions ?? [];

        /// <inheritdoc/>
        public bool TryGetSubscriptionManager(
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)]
            out Subscriptions.ISubscriptionManager? manager)
        {
            return InnerSession.TryGetSubscriptionManager(out manager);
        }

        /// <inheritdoc/>
        public int SubscriptionCount
            => m_session?.SubscriptionCount ?? 0;

        /// <inheritdoc/>
        public bool DeleteSubscriptionsOnClose
        {
            get => m_session?.DeleteSubscriptionsOnClose ?? true;
            set => m_session?.DeleteSubscriptionsOnClose = value;
        }

        /// <inheritdoc/>
        public int PublishRequestCancelDelayOnCloseSession
        {
            get => m_session?.PublishRequestCancelDelayOnCloseSession ?? 5000;
            set => m_session?.PublishRequestCancelDelayOnCloseSession = value;
        }

        /// <inheritdoc/>
        [Obsolete("The classic subscription template is deprecated. Use the managed " +
            "subscription model (ISubscriptionManager.Add with SubscriptionOptions) instead. " +
            "See docs/MigrationGuide.md.")]
        public Subscription DefaultSubscription
        {
            get => InnerSession.DefaultSubscription;
            set => InnerSession.DefaultSubscription = value;
        }

        /// <inheritdoc/>
        public int KeepAliveInterval
        {
            get => m_session?.KeepAliveInterval ?? 5000;
            set => m_session?.KeepAliveInterval = value;
        }

        /// <inheritdoc/>
        public bool KeepAliveStopped
            => m_session?.KeepAliveStopped ?? true;

        /// <inheritdoc/>
        public DateTime LastKeepAliveTime
            => m_session?.LastKeepAliveTime ?? DateTime.MinValue;

        /// <inheritdoc/>
        public long LastKeepAliveTimestamp
            => m_session?.LastKeepAliveTimestamp ?? 0L;

        /// <inheritdoc/>
        public int OutstandingRequestCount
            => m_session?.OutstandingRequestCount ?? 0;

        /// <inheritdoc/>
        public int DefunctRequestCount
            => m_session?.DefunctRequestCount ?? 0;

        /// <inheritdoc/>
        public int GoodPublishRequestCount
            => m_session?.GoodPublishRequestCount ?? 0;

        /// <inheritdoc/>
        public int MinPublishRequestCount
        {
            get => m_session?.MinPublishRequestCount ?? 1;
            set => m_session?.MinPublishRequestCount = value;
        }

        /// <inheritdoc/>
        public int MaxPublishRequestCount
        {
            get => m_session?.MaxPublishRequestCount ?? 20;
            set => m_session?.MaxPublishRequestCount = value;
        }

        /// <inheritdoc/>
        public bool Reconnecting
            => StateMachine.State is ConnectionState.Reconnecting or ConnectionState.Failover;

        /// <inheritdoc/>
        public OperationLimits OperationLimits
            => InnerSession.OperationLimits;

        /// <inheritdoc/>
        public ServerCapabilities ServerCapabilities
            => InnerSession.ServerCapabilities;

        /// <inheritdoc/>
        public bool TransferSubscriptionsOnReconnect
        {
            get => m_session?.TransferSubscriptionsOnReconnect ?? false;
            set => m_session?.TransferSubscriptionsOnReconnect = value;
        }

        /// <summary>
        /// Gets or sets whether failover reuses the current
        /// <c>AuthenticationToken</c> to reactivate the existing session on a
        /// redundant server instead of creating a new one.
        /// </summary>
        public bool EnableTokenReuseFailover
        {
            get => m_enableTokenReuseFailover;
            set
            {
                if (value && m_session is { RedundantPeerUri: null } session)
                {
                    string expectedUri = RequirePeerUri(m_configuredRedundancyPeerUri);
                    ServerPeerIdentity.Validate(session.TransportChannel, session.ConfiguredEndpoint, expectedUri);
                    session.BindRedundantPeerIdentity(expectedUri);
                }
                m_enableTokenReuseFailover = value;
                m_session?.EnableTokenReuseFailover = value;
            }
        }

        /// <inheritdoc/>
        public bool CheckDomain
            => m_session?.CheckDomain ?? m_checkDomain;

        /// <inheritdoc/>
        public ContinuationPointPolicy ContinuationPointPolicy
        {
            get => m_session?.ContinuationPointPolicy ?? ContinuationPointPolicy.Default;
            set => m_session?.ContinuationPointPolicy = value;
        }

        /// <inheritdoc/>
        public NodeId SessionId
            => m_session?.SessionId ?? NodeId.Null;

        /// <inheritdoc/>
        public bool Connected
            => m_session?.Connected ?? false;

        /// <inheritdoc/>
        public ClientTraceFlags ActivityTraceFlags
        {
            get => m_session?.ActivityTraceFlags ?? ClientTraceFlags.None;
            set => m_session?.ActivityTraceFlags = value;
        }

        /// <inheritdoc/>
        public EndpointDescription Endpoint
            => m_session?.Endpoint
                ?? ConfiguredEndpoint.Description;

        /// <inheritdoc/>
        public EndpointConfiguration EndpointConfiguration
            => m_session?.EndpointConfiguration
                ?? ConfiguredEndpoint.Configuration!;

        /// <inheritdoc/>
        public IServiceMessageContext MessageContext
            => InnerSession.MessageContext!;

        /// <inheritdoc/>
        public ITransportChannel NullableTransportChannel
            => InnerSession.NullableTransportChannel!;

        /// <inheritdoc/>
        public ITransportChannel TransportChannel
            => InnerSession.TransportChannel;

        /// <inheritdoc/>
        public DiagnosticsMasks ReturnDiagnostics
        {
            get => m_session?.ReturnDiagnostics ?? DiagnosticsMasks.None;
            set => m_session?.ReturnDiagnostics = value;
        }

        /// <inheritdoc/>
        public int OperationTimeout
        {
            get => m_session?.OperationTimeout ?? 0;
            set => m_session?.OperationTimeout = value;
        }

        /// <inheritdoc/>
        public int DefaultTimeoutHint
        {
            get => m_session?.DefaultTimeoutHint ?? 0;
            set => m_session?.DefaultTimeoutHint = value;
        }

        /// <inheritdoc/>
        public bool Disposed => m_disposed != 0;

        /// <inheritdoc/>
        public event KeepAliveEventHandler KeepAlive
        {
            add => m_keepAlive += value;
            remove => m_keepAlive -= value;
        }

        /// <inheritdoc/>
        public event NotificationEventHandler Notification
        {
            add => m_notification += value;
            remove => m_notification -= value;
        }

        /// <inheritdoc/>
        public event PublishErrorEventHandler PublishError
        {
            add => m_publishError += value;
            remove => m_publishError -= value;
        }

        /// <inheritdoc/>
        [Obsolete("Use an ISubscriptionAcknowledgementProvider (ManagedSessionOptions.AcknowledgementProvider) " +
            "or AcknowledgementMode.AfterConfirmation instead. See docs/Subscriptions.md.")]
        public event PublishSequenceNumbersToAcknowledgeEventHandler
            PublishSequenceNumbersToAcknowledge
        {
            add
            {
                lock (m_acknowledgementEventLock)
                {
                    m_publishSequenceNumbersToAcknowledge += value;
                    UpdateAcknowledgementForwardingLocked();
                }
            }
            remove
            {
                lock (m_acknowledgementEventLock)
                {
                    m_publishSequenceNumbersToAcknowledge -= value;
                    UpdateAcknowledgementForwardingLocked();
                }
            }
        }

        /// <inheritdoc/>
        public event EventHandler SubscriptionsChanged
        {
            add => m_subscriptionsChanged += value;
            remove => m_subscriptionsChanged -= value;
        }

        /// <inheritdoc/>
        public event EventHandler SessionClosing
        {
            add => m_sessionClosing += value;
            remove => m_sessionClosing -= value;
        }

        /// <inheritdoc/>
        public event EventHandler SessionConfigurationChanged
        {
            add => m_sessionConfigurationChanged += value;
            remove => m_sessionConfigurationChanged -= value;
        }

        /// <inheritdoc/>
        public event RenewUserIdentityEventHandler RenewUserIdentity
        {
            add => m_renewUserIdentity += value;
            remove => m_renewUserIdentity -= value;
        }

        /// <summary>
        /// Raised when the outer connection state changes. Subscribe to
        /// <see cref="ChannelStateChanged"/> for underlying channel-manager
        /// state transitions that do not change the outer state.
        /// </summary>
        public event EventHandler<ConnectionStateChangedEventArgs>?
            ConnectionStateChanged;

        /// <summary>
        /// Raised when the underlying managed transport channel state changes.
        /// This event is only raised when the inner session uses an
        /// <see cref="IManagedTransportChannel"/> supplied by a channel manager.
        /// </summary>
        public event Action<ManagedSession, ChannelStateChange>? ChannelStateChanged;

        /// <inheritdoc/>
        public async Task ReconnectAsync(
            ITransportWaitingConnection? connection,
            ITransportChannel? channel,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (channel != null && m_session?.ChannelRecoveryInProgress == true)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState, "Session is already attempting to reconnect.");
            }
            ConnectionStateBudgetOperation? operation = connection == null && channel == null
                ? null
                : (_, token) => HandleManualReconnectAsync(connection, channel, ct, token);

            // An explicit reconnect always runs, even after a channel recovery, until a
            // reconnect that started after this request completed.
            Interlocked.Increment(ref m_explicitReconnectRequests);
            TaskCompletionSource<bool>? superseded = operation == null
                ? null
                : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!StateMachine.RequestReconnect(operation, superseded: superseded))
            {
                Interlocked.Decrement(ref m_explicitReconnectRequests);
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState, "The managed session cannot start the requested reconnect.");
            }
            if (superseded == null)
            {
                await StateMachine.WaitForConnectedAsync(ct).ConfigureAwait(false);
                return;
            }

            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task connected = StateMachine.WaitForConnectedAsync(waiting.Token).AsTask();
            await Task.WhenAny(connected, superseded.Task).ConfigureAwait(false);
            if (superseded.Task.IsCompleted)
            {
                // The outcome of the failover says nothing about the connection or channel the
                // caller supplied, so it is not waited for.
                await waiting.CancelAsync().ConfigureAwait(false);
                try
                {
                    await connected.ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is OperationCanceledException or ServiceResultException)
                {
                    // Replaced by the error below.
                }
                throw new ServiceResultException(
                    StatusCodes.BadRequestCancelledByClient,
                    "A failover to another server replaced the requested reconnect.");
            }
            await connected.ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task ReloadInstanceCertificateAsync(
            CancellationToken ct = default)
        {
            using (await m_serviceLock.WriterLockAsync(ct)
                .ConfigureAwait(false))
            {
                await InnerSession.ReloadInstanceCertificateAsync(ct)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public void Save(
            Stream stream,
            IEnumerable<Subscription> subscriptions,
            IEnumerable<Type>? knownTypes = null)
        {
            InnerSession.Save(stream, subscriptions, knownTypes);
        }

        /// <inheritdoc/>
        public IEnumerable<Subscription> Load(
            Stream stream,
            bool transferSubscriptions = false,
            IEnumerable<Type>? knownTypes = null)
        {
            return InnerSession.Load(stream, transferSubscriptions, knownTypes);
        }

        /// <inheritdoc/>
        public SessionConfiguration SaveSessionConfiguration(
            Stream? stream = null)
        {
            return InnerSession.SaveSessionConfiguration(stream);
        }

        /// <inheritdoc/>
        public bool ApplySessionConfiguration(
            SessionConfiguration sessionConfiguration)
        {
            return InnerSession.ApplySessionConfiguration(sessionConfiguration);
        }

        /// <inheritdoc/>
        public async Task FetchNamespaceTablesAsync(
            CancellationToken ct = default)
        {
            using (await m_serviceLock.ReaderLockAsync(ct)
                .ConfigureAwait(false))
            {
                await InnerSession.FetchNamespaceTablesAsync(ct)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async Task FetchTypeTreeAsync(
            ExpandedNodeId typeId,
            CancellationToken ct = default)
        {
            using (await m_serviceLock.ReaderLockAsync(ct)
                .ConfigureAwait(false))
            {
                await InnerSession.FetchTypeTreeAsync(typeId, ct)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async Task FetchTypeTreeAsync(
            ArrayOf<ExpandedNodeId> typeIds,
            CancellationToken ct = default)
        {
            using (await m_serviceLock.ReaderLockAsync(ct)
                .ConfigureAwait(false))
            {
                await InnerSession.FetchTypeTreeAsync(typeIds, ct)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async Task OpenAsync(
            string sessionName,
            uint sessionTimeout,
            IUserIdentity identity,
            ArrayOf<string> preferredLocales,
            bool checkDomain,
            bool closeChannel,
            CancellationToken ct = default)
        {
            using (await m_serviceLock.ReaderLockAsync(ct)
                .ConfigureAwait(false))
            {
                await InnerSession.OpenAsync(
                    sessionName, sessionTimeout, identity,
                    preferredLocales, checkDomain, closeChannel, ct)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async Task UpdateSessionAsync(
            IUserIdentity identity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            // An explicit identity replaces the identity provider: a refresh
            // loop still bound to the provider would reactivate its identity
            // on the next tick and silently undo this call. Stop the loop
            // before taking the writer lock (the loop takes it too) and
            // restart it if the update does not go through.
            IClientIdentityProvider? provider = identity != null ? m_identityProvider : null;
            if (provider != null)
            {
                await StopIdentityRefreshLoopAsync().ConfigureAwait(false);
            }

            bool updated = false;
            try
            {
                using (await m_serviceLock.WriterLockAsync(ct)
                    .ConfigureAwait(false))
                {
                    await InnerSession.UpdateSessionAsync(
                        identity, preferredLocales, ct)
                        .ConfigureAwait(false);
                }
                updated = true;
            }
            finally
            {
                if (provider != null && ReferenceEquals(m_identityProvider, provider))
                {
                    if (updated)
                    {
                        m_identityProvider = null;
                        m_identity = identity;
                    }
                    else
                    {
                        StartIdentityRefreshLoop();
                    }
                }
            }
        }

        /// <inheritdoc/>
        public async Task ChangePreferredLocalesAsync(
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            using (await m_serviceLock.WriterLockAsync(ct)
                .ConfigureAwait(false))
            {
                await InnerSession.ChangePreferredLocalesAsync(
                    preferredLocales, ct).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A positive <paramref name="timeout"/> bounds the wait for the
        /// connection state machine to settle in
        /// <see cref="ConnectionState.Closed"/>; when it expires the call
        /// returns <see cref="StatusCodes.BadTimeout"/> and the close continues
        /// in the background.
        /// </remarks>
        public async Task<StatusCode> CloseAsync(
            int timeout,
            bool closeChannel,
            CancellationToken ct = default)
        {
            // Picked up by HandleCloseSessionAsync, which performs the actual
            // close on the worker of the state machine.
            m_closeTimeout = timeout;
            m_closeChannel = closeChannel;

            // A Notification handler may be the caller and wait for the close.
            m_session?.NoteCloseFromBackgroundWork();
            StateMachine.RequestClose();

            if (timeout > 0)
            {
                using var bounded = CancellationTokenSource
                    .CreateLinkedTokenSource(ct);
                bounded.CancelAfter(timeout);
                try
                {
                    await StateMachine.WaitForClosedAsync(bounded.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (!ct.IsCancellationRequested)
                {
                    return StatusCodes.BadTimeout;
                }
            }
            else
            {
                await StateMachine.WaitForClosedAsync(ct).ConfigureAwait(false);
            }

            return m_closeResult;
        }

        /// <inheritdoc/>
        public bool AddSubscription(Subscription subscription)
        {
            return InnerSession.AddSubscription(subscription);
        }

        /// <inheritdoc/>
        public bool RemoveTransferredSubscription(
            Subscription subscription)
        {
            return InnerSession
                        .RemoveTransferredSubscription(subscription);
        }

        /// <inheritdoc/>
        public async Task<bool> RemoveSubscriptionAsync(
            Subscription subscription,
            CancellationToken ct = default)
        {
            using (await m_serviceLock.ReaderLockAsync(ct)
                .ConfigureAwait(false))
            {
                return await InnerSession.RemoveSubscriptionAsync(
                    subscription, ct).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async Task<bool> RemoveSubscriptionsAsync(
            IEnumerable<Subscription> subscriptions,
            CancellationToken ct = default)
        {
            using (await m_serviceLock.ReaderLockAsync(ct)
                .ConfigureAwait(false))
            {
                return await InnerSession.RemoveSubscriptionsAsync(
                    subscriptions, ct).ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async Task<bool> ReactivateSubscriptionsAsync(
            SubscriptionCollection subscriptions,
            bool sendInitialValues,
            CancellationToken ct = default)
        {
            using (await m_serviceLock.ReaderLockAsync(ct)
                .ConfigureAwait(false))
            {
                return await InnerSession
                    .ReactivateSubscriptionsAsync(
                        subscriptions, sendInitialValues, ct)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async Task<bool> TransferSubscriptionsAsync(
            SubscriptionCollection subscriptions,
            bool sendInitialValues,
            CancellationToken ct = default)
        {
            using (await m_serviceLock.ReaderLockAsync(ct)
                .ConfigureAwait(false))
            {
                return await InnerSession
                    .TransferSubscriptionsAsync(
                        subscriptions, sendInitialValues, ct)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public bool BeginPublish(int timeout)
        {
            return InnerSession.BeginPublish(timeout);
        }

        /// <inheritdoc/>
        public void StartPublishing(int timeout, bool fullQueue)
        {
            InnerSession.StartPublishing(timeout, fullQueue);
        }

        /// <inheritdoc/>
        public async Task<(bool, ServiceResult)> RepublishAsync(
            uint subscriptionId,
            uint sequenceNumber,
            CancellationToken ct = default)
        {
            using (await m_serviceLock.ReaderLockAsync(ct)
                .ConfigureAwait(false))
            {
                return await InnerSession.RepublishAsync(
                    subscriptionId, sequenceNumber, ct)
                    .ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        [Obsolete("Channels are now managed centrally via IClientChannelManager. " +
            "Use ManagedSessionBuilder.WithChannelManager(...) or " +
            "Session.CreateAsync(IClientChannelManager, ...) instead of manual " +
            "AttachChannel/DetachChannel. This method remains functional for back-compat.")]
        public void AttachChannel(ITransportChannel channel)
        {
            InnerSession.AttachChannel(channel);
        }

        /// <inheritdoc/>
        [Obsolete("Channels are now managed centrally via IClientChannelManager. " +
            "Use ManagedSessionBuilder.WithChannelManager(...) or " +
            "Session.CreateAsync(IClientChannelManager, ...) instead of manual " +
            "AttachChannel/DetachChannel. This method remains functional for back-compat.")]
        public void DetachChannel()
        {
            InnerSession.DetachChannel();
        }

        /// <inheritdoc/>
        public Task<StatusCode> CloseAsync(
            CancellationToken ct = default)
        {
            // Both overloads close through the state machine so that they
            // report the same status and leave the machine in the same state.
            return CloseAsync(0, closeChannel: true, ct);
        }

        /// <inheritdoc/>
        public uint NewRequestHandle()
        {
            return InnerSession.NewRequestHandle();
        }

        /// <summary>
        /// Refreshes the user identity on the connected inner session.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <c>null</c>.</exception>
        public async ValueTask UpdateIdentityAsync(
            IClientIdentityProvider provider,
            CancellationToken ct = default)
        {
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }

            using (await m_serviceLock.WriterLockAsync(ct)
                .ConfigureAwait(false))
            {
                await InnerSession
                    .UpdateIdentityAsync(provider, ct: ct)
                    .ConfigureAwait(false);
            }

            // Adopt the new provider: a refresh loop still bound to the old one
            // would reactivate the previous identity on its next tick and undo
            // this call. Only rebind when a loop is actually running, so a
            // one-shot update on a session without a provider stays one-shot.
            if (m_identityProvider != null &&
                !ReferenceEquals(m_identityProvider, provider))
            {
                m_identityProvider = provider;
                StartIdentityRefreshLoop();
            }
        }

        private void WireStateMachineCallbacks()
        {
            StateMachine.ConnectAsync = ct => HandleConnectAsync(null, ct);
            StateMachine.ReconnectWithBudgetAsync = HandleReconnectAsync;
            if (m_redundancyHandler != null)
            {
                // Without server redundancy there is no peer to fail over to, so an
                // exhausted reconnect goes straight to Disconnected.
                StateMachine.FailoverWithBudgetAsync = HandleFailoverAsync;
            }
            StateMachine.CompleteRecoveryAsync = HandleCompleteRecoveryAsync;
            StateMachine.CloseSessionAsync = HandleCloseSessionAsync;
            StateMachine.StateChanged += OnStateChanged;
        }

        private ValueTask WaitForServiceAvailabilityAsync(CancellationToken ct)
        {
            return StateMachine.IsWorkerFlow
                ? default
                : StateMachine.WaitForServiceAvailabilityAsync(ct);
        }

        private async Task<ServiceResult> HandleCompleteRecoveryAsync(CancellationToken ct)
        {
            try
            {
                await InnerSession.CompleteSessionRecoveryAsync(ct).ConfigureAwait(false);
                if (StateMachine.State == ConnectionState.Reconnecting &&
                    m_redundancyInfo?.Mode == RedundancySupport.Transparent)
                {
                    await RefreshRedundancyInfoBestEffortAsync(ct).ConfigureAwait(false);
                }
                if (m_refreshConditionsAfterFailover)
                {
                    m_refreshConditionsAfterFailover = false;
                    await RefreshConditionsAfterFailoverAsync(ct).ConfigureAwait(false);
                }
                return ServiceResult.Good;
            }
            catch (Exception exception)
            {
                m_logger.ManagedSessionReconnectAttemptFailed(exception);
                return ToAttemptFailure(exception);
            }
        }

        private async Task<ServiceResult> HandleConnectAsync(
            IRetryBudget? budget,
            CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = m_configuredEndpoint;
            ConfiguredEndpoint requiredEndpoint = endpoint;
            var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                GetEndpointUrl(endpoint)
            };
            while (true)
            {
                ServiceResultException? mismatch = ReferenceEquals(endpoint, requiredEndpoint)
                    ? null
                    : GetSecurityConfigurationMismatch(requiredEndpoint.Description, endpoint.Description);
                ServiceResult result;
                if (mismatch != null)
                {
                    m_logger.ManagedSessionConnectFailed(mismatch);
                    result = new ServiceResult(mismatch);
                }
                else
                {
                    result = await HandleConnectEndpointAsync(endpoint, budget, ct).ConfigureAwait(false);
                    if (!IsConnectivityFailure(result.StatusCode) || ct.IsCancellationRequested)
                    {
                        return result;
                    }
                }

                ConfiguredEndpoint? alternate = SelectNextNetworkEndpoint(endpoint);
                if (alternate == null || !attempted.Add(GetEndpointUrl(alternate)))
                {
                    return result;
                }
                endpoint = alternate;
            }
        }

        private async Task<ServiceResult> HandleConnectEndpointAsync(
            ConfiguredEndpoint source,
            IRetryBudget? budget,
            CancellationToken ct)
        {
            if (GetRetirementFailure() is ServiceResult retired)
            {
                return retired;
            }
            if (Volatile.Read(ref m_terminalConnectFailure) is ServiceResult terminal)
            {
                return terminal;
            }
            try
            {
                // The session works on its own copy, so another session that
                // shares the source endpoint cannot change it afterwards.
                ConfiguredEndpoint endpoint = await DetachTargetAsync(source, ct).ConfigureAwait(false);
                m_logger.ManagedSessionConnectingEndpoint(endpoint.EndpointUrl);

                // ConfiguredEndpoint.UpdateFromServer (called when
                // updateBeforeConnect is true) now honours the user's
                // TransportProfileUri selection in its MatchEndpoints
                // pipeline, so a refresh picks the OpenAPI / JSON twin
                // over the binary parent. However the discovery-only
                // OpenAPI / JSON twins emitted by HttpsServiceHost share
                // the EndpointUrl with their HTTPS-binary parent (scheme
                // = "https://"), while the client opens the channel
                // against the OPC UA-prefixed scheme (e.g.
                // "opc.https://"). Overwriting the client-supplied URL
                // with the twin's URL would strip the prefix and the
                // channel manager would fail to resolve a factory for
                // the bare "https" scheme. Skip the refresh for the
                // OpenAPI profiles to preserve the caller-supplied URL.
                //
                // Otherwise honour the caller's ConfiguredEndpoint.UpdateBeforeConnect
                // choice (default true). A caller that pins a specific URL - for
                // example connecting through a proxy / gateway / NAT whose host and
                // port differ from the server's advertised EndpointUrl - sets the
                // flag to false so the channel is opened against exactly that URL
                // instead of re-discovering and adopting the server-advertised URL.
                string? profile = endpoint.Description.TransportProfileUri;
                bool updateBeforeConnect =
                    (m_updateBeforeConnect ?? endpoint.UpdateBeforeConnect) &&
                    Volatile.Read(ref m_pendingHandoff) == null &&
                    !Profiles.IsHttpsOpenApi(profile) &&
                    !Profiles.IsWssOpenApi(profile);
                bool refreshBeforeConnect = updateBeforeConnect;
                bool bindPeerIdentity = m_requireRedundancyPeerIdentity || m_enableTokenReuseFailover;
                string? expectedPeerUri = bindPeerIdentity ? RequirePeerUri(m_configuredRedundancyPeerUri) : null;

                IDisposable? connectLease = null;
                // A connection the session owns but no channel has adopted yet.
                ITransportWaitingConnection? unadopted = null;
                Session session;
                SessionHandoff? takenHandoff = null;
                try
                {
                    if (m_connectGate != null)
                    {
                        connectLease = await m_connectGate
                            .AcquireAsync(ct)
                            .ConfigureAwait(false);
                    }

                    // A waiting reverse connection is single-use: hand it to
                    // the first connect attempt only, every reconnect goes
                    // through the regular paths below. Consumed only once the
                    // gate has granted the attempt - taking it before would
                    // burn it on a gate rejection and leave the retry to fall
                    // back to an outbound path, which cannot reach a server
                    // that only ever connects in reverse.
                    ITransportWaitingConnection? waitingConnection =
                        Interlocked.Exchange(ref m_initialConnection, null);
                    if (waitingConnection == null &&
                        m_reverseConnectRequired &&
                        m_reverseConnectManager == null &&
                        m_reverseConnectionSource == null)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadSecureChannelClosed, "A fresh reverse connection is required.");
                    }
                    if (m_reverseConnectionSource != null)
                    {
                        unadopted = waitingConnection;
                    }
                    IUserIdentity? initialIdentity = m_identity;
                    if (m_identityProvider != null)
                    {
                        if (updateBeforeConnect &&
                            (m_reverseConnectManager != null || m_reverseConnectionSource != null))
                        {
                            ITransportWaitingConnection discoveryConnection = waitingConnection
                                ?? (m_reverseConnectManager != null
                                    ? await m_reverseConnectManager.WaitForConnectionAsync(
                                        endpoint.EndpointUrl!,
                                        endpoint.ReverseConnect?.ServerUri,
                                        ct).ConfigureAwait(false)
                                    : await WaitForSourceConnectionAsync(endpoint, budget, ct).ConfigureAwait(false));
                            if (m_reverseConnectionSource != null)
                            {
                                unadopted = discoveryConnection;
                            }
                            await endpoint.UpdateFromServerAsync(
                                endpoint.EndpointUrl!,
                                discoveryConnection,
                                endpoint.Description.SecurityMode,
                                endpoint.Description.SecurityPolicyUri!,
                                SessionFactory.Telemetry,
                                ct).ConfigureAwait(false);
                            unadopted = null;
                            waitingConnection = null;
                            updateBeforeConnect = false;
                        }
                        else if (updateBeforeConnect && waitingConnection == null)
                        {
                            await endpoint.UpdateFromServerAsync(
                                m_configuration, SessionFactory.Telemetry, ct).ConfigureAwait(false);
                            updateBeforeConnect = false;
                        }

                        ServiceMessageContext identityContext =
                            m_configuration.CreateMessageContext();
                        MessageSecurityRules.ThrowIfMismatch(
                            endpoint.Description.SecurityMode,
                            endpoint.Description.SecurityPolicyUri);
                        string policyUri = endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None;
                        using CertificateEntry? certificate = policyUri == SecurityPolicies.None
                            ? null
                            : await Session.LoadInstanceCertificateEntryAsync(
                                m_configuration,
                                policyUri,
                                SessionFactory.Telemetry,
                                useCertificateRegistry: m_channelManager != null,
                                ct).ConfigureAwait(false);
                        IdentitySelectionContext selectionContext = Session.CreateIdentitySelectionContext(
                                m_configuration,
                                endpoint.Description,
                                identityContext,
                                certificate?.Certificate,
                                m_securityPolicies ?? SecurityPolicies.Default);
                        if (endpoint.Description.UserIdentityTokens.Count == 0 &&
                            m_identity != null)
                        {
                            // Discovery has not populated the endpoint's token policies yet,
                            // typically because the server was down at startup. Selecting an
                            // identity now could only fail at the identity layer and mask the
                            // real cause, so keep the configured identity and let the attempt
                            // fail at the transport layer for the reconnect policy to retry.
                            // This needs a configured identity to fall back to: without one
                            // the inner session turns the absent identity into Anonymous and
                            // rejects it, which is neither the caller's intent nor a usable
                            // diagnostic. In that case consult the provider instead, so its
                            // own error names the missing policies.
                            m_logger.ManagedSessionIdentityProviderDeferredUntilDiscovery();
                        }
                        else
                        {
                            initialIdentity = await m_identityProvider
                                .AcquireIdentityAsync(selectionContext, ct)
                                .ConfigureAwait(false);
                        }
                    }

                    if (m_reverseConnectionSource != null && (waitingConnection == null || updateBeforeConnect))
                    {
                        if (updateBeforeConnect)
                        {
                            // Discovery consumes the connection it runs on, also
                            // an initial connection; the session uses the next one.
                            ITransportWaitingConnection discoveryConnection = waitingConnection
                                ?? await WaitForSourceConnectionAsync(endpoint, budget, ct).ConfigureAwait(false);
                            waitingConnection = null;
                            unadopted = discoveryConnection;
                            await endpoint.UpdateFromServerAsync(
                                endpoint.EndpointUrl!,
                                discoveryConnection,
                                endpoint.Description.SecurityMode,
                                endpoint.Description.SecurityPolicyUri!,
                                SessionFactory.Telemetry,
                                ct).ConfigureAwait(false);
                            unadopted = null;
                            updateBeforeConnect = false;
                        }
                        waitingConnection = await WaitForSourceConnectionAsync(endpoint, budget, ct)
                            .ConfigureAwait(false);
                        unadopted = waitingConnection;
                    }

                    if (GetRetirementFailure() is ServiceResult retiredBeforeCreate)
                    {
                        return retiredBeforeCreate;
                    }

                    Session? taken = null;
                    if (Interlocked.Exchange(ref m_pendingHandoff, null) is SessionHandoff handoff)
                    {
                        taken = await TakeOverServerSessionAsync(
                            handoff,
                            endpoint,
                            waitingConnection,
                            initialIdentity,
                            expectedPeerUri,
                            ct).ConfigureAwait(false);
                        if (taken != null)
                        {
                            unadopted = null;
                            takenHandoff = handoff;
                        }
                        else if (waitingConnection != null)
                        {
                            // The failed takeover used the waiting connection; the new
                            // server session needs another one.
                            waitingConnection = null;
                            if (m_reverseConnectionSource != null)
                            {
                                waitingConnection = await WaitForSourceConnectionAsync(endpoint, budget, ct)
                                    .ConfigureAwait(false);
                                unadopted = waitingConnection;
                            }
                            else if (m_reverseConnectRequired && m_reverseConnectManager == null)
                            {
                                throw new ServiceResultException(
                                    StatusCodes.BadSecureChannelClosed, "A fresh reverse connection is required.");
                            }
                        }
                    }

                    if (taken != null)
                    {
                        session = taken;
                    }
                    else
                    {
                        IUserIdentity? connectIdentity =
                            Volatile.Read(ref m_takeoverFallbackIdentity) ?? initialIdentity;
                        if (bindPeerIdentity)
                        {
                            if (updateBeforeConnect && waitingConnection == null)
                            {
                                await UpdateEndpointFromServerAsync(endpoint, budget, ct).ConfigureAwait(false);
                            }
                            session = await CreatePeerBoundSessionAsync(
                                endpoint,
                                waitingConnection,
                                expectedPeerUri!,
                                connectIdentity,
                                ct).ConfigureAwait(false);
                            unadopted = null;
                        }
                        else if (waitingConnection != null)
                        {
                            ISessionFactory reverseFactory = CreateChannelManagerFactory() ?? SessionFactory;
                            session = (Session)await reverseFactory.CreateAsync(
                                m_configuration,
                                waitingConnection,
                                endpoint,
                                updateBeforeConnect,
                                m_checkDomain,
                                m_sessionName,
                                m_sessionTimeout,
                                connectIdentity,
                                m_preferredLocales,
                                ct).ConfigureAwait(false);
                            unadopted = null;
                        }
                        else if (m_reverseConnectManager != null)
                        {
                            ISessionFactory reverseFactory =
                                CreateChannelManagerFactory() ?? SessionFactory;

                            session = (Session)await reverseFactory.CreateAsync(
                                m_configuration,
                                m_reverseConnectManager,
                                endpoint,
                                updateBeforeConnect,
                                m_checkDomain,
                                m_sessionName,
                                m_sessionTimeout,
                                connectIdentity,
                                m_preferredLocales,
                                ct).ConfigureAwait(false);
                        }
                        else if (CreateChannelManagerFactory() is ISessionFactory channelFactory)
                        {
                            // Channel-manager-aware path: acquire a shared
                            // managed channel and let the manager drive any
                            // future reconnect transparently. Other sessions
                            // sharing this endpoint join the same channel.
                            // Routed through the factory so the diagnostics mask
                            // configured on SessionFactory is applied, as on the
                            // reverse-connect path above.
                            session = (Session)await channelFactory.CreateAsync(
                                m_configuration,
                                endpoint,
                                updateBeforeConnect,
                                m_checkDomain,
                                m_sessionName,
                                m_sessionTimeout,
                                connectIdentity,
                                m_preferredLocales,
                                ct).ConfigureAwait(false);
                        }
                        else
                        {
                            session = (Session)await SessionFactory.CreateAsync(
                                m_configuration,
                                endpoint,
                                updateBeforeConnect,
                                m_checkDomain,
                                m_sessionName,
                                m_sessionTimeout,
                                connectIdentity,
                                m_preferredLocales,
                                ct).ConfigureAwait(false);
                        }
                    }

                    session.ConfigureChannelReconnectTimeout(m_channelReconnectTimeout, m_sessionTimeout);
                    WireSessionEvents(session);
                    m_publicationTarget = source;
                    RecordAcceptedTarget(source, endpoint);
                    if (refreshBeforeConnect)
                    {
                        PublishEndpoint(endpoint, source);
                    }
                    SetBindingSession(session);
                    if (string.IsNullOrEmpty(m_initialServerUri))
                    {
                        m_initialServerUri = session.ConfiguredEndpoint.Description?.Server?.ApplicationUri;
                    }
                    else if (ReferenceEquals(source, m_configuredEndpoint) && session.RedundantPeerUri != null)
                    {
                        m_initialServerUri = session.RedundantPeerUri;
                    }
                    m_initialServerEndpoint ??= DetachEndpoint(session.ConfiguredEndpoint);
                }
                finally
                {
                    // The session factory does not close a connection it fails
                    // to bind, e.g. when the server certificate is rejected.
                    if (unadopted != null)
                    {
                        CloseUnusedConnection(unadopted);
                    }
                    connectLease?.Dispose();
                }

                // A new server session supersedes one an earlier close already claimed. The
                // interlocked exchange also orders the binding before the retirement check below,
                // so either the retirement fences the bound session or this check observes it.
                Interlocked.CompareExchange(ref m_serverSessionFate, kServerSessionOpen, kServerSessionClosing);
                if (GetRetirementFailure() is ServiceResult retiredAfterCreate)
                {
                    // The new server session is not the retained one and nobody else can reach
                    // it, so close it instead of keeping it bound to a retired facade. A
                    // taken-over server session belongs to someone else and is only abandoned.
                    if (takenHandoff != null)
                    {
                        session.AbandonServerSession();
                    }
                    await DiscardIncompleteSessionAsync(session).ConfigureAwait(false);
                    return retiredAfterCreate;
                }

                try
                {
                    if (m_identityProvider != null)
                    {
                        StartIdentityRefreshLoop();
                    }

                    // Propagate token-reuse failover to the inner
                    // session so a redundancy failover re-activates the existing
                    // session instead of creating a new one.
                    session.EnableTokenReuseFailover = m_enableTokenReuseFailover;

                    // Both engines drop each body after its dispatch: the V2 engine
                    // releases it, a classic subscription keeps only its bytes.
                    session.DeferNotificationDecoding = m_deferNotificationDecoding;

                    // Apply opt-in V2 transfer-on-recreate. The V2 engine
                    // and SubscriptionManager survive in-place re-creates
                    // (failover via Session.RecreateInPlaceAsync), so this
                    // setting persists for the entire session lifetime
                    // once applied here. No-op when the classic engine is
                    // in use.
                    if ((m_transferSubscriptionsOnRecreate || m_poolNotifications) &&
                        session.SubscriptionEngine
                            is DefaultSubscriptionEngine v2 &&
                        v2.SubscriptionManager
                            is Subscriptions.SubscriptionManager v2Manager)
                    {
                        if (m_transferSubscriptionsOnRecreate)
                        {
                            v2Manager.TransferSubscriptionsOnRecreate = true;
                        }
                        if (m_poolNotifications)
                        {
                            v2Manager.PoolNotifications = true;
                        }
                    }

                    // After a takeover failed and a new server session was created instead.
                    await RecreateHandoffSubscriptionsAsync(session, ct).ConfigureAwait(false);

                    await RefreshRedundancyInfoBestEffortAsync(ct).ConfigureAwait(false);
                    if (m_probeMemberServiceLevel || m_monitorServiceLevel)
                    {
                        await SelectInitialRedundantServerAsync(ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                    if (takenHandoff != null)
                    {
                        // A taken-over server session is never closed: abandon it and let the
                        // retry take it over again with the server nonce of this activation.
                        Interlocked.CompareExchange(
                            ref m_pendingHandoff,
                            RefreshHandoff(takenHandoff, session),
                            null);
                        session.AbandonServerSession();
                    }

                    // The inner session is already published but not fully set
                    // up (no identity, no refresh loop, no redundancy info).
                    // Retract it so the retry runs a complete connect instead
                    // of merely reactivating a half-configured anonymous
                    // session and reporting Good.
                    await DiscardIncompleteSessionAsync(session)
                        .ConfigureAwait(false);
                    throw;
                }

                m_logger.ManagedSessionConnectedSessionIdSessionId(session.SessionId);
                ObserveServerSession(session.SessionId);

                m_takeoverRecreate = default;
                Volatile.Write(ref m_takeoverFallbackIdentity, null);
                Volatile.Write(ref m_serverSessionWasTakenOver, takenHandoff == null ? 0 : 1);
                return ServiceResult.Good;
            }
            catch (Exception ex)
            {
                m_logger.ManagedSessionConnectFailed(ex);
                return ToAttemptFailure(ex);
            }
        }

        /// <summary>
        /// Takes the service writer lock for reconnect / failover. Service
        /// calls hold the reader lock for their whole round trip, so on a
        /// silently dead channel they would keep recovery waiting until each
        /// hits its OperationTimeout. Every keep-alive interval, check the
        /// channel: once it is unhealthy, stop waiting for them; the recovery
        /// then replaces the channel, which fails the stale calls, while new
        /// calls stay excluded. On a healthy channel (e.g. a reconnect after
        /// a certificate change) the calls complete normally, so the writer
        /// stays exclusive and does not fail requests the server may have
        /// already executed.
        /// </summary>
        private ValueTask<AsyncReaderWriterLock.Releaser> RecoveryWriterLockAsync(CancellationToken ct)
        {
            TimeSpan drainTimeout = TimeSpan.FromMilliseconds(
                Math.Max(m_session?.KeepAliveInterval ?? 0, MinRecoveryDrainTimeoutMs));
            return m_serviceLock.WriterLockAsync(drainTimeout, m_timeProvider, IsChannelUnhealthy, ct);
        }

        /// <summary>
        /// Whether service calls in flight can no longer complete normally:
        /// the keep-alive stopped or the managed channel is not ready.
        /// </summary>
        private bool IsChannelUnhealthy()
        {
            Session? session = m_session;
            if (session == null || session.KeepAliveStopped)
            {
                return true;
            }
            IManagedTransportChannel? channel = session.ManagedChannel;
            return channel != null && channel.State != ChannelState.Ready;
        }

        private async Task<ServiceResult> HandleManualReconnectAsync(
            ITransportWaitingConnection? connection,
            ITransportChannel? channel,
            CancellationToken callerToken,
            CancellationToken workerToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, workerToken);
            long explicitRequests = Interlocked.Read(ref m_explicitReconnectRequests);
            try
            {
                using IDisposable recovery = InnerSession.DeferSubscriptionRecovery();
                using (await RecoveryWriterLockAsync(linked.Token).ConfigureAwait(false))
                {
                    if (connection == null && channel == null)
                    {
                        connection = await WaitForRecoveryConnectionAsync(
                            InnerSession.ConfiguredEndpoint, null, linked.Token).ConfigureAwait(false);
                    }
                    Session session = InnerSession;
                    IManagedTransportChannel? previousChannel = session.ManagedChannel;
                    try
                    {
                        await session.ReconnectAsync(connection, channel, linked.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        RebindManagedChannelEvents(session, previousChannel);
                    }
                }
                await RefreshRedundancyInfoBestEffortAsync(linked.Token).ConfigureAwait(false);
                CompleteReconnect(explicitRequests);
                return ServiceResult.Good;
            }
            catch (Exception exception)
            {
                m_logger.ManagedSessionReconnectAttemptFailed(exception);
                return ToAttemptFailure(exception);
            }
        }

        private async Task<ServiceResult> HandleReconnectAsync(
            IRetryBudget budget,
            CancellationToken ct)
        {
            if (GetRetirementFailure() is ServiceResult retired)
            {
                return retired;
            }
            Session? session = m_session;
            if (session == null)
            {
                // Nothing to reactivate: the initial connect failed before it
                // created an inner session, and the state machine went straight
                // from Connecting to Reconnecting. Run a full connect so the
                // reconnect policy retries it. Reporting Good instead would
                // move the state machine to Connected with no inner session.
                return await HandleConnectAsync(budget, ct).ConfigureAwait(false);
            }

            // Explicit requests made after this point are served by a later attempt.
            long explicitRequests = Interlocked.Read(ref m_explicitReconnectRequests);
            try
            {
                m_logger.ManagedSessionReconnecting();

                using IDisposable recovery = session.DeferSubscriptionRecovery();
                using (await RecoveryWriterLockAsync(ct)
                    .ConfigureAwait(false))
                {
                    // The channel manager may have recovered the channel while this
                    // reconnect waited out its backoff, e.g. when the faulted lease
                    // was reconnected directly. Reconnecting again would only tear
                    // down the freshly reactivated channel. An explicit reconnect
                    // that is still outstanding always runs.
                    if (explicitRequests <= Interlocked.Read(ref m_explicitReconnectsServed) &&
                        Volatile.Read(ref m_suspendedMaintenanceUri) == null &&
                        ChannelReactivatedSinceReconnectTrigger(session))
                    {
                        Interlocked.Exchange(ref m_reconnectTriggerMark, NoReconnectTrigger);
                        m_reconnectPolicy.Reset();
                        m_logger.ManagedSessionReconnectSkippedChannelRecovered();
                        return ServiceResult.Good;
                    }

                    try
                    {
                        if (Volatile.Read(ref m_suspendedMaintenanceUri) != null && !session.Connected)
                        {
                            await RecreateInPlaceAndRebindAsync(session, null, budget, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            ITransportWaitingConnection? connection = await WaitForRecoveryConnectionAsync(
                                session.ConfiguredEndpoint, budget, ct).ConfigureAwait(false);
                            await session.ReconnectWithConnectionAsync(budget, connection, ct).ConfigureAwait(false);
                        }
                    }
                    catch (ServiceResultException sre) when (
                        sre.StatusCode == StatusCodes.BadSecureChannelClosed &&
                        session.ManagedChannel?.State is ChannelState.Closed or ChannelState.Faulted)
                    {
                        // Rotate from the endpoint currently in use, not from
                        // the originally configured one - otherwise the
                        // selector keeps handing out the first alternate.
                        ConfiguredEndpoint? alternateEndpoint =
                            SelectNextNetworkEndpoint(session.ConfiguredEndpoint);
                        if (alternateEndpoint == null)
                        {
                            m_logger.ManagedSessionManagedChannelFaultedRecreatingSession(sre);
                        }
                        else
                        {
                            m_logger.ManagedSessionManagedChannelFaultedRecreatingSession2(sre);
                        }
                        if (alternateEndpoint == null)
                        {
                            await RecreateInPlaceAndRebindAsync(session, null, budget, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            await ReactivateNextNetworkEndpointAsync(session, budget, sre, ct)
                                .ConfigureAwait(false);
                        }
                    }
                    catch (ServiceResultException sre) when (RequiresEndpointRefresh(sre.StatusCode))
                    {
                        m_logger.ManagedSessionReconnectRejectedStatusRecreatingSession(sre, sre.StatusCode);
                        await RefreshEndpointAndRecreateAsync(
                            session,
                            budget,
                            (target, token) => UpdateEndpointFromServerAsync(target, budget, token),
                            ct).ConfigureAwait(false);
                    }
                    catch (ServiceResultException sre) when (
                        RequiresSessionRecreate(sre.StatusCode))
                    {
                        // The server-side session can no longer be reactivated
                        // by a plain reconnect: e.g. under load the server
                        // processed an ActivateSession (rotating its nonce) but
                        // the response was lost, so every subsequent reconnect
                        // signs the now-stale nonce and is rejected with
                        // BadApplicationSignatureInvalid forever. Fall back to a
                        // fresh CreateSession/ActivateSession, which establishes
                        // a new nonce and recovers the session instead of
                        // looping on the unrecoverable reactivate.
                        m_logger.ManagedSessionReconnectRejectedStatusRecreatingSession(
                            sre,
                            sre.StatusCode);
                        await RecreateInPlaceAndRebindAsync(session, null, budget, ct)
                            .ConfigureAwait(false);
                    }
                    catch (ServiceResultException sre) when (IsConnectivityFailure(sre.StatusCode))
                    {
                        ConfiguredEndpoint? alternateEndpoint =
                            SelectNextNetworkEndpoint(session.ConfiguredEndpoint);
                        if (alternateEndpoint == null)
                        {
                            throw;
                        }

                        await ReactivateNextNetworkEndpointAsync(session, budget, sre, ct)
                            .ConfigureAwait(false);
                    }
                }

                await RefreshRedundancyInfoBestEffortAsync(ct).ConfigureAwait(false);

                if (m_monitorServiceLevel && IsCurrentMemberInMaintenance(m_redundancyInfo))
                {
                    await RefreshRedundancyInfoBestEffortAsync(ct, resolveCachedEndpoints: true)
                        .ConfigureAwait(false);
                    ConfiguredEndpoint? target = SelectEligibleFailoverTarget(m_redundancyHandler!, m_redundancyInfo);
                    if (target == null)
                    {
                        return await SuspendForMaintenanceAsync(m_redundancyInfo, ct).ConfigureAwait(false);
                    }

                    await SwitchToRedundantServerAsync(
                        target, GetFailoverPeerUri(target, configured: false), budget, retirePreviousSession: true, ct)
                        .ConfigureAwait(false);
                    await RefreshRedundancyInfoBestEffortAsync(ct).ConfigureAwait(false);
                }

                Volatile.Write(ref m_suspendedMaintenanceUri, null);
                CompleteReconnect(explicitRequests);
                m_reconnectPolicy.Reset();

                m_logger.ManagedSessionReconnected();

                return ServiceResult.Good;
            }
            catch (Exception ex)
            {
                m_logger.ManagedSessionReconnectAttemptFailed(ex);
                return ToAttemptFailure(ex);
            }
        }

        /// <summary>
        /// Builds the factory that acquires transports from the shared channel
        /// manager, or <see langword="null"/> when no manager is configured.
        /// </summary>
        private ChannelManagerSessionFactory? CreateChannelManagerFactory()
        {
            if (m_channelManager == null)
            {
                return null;
            }

            return new ChannelManagerSessionFactory(
                m_channelManager,
                SessionFactory.Telemetry,
                SessionFactory.ReturnDiagnostics,
                m_timeProvider,
                m_engineFactory,
                m_securityPolicies);
        }

        private ConfiguredEndpoint? SelectNextNetworkEndpoint(
            ConfiguredEndpoint currentEndpoint)
        {
            return m_networkEndpointSelector?.SelectNext(currentEndpoint);
        }

        private async Task ReactivateNextNetworkEndpointAsync(
            Session session,
            IRetryBudget budget,
            ServiceResultException originalFailure,
            CancellationToken ct)
        {
            ConfiguredEndpoint currentEndpoint = session.ConfiguredEndpoint;
            var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                GetEndpointUrl(currentEndpoint)
            };
            ServiceResultException? securityConfigurationMismatch = null;
            ServiceResultException? lastConnectivityFailure = null;
            while (true)
            {
                ConfiguredEndpoint? candidate = SelectNextNetworkEndpoint(currentEndpoint);
                if (candidate == null || !attempted.Add(GetEndpointUrl(candidate)))
                {
                    break;
                }
                currentEndpoint = candidate;
                ServiceResultException? mismatch = GetSecurityConfigurationMismatch(
                    session.ConfiguredEndpoint.Description,
                    candidate.Description);
                if (mismatch != null)
                {
                    securityConfigurationMismatch ??= mismatch;
                    continue;
                }

                try
                {
                    await ReactivateNetworkEndpointAsync(session, candidate, budget, ct)
                        .ConfigureAwait(false);
                    return;
                }
                catch (ServiceResultException exception) when (IsConnectivityFailure(exception.StatusCode))
                {
                    lastConnectivityFailure = exception;
                }
            }

            throw lastConnectivityFailure ?? securityConfigurationMismatch ?? originalFailure;
        }

        private static string GetEndpointUrl(ConfiguredEndpoint endpoint)
        {
            return endpoint.Description.EndpointUrl ?? string.Empty;
        }

        /// <summary>
        /// Creates an error when a candidate endpoint changes an explicitly
        /// configured mode or policy.
        /// </summary>
        internal static ServiceResultException? GetSecurityConfigurationMismatch(
            EndpointDescription required,
            EndpointDescription candidate)
        {
            if (required.SecurityMode != MessageSecurityMode.Invalid &&
                required.SecurityMode != candidate.SecurityMode)
            {
                return ServiceResultException.Create(
                    StatusCodes.BadSecurityModeRejected,
                    "The endpoint security mode '{0}' does not match the required mode '{1}'.",
                    candidate.SecurityMode,
                    required.SecurityMode);
            }

            if (!string.IsNullOrEmpty(required.SecurityPolicyUri) &&
                !string.Equals(
                    required.SecurityPolicyUri,
                    candidate.SecurityPolicyUri,
                    StringComparison.Ordinal))
            {
                return ServiceResultException.Create(
                    StatusCodes.BadSecurityPolicyRejected,
                    $"The endpoint security policy '{candidate.SecurityPolicyUri}' does not match the required policy " +
                    $"'{required.SecurityPolicyUri}'.");
            }

            return null;
        }

        /// <summary>
        /// Throws when a candidate endpoint changes an explicitly configured
        /// mode or policy.
        /// </summary>
        /// <exception cref="ServiceResultException">The candidate changes the
        /// required security mode or policy.</exception>
        private static void ThrowIfSecurityConfigurationMismatch(
            EndpointDescription required,
            EndpointDescription candidate)
        {
            ServiceResultException? mismatch = GetSecurityConfigurationMismatch(required, candidate);
            if (mismatch != null)
            {
                throw mismatch;
            }
        }

        /// <summary>
        /// Reactivates the session against the given endpoint reusing the current
        /// AuthenticationToken instead of recreating it. Used by client replica sets
        /// to fast-activate a mirrored session on promotion. The standby still performs
        /// the full ActivateSession signature validation.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="endpoint"/> is <c>null</c>.</exception>
        public async ValueTask ReactivateMirroredSessionAsync(
            ConfiguredEndpoint endpoint,
            CancellationToken ct = default)
        {
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            using (await m_serviceLock.WriterLockAsync(ct)
                .ConfigureAwait(false))
            {
                Session session = InnerSession;
                ThrowIfSecurityConfigurationMismatch(session.ConfiguredEndpoint.Description, endpoint.Description);
                string expectedPeerUri = GetFailoverPeerUri(endpoint, configured: true);
                await SwitchEndpointAsync(
                    session,
                    endpoint,
                    async target =>
                    {
                        IManagedTransportChannel? previousChannel = session.ManagedChannel;
                        try
                        {
                            ServerPeerIdentity.ValidateEndpoint(target, expectedPeerUri);
                            ITransportWaitingConnection? connection = await WaitForRecoveryConnectionAsync(
                                target, null, ct).ConfigureAwait(false);
                            try
                            {
                                await session.ReactivateMirroredSessionAsync(target, connection, ct, expectedPeerUri)
                                    .ConfigureAwait(false);
                            }
                            catch
                            {
                                if (connection != null)
                                {
                                    CloseUnusedConnection(connection);
                                }
                                throw;
                            }
                        }
                        finally
                        {
                            RebindManagedChannelEvents(session, previousChannel);
                        }
                    },
                    ct).ConfigureAwait(false);
            }

            m_reconnectPolicy.Reset();
        }

        /// <summary>
        /// True when a reconnect (reactivate) failure status indicates the
        /// server-side session can no longer be reactivated and must be fully
        /// recreated (fresh CreateSession/ActivateSession). These arise when the
        /// server dropped or closed the session, or when a lost ActivateSession
        /// response left the client signing a stale server nonce that is now
        /// permanently rejected.
        /// </summary>
        private static bool RequiresSessionRecreate(StatusCode statusCode)
        {
            return Session.RequiresSessionRecreate(statusCode);
        }

        private static bool RequiresEndpointRefresh(StatusCode statusCode)
        {
            return statusCode == StatusCodes.BadSecurityChecksFailed ||
                statusCode == StatusCodes.BadCertificateInvalid ||
                statusCode == StatusCodes.BadCertificateUntrusted;
        }

        private static bool IsConnectivityFailure(StatusCode statusCode)
        {
            return statusCode == StatusCodes.BadTcpInternalError ||
                statusCode == StatusCodes.BadCommunicationError ||
                statusCode == StatusCodes.BadNotConnected ||
                statusCode == StatusCodes.BadConnectionClosed ||
                statusCode == StatusCodes.BadSecureChannelClosed ||
                statusCode == StatusCodes.BadNoCommunication ||
                statusCode == StatusCodes.BadTimeout ||
                statusCode == StatusCodes.BadRequestTimeout;
        }

        /// <summary>
        /// Refreshes the endpoint the session works on from the server's
        /// discovery endpoint, checks the result against it and recreates the
        /// session against exactly the endpoint that passed the checks. The
        /// inner session adopts that endpoint before it connects and keeps it
        /// when the recreate fails; the endpoint it adopted is the one the
        /// session works on. The accepted endpoint is also published to the
        /// endpoint the session's copy was taken from.
        /// </summary>
        /// <param name="session">The inner session to recreate.</param>
        /// <param name="budget">The retry budget of the reconnect.</param>
        /// <param name="update">Refreshes the detached endpoint it is given.</param>
        /// <param name="ct">The cancellation token.</param>
        internal async Task RefreshEndpointAndRecreateAsync(
            Session session,
            IRetryBudget budget,
            Func<ConfiguredEndpoint, CancellationToken, Task> update,
            CancellationToken ct)
        {
            ConfiguredEndpoint publicationTarget = m_publicationTarget;
            ConfiguredEndpoint validated = await RefreshAndValidateEndpointAsync(
                session.ConfiguredEndpoint,
                publicationTarget,
                async (candidate, token) =>
                {
                    await update(candidate, token).ConfigureAwait(false);
                    if (session.RedundantPeerUri is string expectedUri)
                    {
                        ServerPeerIdentity.ValidateEndpoint(candidate, expectedUri);
                    }
                },
                ValidateRediscoveredEndpoint,
                ct).ConfigureAwait(false);
            RecordAcceptedTarget(publicationTarget, validated);
            await RecreateInPlaceCoreAndRebindAsync(session, validated, budget, ct).ConfigureAwait(false);
        }

        private async Task UpdateEndpointFromServerAsync(
            ConfiguredEndpoint target,
            IRetryBudget? budget,
            CancellationToken ct)
        {
            ITransportWaitingConnection? connection = await WaitForRecoveryConnectionAsync(target, budget, ct)
                .ConfigureAwait(false);
            if (connection == null)
            {
                await target.UpdateFromServerAsync(m_configuration, SessionFactory.Telemetry, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await target.UpdateFromServerAsync(
                    target.EndpointUrl!, connection, target.Description.SecurityMode,
                    target.Description.SecurityPolicyUri!, SessionFactory.Telemetry, ct)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Refreshes a detached copy of <paramref name="current"/>, the
        /// endpoint the session works on, through <paramref name="update"/>.
        /// The rediscovered endpoint is accepted only when it keeps the
        /// security mode and policy of <paramref name="current"/> and
        /// <paramref name="validator"/>, when set, returns a Good result for
        /// it with <paramref name="current"/> as the current endpoint. Only
        /// then is the rediscovered description published to
        /// <paramref name="publicationTarget"/>, which other sessions may
        /// share; it is never read. The check is fail-closed: a changed
        /// security configuration, a validator result that is not Good, or a
        /// refresh or validator that throws or is cancelled, publishes
        /// nothing.
        /// </summary>
        /// <returns>The detached endpoint that passed the checks; the session
        /// is recreated against it.</returns>
        /// <exception cref="ServiceResultException">The rediscovered endpoint
        /// changes the security mode or policy
        /// (<see cref="StatusCodes.BadSecurityModeRejected"/>,
        /// <see cref="StatusCodes.BadSecurityPolicyRejected"/>; the validator
        /// is not called), or the validator rejected it: a Bad result is
        /// thrown as it is, an Uncertain or missing result as
        /// <see cref="StatusCodes.BadSecurityChecksFailed"/>. When the
        /// current endpoint has no description to check against, nothing is
        /// refreshed and <see cref="StatusCodes.BadInternalError"/> is
        /// thrown.</exception>
        internal static async Task<ConfiguredEndpoint> RefreshAndValidateEndpointAsync(
            ConfiguredEndpoint current,
            ConfiguredEndpoint publicationTarget,
            Func<ConfiguredEndpoint, CancellationToken, Task> update,
            RediscoveredEndpointValidator? validator,
            CancellationToken ct)
        {
            // ConfiguredEndpoint never holds a null Description (its
            // constructors substitute or reject null and Update clones a
            // non-null description); should that ever change, fail the
            // reconnect here rather than continue without a snapshot.
            EndpointDescription accepted = CoreUtils.Clone(current.Description) ??
                throw new ServiceResultException(
                    StatusCodes.BadInternalError,
                    "The configured endpoint has no description to validate the rediscovered endpoint against.");
            ConfiguredEndpoint candidate = DetachEndpoint(current);

            await update(candidate, ct).ConfigureAwait(false);

            await ValidateCandidateAsync(accepted, candidate.Description, validator, ct).ConfigureAwait(false);

            PublishEndpoint(candidate, publicationTarget);
            return candidate;
        }

        /// <summary>
        /// Accepts <paramref name="candidate"/> in place of
        /// <paramref name="accepted"/> only when it keeps the security mode
        /// and policy and <paramref name="validator"/>, when set, returns a
        /// Good result for it.
        /// </summary>
        /// <exception cref="ServiceResultException">The candidate changes the
        /// security mode or policy, or the validator rejected it: a Bad result
        /// is thrown as it is, an Uncertain or missing result as
        /// <see cref="StatusCodes.BadSecurityChecksFailed"/>.</exception>
        private static async Task ValidateCandidateAsync(
            EndpointDescription accepted,
            EndpointDescription candidate,
            RediscoveredEndpointValidator? validator,
            CancellationToken ct)
        {
            ThrowIfSecurityConfigurationMismatch(accepted, candidate);

            ServiceResult? result = validator == null
                ? ServiceResult.Good
                : await validator(accepted, candidate, ct).ConfigureAwait(false);

            // A refresh or validator may ignore the token and still complete;
            // a cancelled check is never an acceptance.
            ct.ThrowIfCancellationRequested();

            if (result == null || !ServiceResult.IsGood(result))
            {
                throw new ServiceResultException(
                    result != null && ServiceResult.IsBad(result)
                        ? result
                        : new ServiceResult(
                            StatusCodes.BadSecurityChecksFailed,
                            new LocalizedText("The rediscovered endpoint was not accepted.")));
            }
        }

        /// <summary>
        /// Copies <paramref name="target"/> for the session to connect or
        /// switch to. When the session used <paramref name="target"/> before
        /// and its description changed since, another session sharing it
        /// published that change, so it is checked like a rediscovered
        /// endpoint against what this session accepted for the target. A
        /// change that is not accepted is not taken over: the session uses
        /// its own copy of the target again.
        /// </summary>
        private async Task<ConfiguredEndpoint> DetachTargetAsync(ConfiguredEndpoint target, CancellationToken ct)
        {
            ConfiguredEndpoint detached = DetachEndpoint(target);
            if (!m_acceptedTargets.TryGetValue(target, out ConfiguredEndpoint? accepted) ||
                accepted.Description.IsEqual(detached.Description))
            {
                return detached;
            }

            try
            {
                await ValidateCandidateAsync(
                    CoreUtils.Clone(accepted.Description)!,
                    detached.Description,
                    ValidateRediscoveredEndpoint,
                    ct).ConfigureAwait(false);
                return detached;
            }
            catch (ServiceResultException sre)
            {
                m_logger.ManagedSessionPublishedEndpointNotAccepted(sre, target.EndpointUrl);
                return DetachEndpoint(accepted);
            }
        }

        /// <summary>
        /// Remembers <paramref name="accepted"/>, the session's copy, as what
        /// the session accepted for <paramref name="target"/>.
        /// </summary>
        private void RecordAcceptedTarget(ConfiguredEndpoint target, ConfiguredEndpoint accepted)
        {
            m_acceptedTargets.Remove(target);
            m_acceptedTargets.Add(target, accepted);
        }

        /// <summary>
        /// Copies <paramref name="endpoint"/> into an endpoint that only the
        /// session uses.
        /// </summary>
        private static ConfiguredEndpoint DetachEndpoint(ConfiguredEndpoint endpoint)
        {
            ConfiguredEndpoint detached = CoreUtils.Clone(endpoint)!;
            if (endpoint.Collection != null)
            {
                detached.Collection = endpoint.Collection;
            }
            detached.DiscoveryEndpoints = endpoint.DiscoveryEndpoints;
            return detached;
        }

        /// <summary>
        /// Publishes the description the session accepted to the endpoint its
        /// copy was taken from.
        /// </summary>
        private static void PublishEndpoint(ConfiguredEndpoint accepted, ConfiguredEndpoint target)
        {
            target.Update(accepted.Description);
            target.DiscoveryEndpoints = accepted.DiscoveryEndpoints;
        }

        /// <summary>
        /// Switches the session to a copy of <paramref name="target"/>, checked
        /// against what the session accepted for it before, through
        /// <paramref name="switchAsync"/>. The inner session adopts the copy
        /// before it connects and keeps it when the switch fails. Once it has
        /// adopted the copy, whether the switch succeeded or not, the session
        /// works on the copy and publishes accepted rediscoveries to
        /// <paramref name="target"/>.
        /// </summary>
        private async Task SwitchEndpointAsync(
            Session session,
            ConfiguredEndpoint target,
            Func<ConfiguredEndpoint, Task> switchAsync,
            CancellationToken ct)
        {
            ConfiguredEndpoint detached = await DetachTargetAsync(target, ct).ConfigureAwait(false);
            try
            {
                await switchAsync(detached).ConfigureAwait(false);
            }
            finally
            {
                if (ReferenceEquals(session.ConfiguredEndpoint, detached))
                {
                    m_publicationTarget = target;
                    RecordAcceptedTarget(target, detached);
                }
            }
        }

        /// <summary>
        /// Builds the <see cref="ServiceResult"/> reported to the connection state
        /// machine for a failed connect, reconnect, or failover attempt.
        /// </summary>
        /// <remarks>
        /// For a <see cref="ServiceResultException"/> the inner
        /// <see cref="ServiceResultException.Result"/> is preserved so a
        /// server-provided retry-after hint (carried in
        /// <see cref="ServiceResult.AdditionalInfo"/> or the localized message)
        /// survives to the adaptive reconnect policy. <c>new ServiceResult(ex)</c>
        /// would otherwise overwrite <see cref="ServiceResult.AdditionalInfo"/> with
        /// the exception message and drop the hint.
        /// </remarks>
        /// <param name="ex">
        /// The exception that caused the attempt to fail.
        /// </param>
        /// <returns>
        /// The result forwarded to the connection state machine.
        /// </returns>
        private static ServiceResult ToAttemptFailure(Exception ex)
        {
            if (ex is ServiceResultException sre)
            {
                return sre.Result;
            }

            return new ServiceResult(ex);
        }

        private async Task<ServiceResult> HandleFailoverAsync(
            IRetryBudget budget,
            CancellationToken ct)
        {
            if (GetRetirementFailure() is ServiceResult retired)
            {
                return retired;
            }
            if (m_redundancyHandler == null)
            {
                return new ServiceResult(
                    StatusCodes.BadNotSupported);
            }

            ConfiguredEndpoint? failoverEndpoint = null;
            try
            {
                await RefreshRedundancyInfoBestEffortAsync(ct).ConfigureAwait(false);
                if (m_redundancyInfo == null)
                {
                    return new ServiceResult(StatusCodes.BadNothingToDo);
                }

                ConfiguredEndpoint currentEndpoint = m_session?.ConfiguredEndpoint
                    ?? ConfiguredEndpoint;
                await RefreshRedundancyInfoBestEffortAsync(ct, resolveCachedEndpoints: true).ConfigureAwait(false);
                failoverEndpoint = SelectEligibleFailoverTarget(m_redundancyHandler, m_redundancyInfo);

                if (failoverEndpoint == null)
                {
                    if (m_monitorServiceLevel && IsCurrentMemberInMaintenance(m_redundancyInfo))
                    {
                        return await SuspendForMaintenanceAsync(m_redundancyInfo, ct).ConfigureAwait(false);
                    }
                    return new ServiceResult(
                        StatusCodes.BadNothingToDo);
                }

                m_logger.ManagedSessionFailingOverEndpoint(failoverEndpoint.EndpointUrl);

                ThrowIfSecurityConfigurationMismatch(currentEndpoint.Description, failoverEndpoint.Description);
                ServiceResult switched = await SwitchToRedundantServerAsync(
                        failoverEndpoint,
                        GetFailoverPeerUri(failoverEndpoint, configured: false),
                        budget,
                        retirePreviousSession: false,
                        ct)
                    .ConfigureAwait(false);
                if (ServiceResult.IsBad(switched))
                {
                    return switched;
                }

                ClearFailedFailoverTarget(failoverEndpoint);
                m_logger.ManagedSessionFailoverComplete();

                return ServiceResult.Good;
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException && failoverEndpoint != null)
                {
                    InvalidateFailoverTarget(failoverEndpoint);
                }
                m_logger.ManagedSessionFailoverFailed(ex);
                return ToAttemptFailure(ex);
            }
        }

        private async Task RefreshRedundancyInfoBestEffortAsync(
            CancellationToken ct,
            bool resolveCachedEndpoints = false)
        {
            ct.ThrowIfCancellationRequested();
            IServerRedundancyHandler? handler = m_redundancyHandler;
            if (handler == null)
            {
                return;
            }
            if (resolveCachedEndpoints)
            {
                ServerRedundancyInfo? snapshot = m_redundancyInfo;
                if (handler is not IServerRedundancyEndpointCache cache || snapshot == null)
                {
                    if ((m_probeMemberServiceLevel || m_memberConnections != null) && snapshot != null)
                    {
                        ServerRedundancyInfo updated = ApplyMemberConnections(snapshot, ConfiguredEndpoint);
                        if (m_probeMemberServiceLevel)
                        {
                            updated = await ProbeMemberServiceLevelsAsync(
                                updated, ConfiguredEndpoint, ct).ConfigureAwait(false);
                        }
                        Interlocked.CompareExchange(ref m_redundancyInfo, updated, snapshot);
                    }
                    return;
                }
                if (m_redundancyEndpointRefreshTask is { IsCompleted: false } pending)
                {
                    try
                    {
                        await pending.WaitAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // The previous connection's refresh was cancelled; retry using this failover's token.
                    }
                }
                snapshot = Volatile.Read(ref m_redundancyInfo) ?? snapshot;
                await StartRedundancyEndpointRefresh(cache, snapshot, m_probeMemberServiceLevel, ct)
                    .WaitAsync(ct).ConfigureAwait(false);
                return;
            }

            Task<ServerRedundancyInfo>? previous = m_redundancyRefreshTask;
            if (previous != null && !previous.IsCompleted)
            {
                return;
            }
            Func<CancellationToken, ValueTask<ServerRedundancyInfo>> operation =
                handler is IServerRedundancyEndpointCache reader
                    ? token => reader.ReadRedundancyInfoAsync(this, token)
                    : token => handler.FetchRedundancyInfoAsync(this, token);
            Task<ServerRedundancyInfo>? refresh = null;
            try
            {
                refresh = FetchRedundancySnapshotAsync(operation, ct);
                m_redundancyRefreshTask = refresh;
                m_redundancyInfo = ApplyMemberConnections(
                    await refresh.WaitAsync(m_redundancyRefreshTimeout, m_timeProvider, ct)
                        .ConfigureAwait(false)
                        ?? throw ServiceResultException.Unexpected("The redundancy handler returned no snapshot."),
                    ConfiguredEndpoint);
                if (m_redundancyInfo is { Mode: RedundancySupport.Transparent, CurrentServerId.Length: > 0 })
                {
                    string currentServerId = m_redundancyInfo.CurrentServerId;
                    string? previousServerId = Interlocked.Exchange(ref m_lastTransparentServerId, currentServerId);
                    if (previousServerId != null &&
                        !string.Equals(previousServerId, currentServerId, StringComparison.Ordinal))
                    {
                        m_refreshConditionsAfterFailover = true;
                    }
                }
                if (handler is IServerRedundancyEndpointCache cache &&
                    m_redundancyInfo.Mode is not (RedundancySupport.None or RedundancySupport.Transparent))
                {
                    _ = StartRedundancyEndpointRefresh(cache, m_redundancyInfo, probeMembers: false, ct);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                if (refresh != null)
                {
                    _ = ObserveLateRedundancyRefreshAsync(refresh);
                }
                ct.ThrowIfCancellationRequested();
                m_logger.ManagedSessionRedundancyDiscoveryFailed(exception);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                m_logger.ManagedSessionRedundancyDiscoveryFailed(exception);
            }
        }

        /// <summary>
        /// Resolves the endpoints of the members in the background and, with
        /// <paramref name="probeMembers"/>, reads their ServiceLevel. Probing
        /// only runs for a selection or failover decision, never for a
        /// routine refresh.
        /// </summary>
        private Task<ServerRedundancyInfo> StartRedundancyEndpointRefresh(
            IServerRedundancyEndpointCache cache,
            ServerRedundancyInfo snapshot,
            bool probeMembers,
            CancellationToken ct)
        {
            if (m_redundancyEndpointRefreshTask is { IsCompleted: false } previous)
            {
                return previous;
            }
            var completion = new TaskCompletionSource<ServerRedundancyInfo>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            m_redundancyEndpointRefreshTask = completion.Task;
            ConfiguredEndpoint current = ConfiguredEndpoint;
            if (!m_backgroundWork.Run("RefreshRedundantEndpoints", async shutdown =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown);
                try
                {
                    ServerRedundancyInfo resolved = ApplyMemberConnections(
                        await cache.ResolveCachedEndpointsAsync(
                            snapshot, current, linked.Token,
                            m_memberConnections == null ? null : m_initialServerEndpoint)
                            .ConfigureAwait(false),
                        current);
                    if (probeMembers)
                    {
                        resolved = await ProbeMemberServiceLevelsAsync(resolved, current, linked.Token)
                            .ConfigureAwait(false);
                    }
                    linked.Token.ThrowIfCancellationRequested();
                    Interlocked.CompareExchange(ref m_redundancyInfo, resolved, snapshot);
                    completion.TrySetResult(resolved);
                }
                catch (OperationCanceledException exception)
                {
                    completion.TrySetCanceled(exception.CancellationToken);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    completion.TrySetException(exception);
                }
            }))
            {
                completion.TrySetCanceled(CancellationToken.None);
            }
            _ = ObserveLateRedundancyRefreshAsync(completion.Task);
            return completion.Task;
        }

        private async Task<ServerRedundancyInfo> FetchRedundancySnapshotAsync(
            Func<CancellationToken, ValueTask<ServerRedundancyInfo>> operation,
            CancellationToken ct)
        {
            using CancellationTokenSource timeout = m_timeProvider.CreateCancellationTokenSource(
                m_redundancyRefreshTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            return await operation(linked.Token).ConfigureAwait(false);
        }

        private async Task ObserveLateRedundancyRefreshAsync(Task<ServerRedundancyInfo> refresh)
        {
            try
            {
                await refresh.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The bounded refresh already cancelled this operation.
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                m_logger.ManagedSessionRedundancyDiscoveryFailed(exception);
            }
        }

        private async Task HandleCloseSessionAsync(CancellationToken ct)
        {
            await StopIdentityRefreshLoopAsync().ConfigureAwait(false);

            if (Interlocked.CompareExchange(
                ref m_serverSessionFate, kServerSessionClosing, kServerSessionOpen) == kServerSessionRetained)
            {
                // The retirement owns the inner session and releases it without closing the
                // server session, which belongs to its new owner.
                m_closeResult = StatusCodes.Good;
                return;
            }

            Session? session = m_session;
            if (session != null)
            {
                SetBindingSession(null);
                UnwireSessionEvents(session);

                try
                {
                    m_closeResult = await session
                        .CloseAsync(m_closeTimeout, m_closeChannel, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    m_logger.ManagedSessionSessionCloseFailed(ex);
                    m_closeResult = StatusCodes.Bad;
                }

                // Disposing a session closes and disposes its transport
                // channel, so the channel has to be released first when the
                // caller asked to keep it open.
                if (m_closeChannel)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    await session.DisposeKeepingChannelAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Retracts an inner session that was published before its setup
        /// completed, so the connect retry does not mistake it for a usable
        /// session.
        /// </summary>
        private async Task DiscardIncompleteSessionAsync(Session session)
        {
            await StopIdentityRefreshLoopAsync().ConfigureAwait(false);

            if (ReferenceEquals(m_session, session))
            {
                m_session = null;
            }

            UnwireSessionEvents(session);

            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m_logger.ManagedSessionSessionCloseFailed(ex);
            }
        }

        /// <summary>
        /// Recreates the session in place, against a copy of
        /// <paramref name="endpoint"/> when set, which must keep the security
        /// mode and policy of the endpoint the session works on. With
        /// <paramref name="retirePreviousSession"/>, a newly created session
        /// closes the session it replaces on the previous Server.
        /// </summary>
        private async Task RecreateInPlaceAndRebindAsync(
            Session session,
            ConfiguredEndpoint? endpoint,
            IRetryBudget budget,
            CancellationToken ct,
            bool retirePreviousSession = false,
            string? expectedPeerUri = null)
        {
            if (endpoint == null)
            {
                await RecreateInPlaceCoreAndRebindAsync(session, null, budget, ct).ConfigureAwait(false);
                return;
            }

            ThrowIfSecurityConfigurationMismatch(session.ConfiguredEndpoint.Description, endpoint.Description);
            await SwitchEndpointAsync(
                session,
                endpoint,
                target => RecreateInPlaceCoreAndRebindAsync(
                    session, target, budget, ct, retirePreviousSession, expectedPeerUri),
                ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Recreates the session in place and, whatever the outcome, rebinds
        /// the channel events afterwards. Every in-place recreate has to go
        /// through here: the recreate swaps the managed channel lease, and the
        /// rebind is what keeps later channel faults triggering a reconnect.
        /// </summary>
        private async Task RecreateInPlaceCoreAndRebindAsync(
            Session session,
            ConfiguredEndpoint? endpoint,
            IRetryBudget budget,
            CancellationToken ct,
            bool retirePreviousSession = false,
            string? expectedPeerUri = null)
        {
            IManagedTransportChannel? previousChannel = session.ManagedChannel;
            try
            {
                if (endpoint != null && expectedPeerUri != null)
                {
                    ServerPeerIdentity.ValidateEndpoint(endpoint, expectedPeerUri);
                }
                ITransportWaitingConnection? connection = await WaitForRecoveryConnectionAsync(
                    endpoint ?? session.ConfiguredEndpoint, budget, switching: endpoint != null, ct)
                    .ConfigureAwait(false);
                try
                {
                    await session.RecreateInPlaceAsync(
                        endpoint, budget, connection, ct, retirePreviousSession, expectedPeerUri)
                        .ConfigureAwait(false);
                }
                catch
                {
                    if (connection != null && (expectedPeerUri != null || session.RedundantPeerUri != null))
                    {
                        CloseUnusedConnection(connection);
                    }
                    throw;
                }
            }
            finally
            {
                RebindManagedChannelEvents(session, previousChannel);
            }
        }

        private async Task ReactivateNetworkEndpointAsync(
            Session session,
            ConfiguredEndpoint endpoint,
            IRetryBudget budget,
            CancellationToken ct)
        {
            ThrowIfSecurityConfigurationMismatch(session.ConfiguredEndpoint.Description, endpoint.Description);
            await SwitchEndpointAsync(
                session,
                endpoint,
                async target =>
                {
                    IManagedTransportChannel? previousChannel = session.ManagedChannel;
                    try
                    {
                        ITransportWaitingConnection? connection = await WaitForRecoveryConnectionAsync(
                            target, budget, switching: false, ct).ConfigureAwait(false);
                        await session.ReactivateOnNetworkEndpointAsync(target, connection, budget, ct)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        RebindManagedChannelEvents(session, previousChannel);
                    }
                },
                ct).ConfigureAwait(false);
        }

        private Task<ITransportWaitingConnection?> WaitForRecoveryConnectionAsync(
            ConfiguredEndpoint endpoint,
            IRetryBudget? budget,
            CancellationToken ct)
        {
            return WaitForRecoveryConnectionAsync(endpoint, budget, switching: false, ct);
        }

        /// <summary>
        /// Waits for the reverse connection of a recovery or switch attempt,
        /// or returns <c>null</c> when the session dials.
        /// </summary>
        /// <param name="endpoint">The endpoint of the attempt.</param>
        /// <param name="budget">The reconnect budget that bounds the wait.</param>
        /// <param name="switching"><c>true</c> when the session switches to
        /// another member of a redundant Server set.</param>
        /// <param name="ct">Cancellation token.</param>
        private async Task<ITransportWaitingConnection?> WaitForRecoveryConnectionAsync(
            ConfiguredEndpoint endpoint,
            IRetryBudget? budget,
            bool switching,
            CancellationToken ct)
        {
            string? serverUri = endpoint.ReverseConnect?.ServerUri ?? endpoint.Description.Server?.ApplicationUri;
            // A member of a redundant Server set reached over its reverse connections is reached that way again.
            bool member = m_memberConnections != null &&
                !string.IsNullOrEmpty(serverUri);
            // The initial Server keeps the source or manager it was connected over; every other member
            // is reached over the member connections.
            bool otherMember = member && !IsInitialServer(serverUri!);
            if (m_reverseConnectManager != null && !otherMember)
            {
                return await m_reverseConnectManager.WaitForConnectionAsync(
                    endpoint.EndpointUrl!,
                    serverUri,
                    ct).ConfigureAwait(false);
            }
            IReverseConnectionSource? source = otherMember
                ? m_memberConnections
                : m_reverseConnectionSource;
            if (source != null)
            {
                Uri? announced = member && ReferenceEquals(source, m_memberConnections)
                    ? SelectMemberEndpointUrl(m_memberConnections!, serverUri!, endpoint)
                    : null;
                // A switch, also after the reconnect budget ran out, waits for the member's connection.
                TimeSpan minimumWait = switching && member ? m_peerProbeTimeout : TimeSpan.Zero;
                return await WaitForSourceConnectionAsync(
                    source,
                    endpoint,
                    announced ?? endpoint.EndpointUrl!,
                    budget,
                    minimumWait,
                    ct).ConfigureAwait(false);
            }
            if (m_reverseConnectRequired)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecureChannelClosed, "A fresh reverse connection is required.");
            }
            return null;
        }

        /// <summary>
        /// Waits for a connection from the reverse connection source. During
        /// recovery the wait ends with <see cref="StatusCodes.BadTimeout"/> once
        /// the reconnect budget is used up. A connection that arrives after the
        /// wait was cancelled is closed, because no attempt will use it.
        /// </summary>
        /// <exception cref="ServiceResultException">The budget ran out or the
        /// source returned no connection.</exception>
        private Task<ITransportWaitingConnection> WaitForSourceConnectionAsync(
            ConfiguredEndpoint endpoint,
            IRetryBudget? budget,
            CancellationToken ct)
        {
            return WaitForSourceConnectionAsync(
                m_reverseConnectionSource!, endpoint, endpoint.EndpointUrl!, budget, TimeSpan.Zero, ct);
        }

        /// <inheritdoc cref="WaitForSourceConnectionAsync(ConfiguredEndpoint, IRetryBudget?, CancellationToken)"/>
        /// <param name="source">The source to wait on.</param>
        /// <param name="endpoint">The endpoint whose server is awaited.</param>
        /// <param name="endpointUrl">The endpoint url passed to the source.</param>
        /// <param name="budget">The reconnect budget that bounds the wait.</param>
        /// <param name="minimumWait">The least time to wait, even when the
        /// budget has less left, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
        /// <param name="ct">Cancellation token.</param>
        private async Task<ITransportWaitingConnection> WaitForSourceConnectionAsync(
            IReverseConnectionSource source,
            ConfiguredEndpoint endpoint,
            Uri endpointUrl,
            IRetryBudget? budget,
            TimeSpan minimumWait,
            CancellationToken ct)
        {
            TimeSpan? remaining = GetRemainingReconnectTime(budget);
            if (remaining is TimeSpan left && (minimumWait == Timeout.InfiniteTimeSpan || left < minimumWait))
            {
                remaining = minimumWait == Timeout.InfiniteTimeSpan ? null : minimumWait;
            }
            if (remaining == TimeSpan.Zero)
            {
                throw ReverseConnectionBudgetExhausted();
            }
            using CancellationTokenSource? budgetCts = remaining == null
                ? null
                : m_timeProvider.CreateCancellationTokenSource(remaining.Value);
            using CancellationTokenSource? linked = budgetCts == null
                ? null
                : CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);
            CancellationToken waitCt = linked?.Token ?? ct;

            ITransportWaitingConnection? connection;
            try
            {
                connection = await source.WaitForConnectionAsync(
                    endpointUrl,
                    endpoint.ReverseConnect?.ServerUri ?? endpoint.Description.Server?.ApplicationUri,
                    waitCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budgetCts != null &&
                budgetCts.IsCancellationRequested)
            {
                await WaitUntilBudgetExhaustedAsync(budget!, ct).ConfigureAwait(false);
                throw ReverseConnectionBudgetExhausted();
            }

            if (connection == null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadUnexpectedError, "The reverse connection source returned no connection.");
            }
            if (waitCt.IsCancellationRequested)
            {
                CloseUnusedConnection(connection);
                ct.ThrowIfCancellationRequested();
                await WaitUntilBudgetExhaustedAsync(budget!, ct).ConfigureAwait(false);
                throw ReverseConnectionBudgetExhausted();
            }
            return connection;
        }

        /// <summary>
        /// Waits until the reconnect budget reports itself exhausted. The budget
        /// timer can fire before the budget's own clock reaches the limit; the
        /// state machine would then start one more attempt with the time left.
        /// </summary>
        private async Task WaitUntilBudgetExhaustedAsync(IRetryBudget budget, CancellationToken ct)
        {
            while (!budget.IsExhausted && budget.ElapsedSinceFirstAttempt > TimeSpan.Zero &&
                GetRemainingReconnectTime(budget) is TimeSpan remaining)
            {
                await m_timeProvider.Delay(
                    remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1),
                    ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The time left in the reconnect budget, or <c>null</c> when there is
        /// no budget or it is unlimited.
        /// </summary>
        private TimeSpan? GetRemainingReconnectTime(IRetryBudget? budget)
        {
            // Zero and Timeout.InfiniteTimeSpan both select an unlimited budget.
            if (budget == null || m_maxTotalReconnectTime <= TimeSpan.Zero)
            {
                return null;
            }
            TimeSpan remaining = m_maxTotalReconnectTime - budget.ElapsedSinceFirstAttempt;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        private static ServiceResultException ReverseConnectionBudgetExhausted()
        {
            return new ServiceResultException(
                StatusCodes.BadTimeout,
                "No reverse connection arrived within the reconnect time budget.");
        }

        private void CloseUnusedConnection(ITransportWaitingConnection connection)
        {
            m_logger.ManagedSessionUnusedReverseConnectionClosed(connection.EndpointUrl);
            (connection.Handle as IUaSCByteTransport)?.Close();
        }

        /// <summary>
        /// Re-subscribes to the channel state of the lease a session currently
        /// holds. An in-place recreate swaps the managed channel lease, which
        /// would otherwise silently drop the handler wired in
        /// <see cref="WireSessionEvents"/> and stop later channel faults from
        /// triggering a reconnect.
        /// </summary>
        private void RebindManagedChannelEvents(
            Session session,
            IManagedTransportChannel? previousChannel)
        {
            IManagedTransportChannel? currentChannel = session.ManagedChannel;
            if (ReferenceEquals(previousChannel, currentChannel))
            {
                return;
            }

            previousChannel?.StateChanged -= OnManagedChannelStateChanged;
            currentChannel?.StateChanged += OnManagedChannelStateChanged;
            SeedChannelReconnectTracking(currentChannel);
        }

        /// <summary>
        /// Re-derives the channel-reconnect suppression from the lease now in
        /// use. The Ready/Faulted/Closed transition that would have cleared a
        /// reconnect tracked on the previous lease is never observed once its
        /// handler is removed, and the new lease's attach-time state is raised
        /// before the handler is added, so a stale count would otherwise
        /// suppress every later keep-alive-triggered reconnect.
        /// </summary>
        private void SeedChannelReconnectTracking(IManagedTransportChannel? channel)
        {
            bool reconnecting = channel?.State is
                ChannelState.TransportReconnecting or
                ChannelState.TransportConnectedSessionReactivating;
            Interlocked.Exchange(ref m_channelReconnectInProgress, reconnecting ? 1 : 0);
            Volatile.Write(
                ref m_channelReconnectStartedAt,
                reconnecting ? m_timeProvider.GetTimestamp() : 0);
        }

        private void WireSessionEvents(Session session)
        {
            session.KeepAlive += OnInnerKeepAlive;
            session.Notification += OnInnerNotification;
            session.PublishError += OnInnerPublishError;
            session.SessionGenerationChanged += OnInnerSessionGenerationChanged;
            lock (m_acknowledgementEventLock)
            {
                m_acknowledgementEventSession = session;
                UpdateAcknowledgementForwardingLocked();
            }
            session.SubscriptionsChanged +=
                OnInnerSubscriptionsChanged;
            session.SessionClosing += OnInnerSessionClosing;
            session.SessionConfigurationChanged +=
                OnInnerSessionConfigurationChanged;
            session.RenewUserIdentity +=
                OnInnerRenewUserIdentity;
            session.ManagedChannel?.StateChanged
                    += OnManagedChannelStateChanged;
            SeedChannelReconnectTracking(session.ManagedChannel);
        }

        private void UnwireSessionEvents(Session session)
        {
            session.KeepAlive -= OnInnerKeepAlive;
            session.Notification -= OnInnerNotification;
            session.PublishError -= OnInnerPublishError;
            session.SessionGenerationChanged -= OnInnerSessionGenerationChanged;
            lock (m_acknowledgementEventLock)
            {
                if (ReferenceEquals(m_acknowledgementEventSession, session))
                {
                    m_acknowledgementEventSession = null;
                }
                if (ReferenceEquals(m_acknowledgementForwardingTarget, session))
                {
                    DetachAcknowledgementForwardingLocked();
                }
                UpdateAcknowledgementForwardingLocked();
            }
            session.SubscriptionsChanged -=
                OnInnerSubscriptionsChanged;
            session.SessionClosing -= OnInnerSessionClosing;
            session.SessionConfigurationChanged -=
                OnInnerSessionConfigurationChanged;
            session.RenewUserIdentity -=
                OnInnerRenewUserIdentity;
            session.ManagedChannel?.StateChanged
                    -= OnManagedChannelStateChanged;
        }

        private void OnInnerKeepAlive(ISession session, KeepAliveEventArgs e)
        {
            if (e.Status != null &&
                ServiceResult.IsBad(e.Status))
            {
                // When the channel manager is wired AND it already
                // reports transport/session recovery, or is restoring
                // subscriptions through its provisional Ready gate, it is
                // already handling the reconnect. Suppress the outer
                // state-machine churn — the manager will drive the
                // inner Session reactivation transparently via
                // OnReconnectAsync. The outer state machine only takes
                // over when the channel manager terminally faults the
                // channel.
                bool recovering = session is Session inner
                    ? inner.ChannelRecoveryInProgress ||
                        inner.ManagedChannel?.State is
                            ChannelState.TransportReconnecting or ChannelState.TransportConnectedSessionReactivating
                    : Volatile.Read(ref m_channelReconnectInProgress) > 0;
                if (recovering)
                {
                    long since = Volatile.Read(ref m_channelReconnectStartedAt);
                    m_logger.ManagedSessionKeepAliveFailureSuppressedWhile(
                        since == 0
                            ? TimeSpan.Zero
                            : m_timeProvider.GetElapsedTime(since));
                }
                else
                {
                    TriggerRecoveryReconnect();
                }
            }

            m_keepAlive?.Invoke(this, e);
        }

        private void OnManagedChannelStateChanged(
            IManagedTransportChannel channel,
            ChannelStateChange change)
        {
            if (!ReferenceEquals(m_session?.ManagedChannel, channel))
            {
                return;
            }
            RaiseChannelStateChanged(change);

            // Track whether the manager is in the middle of a
            // reconnect cycle. When entering reconnect, we want to
            // suppress OnInnerKeepAlive-triggered outer reconnects so
            // both layers don't race. When the manager terminally
            // faults the channel, surface that to the outer state
            // machine so the higher-level retry policy can take over.
            switch (change.NewState)
            {
                case ChannelState.TransportReconnecting:
                case ChannelState.TransportConnectedSessionReactivating:
                    if (Interlocked.Increment(ref m_channelReconnectInProgress) == 1)
                    {
                        Volatile.Write(ref m_channelReconnectStartedAt, m_timeProvider.GetTimestamp());
                    }
                    break;
                case ChannelState.Ready:
                    if (change.PreviousState == ChannelState.TransportConnectedSessionReactivating)
                    {
                        Interlocked.Increment(ref m_channelSessionReactivations);
                    }
                    Interlocked.Exchange(ref m_channelReconnectInProgress, 0);
                    if (m_session?.ChannelRecoveryInProgress != true)
                    {
                        Volatile.Write(ref m_channelReconnectStartedAt, 0);
                    }
                    break;
                case ChannelState.Faulted:
                    Interlocked.Exchange(ref m_channelReconnectInProgress, 0);
                    Volatile.Write(ref m_channelReconnectStartedAt, 0);
                    // Channel-mgr gave up. Surface to outer state
                    // machine so the IReconnectPolicy / failover path
                    // can run.
                    TriggerRecoveryReconnect(change);
                    break;
                case ChannelState.Closed:
                    Interlocked.Exchange(ref m_channelReconnectInProgress, 0);
                    Volatile.Write(ref m_channelReconnectStartedAt, 0);
                    // Channel-mgr closed. Surface to outer state
                    // machine so the IReconnectPolicy / failover path
                    // can run.
                    TriggerRecoveryReconnect();
                    break;
            }
        }

        /// <summary>
        /// Requests an outer reconnect for a channel fault or keep-alive failure
        /// and remembers how many channel reactivations had happened by then, so
        /// the reconnect can be skipped if the channel manager reactivates the
        /// session again before it runs.
        /// </summary>
        private void TriggerRecoveryReconnect(ChannelStateChange? change = null)
        {
            // Recorded before the request so the worker never reads an older mark.
            Interlocked.Exchange(
                ref m_reconnectTriggerMark,
                Interlocked.Read(ref m_channelSessionReactivations));
            if (!StateMachine.RequestReconnect(underlyingChannelState: change))
            {
                Interlocked.Exchange(ref m_reconnectTriggerMark, NoReconnectTrigger);
            }
        }

        /// <summary>
        /// Records a completed reconnect: the pending trigger is consumed and every
        /// explicit request made before the reconnect started is served.
        /// </summary>
        private void CompleteReconnect(long explicitRequests)
        {
            Interlocked.Exchange(ref m_reconnectTriggerMark, NoReconnectTrigger);
            if (explicitRequests > Interlocked.Read(ref m_explicitReconnectsServed))
            {
                // Only the state machine worker completes reconnects.
                Interlocked.Exchange(ref m_explicitReconnectsServed, explicitRequests);
            }
        }

        /// <summary>
        /// Whether the channel manager reactivated the session after the pending
        /// outer reconnect was requested and the channel is still ready, in which
        /// case another reconnect would only tear down the recovered channel.
        /// </summary>
        private bool ChannelReactivatedSinceReconnectTrigger(Session session)
        {
            long mark = Interlocked.Read(ref m_reconnectTriggerMark);
            return mark != NoReconnectTrigger &&
                Interlocked.Read(ref m_channelSessionReactivations) > mark &&
                !session.ChannelReactivationSkipped &&
                !session.ChannelRecoveryInProgress &&
                session.ManagedChannel?.State == ChannelState.Ready;
        }

        private void RaiseChannelStateChanged(ChannelStateChange change)
        {
            try
            {
                ChannelStateChanged?.Invoke(this, change);
            }
            catch (Exception ex)
            {
                m_logger.ManagedSessionChannelStateChangedHandlerThrewException(ex);
            }
        }

        private void OnInnerNotification(ISession session, NotificationEventArgs e)
        {
            m_notification?.Invoke(this, e);
        }

        private void OnInnerPublishError(ISession session, PublishErrorEventArgs e)
        {
            m_publishError?.Invoke(this, e);
        }

        private void OnInnerPublishSequenceNumbers(
            ISession session,
            PublishSequenceNumbersToAcknowledgeEventArgs e)
        {
            m_publishSequenceNumbersToAcknowledge?.Invoke(this, e);
        }

        /// <summary>
        /// Forwards the obsolete acknowledgement event from the bound session only while the
        /// application handles it, so that the session reports no deferral policy otherwise
        /// and the Publish path keeps its validation-only fast path.
        /// </summary>
        private void UpdateAcknowledgementForwardingLocked()
        {
            Session? desired = m_publishSequenceNumbersToAcknowledge != null
                ? m_acknowledgementEventSession
                : null;
            if (ReferenceEquals(desired, m_acknowledgementForwardingTarget))
            {
                return;
            }
            DetachAcknowledgementForwardingLocked();
            if (desired != null)
            {
#pragma warning disable CS0618 // Forwards the obsolete acknowledgement event until it is removed.
                desired.PublishSequenceNumbersToAcknowledge += OnInnerPublishSequenceNumbers;
#pragma warning restore CS0618
                m_acknowledgementForwardingTarget = desired;
            }
        }

        /// <summary>
        /// Stops forwarding the obsolete acknowledgement event.
        /// </summary>
        private void DetachAcknowledgementForwardingLocked()
        {
            if (m_acknowledgementForwardingTarget != null)
            {
#pragma warning disable CS0618 // Forwards the obsolete acknowledgement event until it is removed.
                m_acknowledgementForwardingTarget.PublishSequenceNumbersToAcknowledge -=
                    OnInnerPublishSequenceNumbers;
#pragma warning restore CS0618
                m_acknowledgementForwardingTarget = null;
            }
        }

        private void OnInnerSubscriptionsChanged(object? sender, EventArgs e)
        {
            m_subscriptionsChanged?.Invoke(this, e);
        }

        private void OnInnerSessionClosing(object? sender, EventArgs e)
        {
            m_sessionClosing?.Invoke(this, e);
        }

        private void OnInnerSessionConfigurationChanged(object? sender, EventArgs e)
        {
            m_sessionConfigurationChanged?.Invoke(this, e);
        }

        private IUserIdentity OnInnerRenewUserIdentity(
            ISession session,
            IUserIdentity identity)
        {
            return m_renewUserIdentity?.Invoke(this, identity) ?? identity;
        }

        private void OnStateChanged(object? sender, ConnectionStateChangedEventArgs e)
        {
            ConnectionStateChanged?.Invoke(this, e);
        }

        private void StartIdentityRefreshLoop()
        {
            if (m_identityProvider == null)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            Task task = RunIdentityRefreshLoopAsync(m_identityProvider, cts.Token);

            CancellationTokenSource? previousCts;
            lock (m_identityRefreshLock)
            {
                previousCts = m_identityRefreshCancellation;
                m_identityRefreshCancellation = cts;
                m_identityRefreshTask = task;
            }
            previousCts?.Cancel();
        }

        private async Task RunIdentityRefreshLoopAsync(
            IClientIdentityProvider provider,
            CancellationToken ct)
        {
            int retryAttempt = 0;
            TaskCompletionSource<object?>? attemptCompletion = null;
            long attemptVersion = 0;
            while (!ct.IsCancellationRequested)
            {
                attemptCompletion ??= BeginIdentityRefreshAttempt(out attemptVersion);

                TaskCompletionSource<object?> currentCompletion = attemptCompletion;
                long currentVersion = attemptVersion;
                TimeSpan delay = GetIdentityRefreshDelay(provider.ExpiresAt, retryAttempt == 0);
                try
                {
                    // Timers reject a due time above ~49.7 days; wait for a
                    // far-away expiry in chunks and re-evaluate after each.
                    while (delay > MaxTimerDueTime)
                    {
                        await DelayAsync(MaxTimerDueTime, ct).ConfigureAwait(false);
                        delay = GetIdentityRefreshDelay(provider.ExpiresAt, retryAttempt == 0);
                    }
                    await DelayAsync(delay, ct).ConfigureAwait(false);
                    await RefreshIdentityOnceAsync(provider, ct).ConfigureAwait(false);
                    retryAttempt = 0;
                    CompleteIdentityRefreshAttempt(currentCompletion, currentVersion);
                    attemptCompletion = null;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    currentCompletion.TrySetCanceled(ct);
                    break;
                }
                catch (Exception ex)
                {
                    retryAttempt++;
                    m_logger.ManagedSessionProactiveIdentityRefreshFailedRetrying(ex);
                    TimeSpan backoff = GetIdentityRefreshBackoff(retryAttempt);
                    Task backoffTask = DelayAsync(backoff, ct);
                    attemptCompletion = BeginIdentityRefreshAttempt(out attemptVersion);
                    CompleteIdentityRefreshAttempt(currentCompletion, currentVersion);
                    try
                    {
                        await backoffTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        attemptCompletion.TrySetCanceled(ct);
                        break;
                    }
                }
            }
        }

        private TaskCompletionSource<object?> BeginIdentityRefreshAttempt(out long version)
        {
            var completion = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (m_identityRefreshLock)
            {
                version = ++m_identityRefreshAttemptVersion;
                m_identityRefreshAttemptCompletion = completion;
            }
            return completion;
        }

        private void CompleteIdentityRefreshAttempt(
            TaskCompletionSource<object?> completion,
            long version)
        {
            lock (m_identityRefreshLock)
            {
                if (m_identityRefreshCompletedVersion < version)
                {
                    m_identityRefreshCompletedVersion = version;
                }
            }
            completion.TrySetResult(null);
        }

        private void MarkIdentityRefreshObserved(long version)
        {
            lock (m_identityRefreshLock)
            {
                if (m_identityRefreshObservedVersion < version)
                {
                    m_identityRefreshObservedVersion = version;
                }
            }
        }

        private async Task DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (delay == TimeSpan.Zero)
            {
                return;
            }

            var delayState = new DelayState();
            delayState.Timer = m_timeProvider.CreateTimer(
                static state => ((DelayState)state!).Complete(),
                delayState,
                delay,
                Timeout.InfiniteTimeSpan);
            delayState.Cancellation = ct.Register(
                static state => ((DelayState)state!).Cancel(),
                delayState);
            try
            {
                await delayState.Task.ConfigureAwait(false);
            }
            finally
            {
                delayState.Dispose();
            }
        }

        private TimeSpan GetIdentityRefreshDelay(DateTime expiresAt, bool allowInfinite)
        {
            if (expiresAt == DateTime.MaxValue)
            {
                return allowInfinite ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(5);
            }

            DateTimeOffset now = m_timeProvider.GetUtcNow();
            DateTimeOffset expires = expiresAt.Kind == DateTimeKind.Local
                ? new DateTimeOffset(expiresAt).ToUniversalTime()
                : new DateTimeOffset(DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc));
            TimeSpan delay = expires - now - IdentityRefreshSafetyMargin;
            if (delay <= TimeSpan.Zero)
            {
                return allowInfinite ? TimeSpan.FromSeconds(1) : TimeSpan.Zero;
            }
            return delay;
        }

        private static TimeSpan GetIdentityRefreshBackoff(int retryAttempt)
        {
            int cappedAttempt = Math.Min(retryAttempt, 5);
            double seconds = Math.Min(5 * Math.Pow(2, cappedAttempt - 1), 60);
            return TimeSpan.FromSeconds(seconds);
        }

        private async Task RefreshIdentityOnceAsync(
            IClientIdentityProvider provider,
            CancellationToken ct)
        {
            using (await m_serviceLock.WriterLockAsync(ct)
                .ConfigureAwait(false))
            {
                Session? session = m_session;
                if (session == null)
                {
                    return;
                }

                await session.UpdateIdentityAsync(provider, ct: ct).ConfigureAwait(false);
            }
        }

        private async Task StopIdentityRefreshLoopAsync()
        {
            CancellationTokenSource? cts;
            Task? task;
            lock (m_identityRefreshLock)
            {
                cts = m_identityRefreshCancellation;
                task = m_identityRefreshTask;
                m_identityRefreshCancellation = null;
                m_identityRefreshTask = null;
            }

            if (cts == null)
            {
                return;
            }

            try
            {
                cts.Cancel();
                if (task != null)
                {
                    await task.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        /// <summary>
        /// Returns the security policy registry the session factory was
        /// composed with, so a policy the application contributed through
        /// <c>AddSecurityPolicy</c> also reaches the sessions this managed
        /// session creates and re-creates.
        /// </summary>
        private static ISecurityPolicyRegistry? ResolveSecurityPolicies(
            ISessionFactory sessionFactory)
        {
            return (sessionFactory as ISecurityPolicyRegistryProvider)?.SecurityPolicyRegistry;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Starts asynchronous teardown without blocking the caller. Use <see cref="DisposeAsync"/>
        /// to wait until background work and owned transport resources have been released.
        /// </remarks>
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases managed and unmanaged resources.
        /// </summary>
        /// <param name="disposing">True if called from
        /// <see cref="Dispose()"/>.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing)
            {
                return;
            }

            _ = ObserveDisposalAsync(DisposeAsync().AsTask());
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            await DisposeCoreAsync(retainServerSession: false).ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        private async ValueTask DisposeCoreAsync(bool retainServerSession)
        {
            TaskCompletionSource<bool>? existing = Volatile.Read(ref m_disposalCompletion);
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            existing ??= Interlocked.CompareExchange(ref m_disposalCompletion, completion, null);
            if (existing != null)
            {
                await existing.Task.ConfigureAwait(false);
                if (retainServerSession && Volatile.Read(ref m_serverSessionFate) != kServerSessionRetained)
                {
                    // The disposal that won already closed (or is closing) the server session.
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState,
                        "The session was already disposed without retaining its server session.");
                }
                return;
            }

            // Retention and a close the worker already committed exclude each other.
            bool retentionLost = retainServerSession && Interlocked.CompareExchange(
                ref m_serverSessionFate, kServerSessionRetained, kServerSessionOpen) == kServerSessionClosing;
            await ReleaseResourcesAsync(completion, retainServerSession && !retentionLost).ConfigureAwait(false);
            if (retentionLost)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState,
                    "The session was already closing; its server session was not retained.");
            }
        }

        /// <summary>
        /// Stops all work of this session and releases its resources, once, for the disposal
        /// that claimed <paramref name="completion"/>.
        /// </summary>
        /// <param name="completion">The claimed disposal completion, set when done.</param>
        /// <param name="retain">Whether the server session is retained for another owner. Then
        /// no CloseSession is sent for it.</param>
        private async Task ReleaseResourcesAsync(TaskCompletionSource<bool> completion, bool retain)
        {
            try
            {
                Interlocked.Exchange(ref m_disposed, 1);

                // A notification may initiate disposal while the worker owns the inner session.
                m_session?.NoteCloseFromBackgroundWork();

                Session? retained = retain ? m_session : null;
                try
                {
                    // Stop all teardown paths from reaching the retained server session.
                    retained?.AbandonServerSession();

                    await StopIdentityRefreshLoopAsync().ConfigureAwait(false);
                    UnsubscribeCertificateChanges();
                    await StopRevalidationLoopAsync().ConfigureAwait(false);

                    // Drain scheduled certificate work before releasing the inner session it uses.
                    await m_backgroundWork.DisposeAsync().ConfigureAwait(false);
                    await DisposeStreamingAsync().ConfigureAwait(false);
                    await StateMachine.DisposeAsync().ConfigureAwait(false);

                    Session? session = m_session;
                    SetBindingSession(null);

                    if (session != null)
                    {
                        // A session the worker bound after the retention is not the retained
                        // server session; disposing it closes it normally.
                        UnwireSessionEvents(session);
                        try
                        {
                            await session.DisposeAsync().ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            m_logger.ManagedSessionDisposeCloseFailed(ex);
                        }
                    }

                    // Dispose the lock only after every task that could still hold it has stopped.
                    m_serviceLock.Dispose();
                }
                finally
                {
                    try
                    {
                        if (m_ownedChannelManager != null)
                        {
                            await m_ownedChannelManager.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        m_ownedTransportResources?.Dispose();
                    }
                }
                completion.TrySetResult(true);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }

            await completion.Task.ConfigureAwait(false);
        }

        private async Task ObserveDisposalAsync(Task disposal)
        {
            try
            {
                await disposal.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m_logger.ManagedSessionDisposalFailed(ex);
            }
        }

        /// <summary>
        /// Hands the channel manager and transport resources to this session, which disposes
        /// them with itself.
        /// </summary>
        /// <param name="manager">The channel manager the session owns, if any.</param>
        /// <param name="resources">Further transport resources the session owns, if any.</param>
        internal void OwnTransportResources(ClientChannelManager? manager, IDisposable? resources)
        {
            m_ownedChannelManager = manager;
            m_ownedTransportResources = resources;
        }

        /// <summary>
        /// Disposes this session like <see cref="DisposeAsync"/> but leaves the
        /// server session (and its subscriptions) alive: the keep-alive, the
        /// connection state machine and the reconnect machinery are stopped and
        /// the channel is released, but no CloseSession is sent. Used by a demoted
        /// client replica whose server session is taken over by the new leader
        /// through token reuse.
        /// </summary>
        /// <exception cref="ServiceResultException">A disposal that does not
        /// retain the server session already started.</exception>
        internal ValueTask AbandonServerSessionAsync()
        {
            return DisposeCoreAsync(retainServerSession: true);
        }

        private sealed class DelayState : IDisposable
        {
            public Task Task => m_completion.Task;

            public ITimer? Timer { get; set; }

            public CancellationTokenRegistration Cancellation { get; set; }

            public void Complete()
            {
                m_completion.TrySetResult(null);
            }

            public void Cancel()
            {
                m_completion.TrySetCanceled();
            }

            public void Dispose()
            {
                Cancellation.Dispose();
                Timer?.Dispose();
            }

            private readonly TaskCompletionSource<object?> m_completion = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private KeepAliveEventHandler? m_keepAlive;
        private NotificationEventHandler? m_notification;
        private PublishErrorEventHandler? m_publishError;
        private PublishSequenceNumbersToAcknowledgeEventHandler? m_publishSequenceNumbersToAcknowledge;

        /// <summary>
        /// Guards the forwarding of the obsolete acknowledgement event.
        /// </summary>
        private readonly Lock m_acknowledgementEventLock = new();

        /// <summary>
        /// The bound session whose acknowledgement event is forwarded while the application
        /// handles it. Guarded by <see cref="m_acknowledgementEventLock"/>.
        /// </summary>
        private Session? m_acknowledgementEventSession;

        /// <summary>
        /// The session the forwarder is attached to. Guarded by
        /// <see cref="m_acknowledgementEventLock"/>.
        /// </summary>
        private Session? m_acknowledgementForwardingTarget;
        private EventHandler? m_subscriptionsChanged;
        private EventHandler? m_sessionClosing;
        private EventHandler? m_sessionConfigurationChanged;
        private RenewUserIdentityEventHandler? m_renewUserIdentity;
        private volatile Session? m_session;
        private ClientChannelManager? m_ownedChannelManager;
        private TaskCompletionSource<bool>? m_disposalCompletion;
        private int m_serverSessionFate;
        private IDisposable? m_ownedTransportResources;
        private readonly AsyncReaderWriterLock m_serviceLock = new();
        private readonly ApplicationConfiguration m_configuration;
        private readonly ConfiguredEndpoint m_configuredEndpoint;
        private readonly string? m_configuredRedundancyPeerUri;
        private readonly bool m_requireRedundancyPeerIdentity;
        private volatile ConfiguredEndpoint m_publicationTarget;
        private readonly ConditionalWeakTable<ConfiguredEndpoint, ConfiguredEndpoint> m_acceptedTargets = new();
        private readonly IReconnectPolicy m_reconnectPolicy;
        private readonly IServerRedundancyHandler? m_redundancyHandler;
        private static readonly TimeSpan IdentityRefreshSafetyMargin = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan MaxTimerDueTime = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        private const int MinRecoveryDrainTimeoutMs = 1000;

        private readonly ILogger m_logger;

        /// <summary>
        /// The eager identity used to connect. Replaced by an explicit
        /// <see cref="UpdateSessionAsync(IUserIdentity, ArrayOf{string}, CancellationToken)"/>
        /// on a provider-backed session, which drops the provider.
        /// </summary>
        private IUserIdentity? m_identity;

        /// <summary>
        /// The provider that materializes user identities. Replaced by
        /// <see cref="UpdateIdentityAsync(IClientIdentityProvider, CancellationToken)"/>
        /// so the refresh loop follows the identity that is actually active,
        /// and cleared by an explicit identity update.
        /// </summary>
        private volatile IClientIdentityProvider? m_identityProvider;
        private readonly TimeProvider m_timeProvider;
        private readonly TimeSpan m_maxTotalReconnectTime;
        private readonly ArrayOf<string> m_preferredLocales;
        private readonly string m_sessionName;
        private readonly uint m_sessionTimeout;
        private readonly bool m_checkDomain;
        private readonly bool m_transferSubscriptionsOnRecreate;
        private readonly bool m_poolNotifications;
        private bool m_deferNotificationDecoding = true;
        private bool m_enableTokenReuseFailover;
        private readonly NetworkRedundancyEndpointSelector? m_networkEndpointSelector;
        private readonly IClientChannelManager? m_channelManager;
        private ReverseConnectManager? m_reverseConnectManager;
        private IReverseConnectionSource? m_reverseConnectionSource;

        /// <summary>
        /// The ServerUri of the Server the session was first connected to,
        /// which keeps the reverse connection source or manager of that connect.
        /// </summary>
        private string? m_initialServerUri;
        private ConfiguredEndpoint? m_initialServerEndpoint;
        private readonly IReverseConnectionAvailability? m_memberConnections;

        /// <summary>
        /// A caller supplied reverse connection. A waiting connection can only
        /// be used once, so it is consumed by the first connect attempt and
        /// later recovery requires the reverse-connect manager or the reverse
        /// connection source to supply a fresh connection. An outbound fallback
        /// is never permitted.
        /// </summary>
        private ITransportWaitingConnection? m_initialConnection;
        private bool m_reverseConnectRequired;

        /// <summary>
        /// Overrides <see cref="ConfiguredEndpoint.UpdateBeforeConnect"/> when
        /// the caller passed the flag explicitly to the factory.
        /// </summary>
        private bool? m_updateBeforeConnect;
        private readonly IClientConnectGate? m_connectGate;
        private ISubscriptionEngineFactory? m_engineFactory;
        private ISecurityPolicyRegistry? m_securityPolicies;
        private int m_channelReconnectInProgress;
        private TimeSpan? m_channelReconnectTimeout;

        /// <summary>
        /// Timestamp of the transition into the suppression window, so a keep-alive
        /// suppressed by a stuck reconnect reports how long it has been suppressed.
        /// </summary>
        private long m_channelReconnectStartedAt;

        /// <summary>
        /// Counts channel-manager reconnect cycles that reactivated this session
        /// (a Ready transition out of
        /// <see cref="ChannelState.TransportConnectedSessionReactivating"/>).
        /// </summary>
        private long m_channelSessionReactivations;

        /// <summary>
        /// <see cref="m_channelSessionReactivations"/> when a channel fault or a
        /// keep-alive failure last requested an outer reconnect, or
        /// <see cref="NoReconnectTrigger"/> when none is recorded.
        /// </summary>
        private long m_reconnectTriggerMark = NoReconnectTrigger;
        private const long NoReconnectTrigger = -1;

        /// <summary>
        /// Explicit <see cref="ReconnectAsync(ITransportWaitingConnection?, ITransportChannel?, CancellationToken)"/>
        /// requests, and how many of them a completed reconnect has served. While a
        /// request is outstanding the outer reconnect is never skipped, whatever
        /// automatic triggers happen meanwhile.
        /// </summary>
        private long m_explicitReconnectRequests;
        private long m_explicitReconnectsServed;
        private ServerRedundancyInfo? m_redundancyInfo;
        private readonly ConcurrentDictionary<Uri, bool> m_failedFailoverTargets = new();
        private Task<ServerRedundancyInfo>? m_redundancyRefreshTask;
        private Task<ServerRedundancyInfo>? m_redundancyEndpointRefreshTask;
        private readonly TimeSpan m_redundancyRefreshTimeout;
        private readonly TimeSpan m_peerProbeTimeout;
        private readonly bool m_probeMemberServiceLevel;
        private readonly Lock m_identityRefreshLock = new();
#pragma warning disable CA2213
        // Owned and disposed by StopIdentityRefreshLoopAsync.
        // TODO: move ManagedSession to async-only disposal.
        private CancellationTokenSource? m_identityRefreshCancellation;
#pragma warning restore CA2213
        private readonly BackgroundTaskScope m_backgroundWork =
            new(nameof(ManagedSession), AmbientMessageContext.Telemetry);
        private Task? m_identityRefreshTask;
        private TaskCompletionSource<object?>? m_identityRefreshAttemptCompletion;
        private long m_identityRefreshAttemptVersion;
        private long m_identityRefreshCompletedVersion;
        private long m_identityRefreshObservedVersion;
        private int m_closeTimeout;
        private bool m_closeChannel = true;
        private StatusCode m_closeResult = StatusCodes.Good;
        private int m_disposed;
    }

    /// <summary>
    /// Source-generated log messages for <see cref="ManagedSession"/>.
    /// </summary>
    internal static partial class ManagedSessionLog
    {
        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 9, Level = LogLevel.Information,
            Message = "ManagedSession: Connecting to {Endpoint}.")]
        public static partial void ManagedSessionConnectingEndpoint(
            this ILogger logger,
            [NetworkAddress] Uri? endpoint);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 10, Level = LogLevel.Information,
            Message = "ManagedSession: Connected, SessionId={SessionId}.")]
        public static partial void ManagedSessionConnectedSessionIdSessionId(this ILogger logger, NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 11, Level = LogLevel.Error,
            Message = "ManagedSession: Connect failed.")]
        public static partial void ManagedSessionConnectFailed(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 12, Level = LogLevel.Information,
            Message = "ManagedSession: Reconnecting.")]
        public static partial void ManagedSessionReconnecting(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 13, Level = LogLevel.Information,
            Message = "ManagedSession: managed channel is faulted; recreating session in place.")]
        public static partial void ManagedSessionManagedChannelFaultedRecreatingSession(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 14, Level = LogLevel.Information,
            Message = "ManagedSession: managed channel is faulted; recreating session on alternate endpoint.")]
        public static partial void ManagedSessionManagedChannelFaultedRecreatingSession2(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 15, Level = LogLevel.Information,
            Message = "ManagedSession: reconnect rejected with {Status}; recreating session in place.")]
        public static partial void ManagedSessionReconnectRejectedStatusRecreatingSession(
            this ILogger logger,
            Exception? exception,
            StatusCode status);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 16, Level = LogLevel.Information,
            Message = "ManagedSession: Reconnected.")]
        public static partial void ManagedSessionReconnected(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 17, Level = LogLevel.Warning,
            Message = "ManagedSession: Reconnect attempt failed.")]
        public static partial void ManagedSessionReconnectAttemptFailed(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 18, Level = LogLevel.Information,
            Message = "ManagedSession: Failing over to {Endpoint}.")]
        public static partial void ManagedSessionFailingOverEndpoint(
            this ILogger logger,
            [NetworkAddress] Uri? endpoint);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 19, Level = LogLevel.Information,
            Message = "ManagedSession: Failover complete.")]
        public static partial void ManagedSessionFailoverComplete(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 20, Level = LogLevel.Error,
            Message = "ManagedSession: Failover failed.")]
        public static partial void ManagedSessionFailoverFailed(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 21, Level = LogLevel.Debug,
            Message = "ManagedSession: Session close failed.")]
        public static partial void ManagedSessionSessionCloseFailed(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 22, Level = LogLevel.Information,
            Message = "ManagedSession: keep-alive failure suppressed for {Elapsed} while channel manager" +
                " reconnect is in progress.")]
        public static partial void ManagedSessionKeepAliveFailureSuppressedWhile(
            this ILogger logger,
            TimeSpan elapsed);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 23, Level = LogLevel.Error,
            Message = "ManagedSession: ChannelStateChanged handler threw an exception.")]
        public static partial void ManagedSessionChannelStateChangedHandlerThrewException(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 24, Level = LogLevel.Warning,
            Message = "ManagedSession: proactive identity refresh failed; retrying.")]
        public static partial void ManagedSessionProactiveIdentityRefreshFailedRetrying(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 25, Level = LogLevel.Debug,
            Message = "ManagedSession: Dispose close failed.")]
        public static partial void ManagedSessionDisposeCloseFailed(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 26, Level = LogLevel.Error,
            Message = "ManagedSession: Disposal after initial connection failure failed.")]
        public static partial void ManagedSessionDisposalAfterConnectionFailureFailed(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 27, Level = LogLevel.Warning,
            Message = "ManagedSession: Redundancy refresh failed; retaining the previous snapshot.")]
        public static partial void ManagedSessionRedundancyDiscoveryFailed(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 28, Level = LogLevel.Information,
            Message = "ManagedSession: The endpoint advertises no user token policies yet; " +
                      "connecting with the configured identity until discovery succeeds.")]
        public static partial void ManagedSessionIdentityProviderDeferredUntilDiscovery(
            this ILogger logger);

        /// <summary>
        /// Writes the log event: <c>ManagedSession: Asynchronous teardown initiated by Dispose failed.</c>.
        /// </summary>
        /// <param name="logger">The logger receiving this event.</param>
        /// <param name="exception">The exception attached to the event.</param>
        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 29, Level = LogLevel.Error,
            Message = "ManagedSession: Asynchronous teardown initiated by Dispose failed.")]
        public static partial void ManagedSessionDisposalFailed(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 30, Level = LogLevel.Information,
            Message = "ManagedSession: Reconnect skipped; the channel manager already reactivated the session.")]
        public static partial void ManagedSessionReconnectSkippedChannelRecovered(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 31, Level = LogLevel.Warning,
            Message = "ManagedSession: The endpoint {EndpointUrl} changed since this session used it and the " +
                      "change was not accepted; using the endpoint this session accepted.")]
        public static partial void ManagedSessionPublishedEndpointNotAccepted(
            this ILogger logger,
            Exception? exception,
            [NetworkAddress] Uri? endpointUrl);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 32, Level = LogLevel.Information,
            Message = "ManagedSession: Switching to redundant Server {Endpoint} with ServiceLevel {ServiceLevel}; " +
                      "the Server in use reports ServiceLevel {CurrentServiceLevel}.")]
        public static partial void ManagedSessionSelectingRedundantServer(
            this ILogger logger,
            [NetworkAddress] Uri? endpoint,
            byte serviceLevel,
            byte currentServiceLevel);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 33, Level = LogLevel.Warning,
            Message = "ManagedSession: Reading the ServiceLevel of redundant Server {Endpoint} failed.")]
        public static partial void ManagedSessionMemberServiceLevelProbeFailed(
            this ILogger logger,
            Exception? exception,
            [NetworkAddress] Uri? endpoint);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 34, Level = LogLevel.Information,
            Message = "ManagedSession: The Server in use reports ServiceLevel {ServiceLevel}; failing over: {Reason}")]
        public static partial void ManagedSessionServiceLevelFailover(
            this ILogger logger,
            byte serviceLevel,
            string reason);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 35, Level = LogLevel.Warning,
            Message = "ManagedSession: ServiceLevel monitoring could not complete a failover.")]
        public static partial void ManagedSessionServiceLevelMonitoringFailed(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 36, Level = LogLevel.Debug,
            Message = "ManagedSession: Closing an unused reverse connection from {EndpointUrl}.")]
        public static partial void ManagedSessionUnusedReverseConnectionClosed(
            this ILogger logger,
            [NetworkAddress] Uri? endpointUrl);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 37, Level = LogLevel.Warning,
            Message = "ManagedSession: The server session could not be taken over; a new server session " +
                "is created and {Count} subscription(s) are recreated. Session continuity was lost.")]
        public static partial void ManagedSessionTakeoverContinuityLost(
            this ILogger logger,
            Exception exception,
            int count);

        [LoggerMessage(EventId = ClientEventIds.ManagedSession + 38, Level = LogLevel.Warning,
            Message = "ManagedSession: ConditionRefresh failed after failover for subscription {SubscriptionId}.")]
        public static partial void ManagedSessionConditionRefreshFailed(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId);
    }
}
