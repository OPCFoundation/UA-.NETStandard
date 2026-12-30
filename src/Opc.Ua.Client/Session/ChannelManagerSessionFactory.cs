// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Session factory that creates raw <see cref="Session"/> instances whose
    /// transport channels are acquired from an <see cref="IClientChannelManager"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is one of the built-in <see cref="ISessionFactory"/> options:
    /// <see cref="DefaultSessionFactory"/> creates a raw <see cref="Session"/>
    /// without managed reconnect, <see cref="ManagedSessionFactory"/> creates a
    /// <see cref="ManagedSession"/> with the built-in reconnect state machine,
    /// and <see cref="ChannelManagerSessionFactory"/> creates a raw
    /// <see cref="Session"/> that acquires its transport from a shared
    /// <see cref="IClientChannelManager"/>.
    /// </para>
    /// <para>
    /// Use this factory when multiple sessions or session-based clients should
    /// share compatible channels and have transport reconnect coordinated
    /// centrally by the channel manager, while retaining the raw
    /// <see cref="Session"/> programming model.
    /// </para>
    /// </remarks>
    public sealed class ChannelManagerSessionFactory : ISessionFactory, ISecurityPolicyRegistryProvider
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ChannelManagerSessionFactory"/> class.
        /// </summary>
        /// <param name="manager">The client channel manager that owns shared channels.</param>
        /// <param name="telemetry">The telemetry context.</param>
        /// <param name="returnDiagnostics">Diagnostics flags applied to created sessions.</param>
        /// <param name="timeProvider">Optional time provider forwarded to created sessions.</param>
        /// <param name="engineFactory">Optional subscription engine factory.</param>
        /// <param name="securityPolicies">
        /// Optional security policy registry forwarded to created sessions. When
        /// <see langword="null"/>, <see cref="SecurityPolicies.Default"/> is used.
        /// </param>
        public ChannelManagerSessionFactory(
            IClientChannelManager manager,
            ITelemetryContext telemetry,
            DiagnosticsMasks returnDiagnostics = DiagnosticsMasks.None,
            TimeProvider? timeProvider = null,
            ISubscriptionEngineFactory? engineFactory = null,
            ISecurityPolicyRegistry? securityPolicies = null)
        {
            m_manager = manager ?? throw new ArgumentNullException(nameof(manager));
            Telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
            m_timeProvider = timeProvider;
            SubscriptionEngineFactory = engineFactory;
            SecurityPolicyRegistry = securityPolicies;
            m_innerFactory = new DefaultSessionFactory(telemetry)
            {
                TimeProvider = timeProvider,
                SubscriptionEngineFactory = engineFactory,
                SecurityPolicyRegistry = securityPolicies
            };
            ReturnDiagnostics = returnDiagnostics;
        }

        /// <inheritdoc/>
        public ITelemetryContext Telemetry { get; }

        /// <summary>
        /// Gets the optional delivery policy for this factory's sessions, not the shared channel.
        /// </summary>
        public ClientComplexTypeOptions? ComplexTypes { get; init; }

        /// <summary>
        /// Whether a certificate without the host name of the endpoint is always refused if the
        /// domain is checked. Otherwise the CertificateManager can accept it, and nothing is
        /// checked if the configuration has none.
        /// </summary>
        internal bool RequiresHostNameCheck { get; init; }

        /// <summary>
        /// The security policy registry forwarded to created sessions, or
        /// <see langword="null"/> when <see cref="SecurityPolicies.Default"/>
        /// is used.
        /// </summary>
        public ISecurityPolicyRegistry? SecurityPolicyRegistry { get; }

        /// <inheritdoc/>
        public ISubscriptionEngineFactory? SubscriptionEngineFactory { get; }

        /// <inheritdoc/>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="engineFactory"/> is <see langword="null"/>.
        /// </exception>
        public ISessionFactory WithSubscriptionEngine(
            ISubscriptionEngineFactory engineFactory,
            TimeProvider? timeProvider = null)
        {
            return new ChannelManagerSessionFactory(
                m_manager,
                Telemetry,
                ReturnDiagnostics,
                timeProvider ?? m_timeProvider,
                engineFactory ?? throw new ArgumentNullException(nameof(engineFactory)),
                SecurityPolicyRegistry)
            {
                ComplexTypes = ComplexTypes,
                RequiresHostNameCheck = RequiresHostNameCheck
            };
        }

        /// <inheritdoc/>
        public DiagnosticsMasks ReturnDiagnostics
        {
            get => m_innerFactory.ReturnDiagnostics;
            set => m_innerFactory.ReturnDiagnostics = value;
        }

        /// <inheritdoc/>
        public ISession Create(
            ITransportChannel channel,
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            Certificate? clientCertificate = null,
            CertificateCollection? clientCertificateChain = null,
            ArrayOf<EndpointDescription> availableEndpoints = default,
            ArrayOf<string> discoveryProfileUris = default)
        {
            ClientComplexTypeOptions? policy = ComplexTypes?.ForChannel(channel);
            var session = (Session)m_innerFactory.Create(
                channel,
                configuration,
                endpoint,
                clientCertificate,
                clientCertificateChain,
                availableEndpoints.IsEmpty ? endpoint.DiscoveryEndpoints : availableEndpoints,
                discoveryProfileUris);
            session.ConfigureComplexTypes(policy);
            return session;
        }

        /// <inheritdoc/>
        public Task<ISession> CreateAsync(
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity? identity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            return CreateAsync(
                configuration,
                endpoint,
                updateBeforeConnect,
                checkDomain: false,
                sessionName,
                sessionTimeout,
                identity,
                preferredLocales,
                ct);
        }

        /// <inheritdoc/>
        public Task<ISession> CreateAsync(
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity? identity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            return CreateCoreAsync(
                configuration,
                connection: null,
                endpoint,
                updateBeforeConnect,
                checkDomain,
                sessionName,
                sessionTimeout,
                identity,
                preferredLocales,
                ct);
        }

        /// <inheritdoc/>
        public Task<ISession> CreateAsync(
            ApplicationConfiguration configuration,
            ITransportWaitingConnection connection,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity? identity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            return CreateCoreAsync(
                configuration,
                connection,
                endpoint,
                updateBeforeConnect,
                checkDomain,
                sessionName,
                sessionTimeout,
                identity,
                preferredLocales,
                ct);
        }

        /// <inheritdoc/>
        public async Task<ISession> CreateAsync(
            ApplicationConfiguration configuration,
            ReverseConnectManager reverseConnectManager,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity? userIdentity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            ComplexTypes?.Validate();
            if (reverseConnectManager == null)
            {
                return await CreateAsync(
                    configuration,
                    endpoint,
                    updateBeforeConnect,
                    checkDomain,
                    sessionName,
                    sessionTimeout,
                    userIdentity,
                    preferredLocales,
                    ct).ConfigureAwait(false);
            }

            ITransportWaitingConnection? connection;
            do
            {
                connection = await reverseConnectManager.WaitForConnectionAsync(
                    endpoint.EndpointUrl!,
                    endpoint.ReverseConnect?.ServerUri,
                    ct).ConfigureAwait(false);

                if (updateBeforeConnect)
                {
                    await endpoint.UpdateFromServerAsync(
                        endpoint.EndpointUrl!,
                        connection,
                        endpoint.Description.SecurityMode,
                        endpoint.Description.SecurityPolicyUri!,
                        Telemetry,
                        ct).ConfigureAwait(false);
                    updateBeforeConnect = false;
                    connection = null;
                }
            } while (connection == null);

            return await CreateAsync(
                configuration,
                connection,
                endpoint,
                updateBeforeConnect: false,
                checkDomain,
                sessionName,
                sessionTimeout,
                userIdentity,
                preferredLocales,
                ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task<ITransportChannel> CreateChannelAsync(
            ApplicationConfiguration configuration,
            ITransportWaitingConnection? connection,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            CancellationToken ct = default)
        {
            await PrepareEndpointAndManagerAsync(
                configuration,
                connection,
                endpoint,
                updateBeforeConnect,
                checkDomain,
                ct).ConfigureAwait(false);

            return await m_manager.GetAsync(
                endpoint,
                _ => new ChannelOnlyReconnectParticipant(endpoint),
                connection,
                ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public Task<ISession> RecreateAsync(ISession sessionTemplate, CancellationToken ct = default)
        {
            return m_innerFactory.RecreateAsync(sessionTemplate, ct);
        }

        /// <inheritdoc/>
        public Task<ISession> RecreateAsync(
            ISession sessionTemplate,
            ITransportWaitingConnection connection,
            CancellationToken ct = default)
        {
            return m_innerFactory.RecreateAsync(sessionTemplate, connection, ct);
        }

        /// <inheritdoc/>
        public Task<ISession> RecreateAsync(
            ISession sessionTemplate,
            ITransportChannel transportChannel,
            CancellationToken ct = default)
        {
            return m_innerFactory.RecreateAsync(sessionTemplate, transportChannel, ct);
        }

        /// <summary>
        /// Creates a session on a shared managed channel and lets <paramref name="activate"/> bind it to a
        /// server session instead of opening a new one. Used to take over a saved server session.
        /// </summary>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="connection">An optional reverse connection for the channel.</param>
        /// <param name="endpoint">The endpoint of the server session.</param>
        /// <param name="checkDomain">Whether the server certificate domain is checked.</param>
        /// <param name="activate">Binds the created session to its server session. When it fails it must
        /// leave the session in a state whose disposal does not close the server session.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The activated session.</returns>
        internal async Task<Session> CreateActivatedAsync(
            ApplicationConfiguration configuration,
            ITransportWaitingConnection? connection,
            ConfiguredEndpoint endpoint,
            bool checkDomain,
            Func<Session, CancellationToken, Task> activate,
            CancellationToken ct)
        {
            return (Session)await CreateSessionAsync(
                configuration,
                connection,
                endpoint,
                updateBeforeConnect: false,
                checkDomain,
                activate,
                ct).ConfigureAwait(false);
        }

        private Task<ISession> CreateCoreAsync(
            ApplicationConfiguration configuration,
            ITransportWaitingConnection? connection,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity? identity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct)
        {
            return CreateSessionAsync(
                configuration,
                connection,
                endpoint,
                updateBeforeConnect,
                checkDomain,
                async (session, token) =>
                {
                    UserIdentity? tempIdentity = identity == null ? new UserIdentity() : null;
                    await session.OpenAsync(
                        sessionName,
                        sessionTimeout,
                        identity ?? tempIdentity!,
                        preferredLocales,
                        checkDomain,
                        token).ConfigureAwait(false);
                },
                ct);
        }

        private async Task<ISession> CreateSessionAsync(
            ApplicationConfiguration configuration,
            ITransportWaitingConnection? connection,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            Func<Session, CancellationToken, Task> open,
            CancellationToken ct)
        {
            ComplexTypes?.Validate();
            await PrepareEndpointAndManagerAsync(
                configuration,
                connection,
                endpoint,
                updateBeforeConnect,
                checkDomain,
                ct).ConfigureAwait(false);

            Session? session = null;
            IManagedTransportChannel? managedChannel = null;
            try
            {
                managedChannel = await m_manager.GetAsync(
                    endpoint,
                    channel =>
                    {
                        session = new Session(
                            ComplexTypes,
                            channel,
                            configuration,
                            endpoint,
                            engineFactory: SubscriptionEngineFactory,
                            timeProvider: m_timeProvider,
                            securityPolicies: SecurityPolicyRegistry);
                        session.BindManagedChannel(m_manager, channel);
                        return session;
                    },
                    connection,
                    ct).ConfigureAwait(false);

                Session activeSession = session
                    ?? throw new InvalidOperationException("Participant factory did not create a session.");
                activeSession.ReturnDiagnostics = ReturnDiagnostics;
                await open(activeSession, ct).ConfigureAwait(false);
                return activeSession;
            }
            catch
            {
                if (session != null)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    managedChannel?.Dispose();
                }
                throw;
            }
        }

        /// <summary>
        /// Refreshes endpoint metadata, validates its domain, and installs the active client certificate in the
        /// manager.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <c>null</c>.</exception>
        private async Task<ServiceMessageContext> PrepareEndpointAndManagerAsync(
            ApplicationConfiguration configuration,
            ITransportWaitingConnection? connection,
            ConfiguredEndpoint endpoint,
            bool updateBeforeConnect,
            bool checkDomain,
            CancellationToken ct)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            endpoint.UpdateBeforeConnect = updateBeforeConnect;
            endpoint.Configuration ??= EndpointConfiguration.Create(configuration);
            ServiceMessageContext messageContext = configuration.CreateMessageContext();

            if (updateBeforeConnect && connection == null)
            {
                await endpoint
                    .UpdateFromServerAsync(configuration, messageContext.Telemetry, ct)
                    .ConfigureAwait(false);
            }

            // when the host name check is disabled a mismatch is reported instead of
            // failing (Part 4 §6.1.3).
            if (endpoint.Description.ServerCertificate.Length > 0)
            {
                using var certificate = Certificate.FromRawData(endpoint.Description.ServerCertificate);
                configuration.CertificateManager.CheckServerDomain(
                    certificate,
                    endpoint,
                    checkDomain,
                    messageContext.Telemetry.CreateLogger<ChannelManagerSessionFactory>());
                if (checkDomain && RequiresHostNameCheck)
                {
                    CertificateValidationExtensions.CheckHostName(certificate, endpoint);
                }
            }

            MessageSecurityRules.ThrowIfMismatch(
                endpoint.Description.SecurityMode,
                endpoint.Description.SecurityPolicyUri);
            string securityPolicyUri = endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None;
            if (securityPolicyUri != SecurityPolicies.None)
            {
                using CertificateEntry clientEntry = await Session.LoadInstanceCertificateEntryAsync(
                    configuration,
                    securityPolicyUri,
                    messageContext.Telemetry,
                    useCertificateRegistry: true,
                    ct).ConfigureAwait(false);
#pragma warning disable CA2000 // ownership of the chain transfers to the channel manager, which disposes it
                m_manager.UpdateClientCertificate(
                    clientEntry.Certificate.AddRef(),
                    configuration.SecurityConfiguration.SendCertificateChain
                        ? Session.BuildTransportChain(clientEntry)
                        : null);
#pragma warning restore CA2000
            }

            return messageContext;
        }

        private sealed class ChannelOnlyReconnectParticipant : IReconnectParticipant
        {
            /// <summary>
            /// Creates the temporary participant used until a session acquires the channel.
            /// </summary>
            public ChannelOnlyReconnectParticipant(ConfiguredEndpoint endpoint)
            {
                Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
                Id = nameof(ChannelManagerSessionFactory) + "-" + Guid.NewGuid().ToString("N");
            }

            /// <inheritdoc/>
            public string Id { get; }

            /// <inheritdoc/>
            public ConfiguredEndpoint Endpoint { get; }

            /// <inheritdoc/>
            public IRetryBudget? CreateReconnectBudget(TimeProvider timeProvider)
            {
                return null;
            }

            /// <inheritdoc/>
            public ValueTask<ParticipantReconnectResult> OnReconnectAsync(
                IManagedTransportChannel channel,
                int reconnectAttempt,
                CancellationToken ct)
            {
                return new ValueTask<ParticipantReconnectResult>(ParticipantReconnectResult.Reactivated);
            }
        }

        private readonly IClientChannelManager m_manager;
        private readonly DefaultSessionFactory m_innerFactory;
        private readonly TimeProvider? m_timeProvider;
    }
}
