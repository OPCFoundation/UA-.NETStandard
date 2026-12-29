// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Identity;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Manages a session with a server.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Many properties on <see cref="ConfiguredEndpoint"/> (e.g. <c>EndpointUrl</c>,
    /// <c>Configuration</c>) and <see cref="EndpointDescription"/> (<c>SecurityPolicyUri</c>)
    /// are annotated nullable on the schema-generated DTOs but are required at runtime once
    /// a session has been created. The same applies to <see cref="ApplicationConfiguration"/>
    /// members such as <c>ClientConfiguration</c>, <c>CertificateValidator</c> and
    /// <c>ApplicationName</c>: a <c>Session</c> cannot be opened without them - see
    /// <see cref="ValidateClientConfiguration(ApplicationConfiguration)"/>.
    /// Null-forgiving (<c>!</c>) suppressions in this file reflect those lifecycle
    /// invariants which the C# compiler cannot infer from the type system.
    /// </para>
    /// <para>
    /// The instance-level fields <c>m_serverCertificate</c>, <c>m_instanceCertificateEntry</c>
    /// and <c>m_userTokenSecurityPolicyUri</c> are nullable until <c>OpenAsync</c> /
    /// <c>ActivateSessionAsync</c> populates them; uses inside post-open code paths bang
    /// them to acknowledge the open-session invariant. A <c>!</c> on a return value of
    /// <see cref="ISecurityPolicyRegistry.GetInfo"/> (which returns nullable) is reused immediately
    /// thereafter and the implicit dereference would NRE on null, so the bang preserves the
    /// pre-nullable behavior of throwing a <see cref="NullReferenceException"/> if a
    /// caller-supplied policy URI is unknown.
    /// </para>
    /// </remarks>
    public partial class Session : SessionClientBatched, ISession, IExpectedServerApplicationUriSession,
        ModelChange.INamespaceTableRefresher,
        ISnapshotRestore<SessionState>, ISnapshotRestore<SessionConfiguration>
    {
        private const int kReconnectTimeout = 15000;

        /// <summary>
        /// Constructs a new instance of the <see cref="ISession"/> class.
        /// </summary>
        /// <param name="channel">The channel used to communicate with the server.</param>
        /// <param name="configuration">The configuration for the client application.</param>
        /// <param name="endpoint">The endpoint used to initialize the channel.</param>
        /// <param name="clientCertificate">The certificate to use for the client.</param>
        /// <param name="clientCertificateChain">The certificate chain of the client
        /// certificate.</param>
        /// <param name="availableEndpoints">The list of available endpoints returned
        /// by server in GetEndpoints() response.</param>
        /// <param name="discoveryProfileUris">The value of profileUris used in
        /// GetEndpoints() request.</param>
        /// <param name="engineFactory">Optional subscription engine factory. When
        /// <c>null</c> the session uses <see cref="ClassicSubscriptionEngineFactory"/>
        /// (the classic engine) by default. Pass
        /// <see cref="DefaultSubscriptionEngineFactory.Instance"/> explicitly
        /// to opt into the V2 engine.</param>
        /// <param name="timeProvider">Optional <see cref="TimeProvider"/> used by the
        /// session for keep-alive timers and elapsed-time calculations. When
        /// <see langword="null"/>, <see cref="TimeProvider.System"/> is used.</param>
        /// <param name="securityPolicies">Optional security policy registry the
        /// session resolves policy URIs against. Pass the registry the
        /// application configured through <c>AddSecurityPolicy</c>. When
        /// <see langword="null"/>, <see cref="SecurityPolicies.Default"/> is
        /// used.</param>
        /// <remarks>
        /// The application configuration is used to look up the certificate if none
        /// is provided. The clientCertificate must have the private key. This will
        /// require that the certificate be loaded from a certicate store. Converting
        /// a DER encoded blob to a X509Certificate2 will not include a private key.
        /// The <i>availableEndpoints</i> and <i>discoveryProfileUris</i> parameters are
        /// used to validate that the list of EndpointDescriptions returned at GetEndpoints
        /// matches the list returned at CreateSession. Each open uses the endpoint's
        /// latest discovery snapshot when available. Explicit constructor metadata
        /// is a fallback only while the original endpoint description is still in use.
        /// </remarks>
        public Session(
            ITransportChannel channel,
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            Certificate? clientCertificate = null,
            CertificateCollection? clientCertificateChain = null,
            ArrayOf<EndpointDescription> availableEndpoints = default,
            ArrayOf<string> discoveryProfileUris = default,
            ISubscriptionEngineFactory? engineFactory = null,
            TimeProvider? timeProvider = null,
            ISecurityPolicyRegistry? securityPolicies = null)
            : this(null, channel, configuration, endpoint, clientCertificate, clientCertificateChain,
                availableEndpoints, discoveryProfileUris, engineFactory, timeProvider, securityPolicies)
        {
        }

        /// <summary>
        /// Creates a session after checking that the transport supports the requested delivery policy.
        /// </summary>
        /// <param name="complexTypes">Optional type policy. Null selects manual discovery.</param>
        /// <param name="channel">The transport to use.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="endpoint">The selected server endpoint.</param>
        /// <param name="clientCertificate">The optional application certificate.</param>
        /// <param name="clientCertificateChain">The optional certificate chain.</param>
        /// <param name="availableEndpoints">The endpoints returned by discovery.</param>
        /// <param name="discoveryProfileUris">The discovery profile filters.</param>
        /// <param name="engineFactory">The optional subscription engine factory.</param>
        /// <param name="timeProvider">The clock used by session timers.</param>
        /// <param name="securityPolicies">The optional security policy registry.</param>
        public Session(
            ClientComplexTypeOptions? complexTypes,
            ITransportChannel channel,
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            Certificate? clientCertificate = null,
            CertificateCollection? clientCertificateChain = null,
            ArrayOf<EndpointDescription> availableEndpoints = default,
            ArrayOf<string> discoveryProfileUris = default,
            ISubscriptionEngineFactory? engineFactory = null,
            TimeProvider? timeProvider = null,
            ISecurityPolicyRegistry? securityPolicies = null)
            : this(
                  ValidateSessionChannel(channel, complexTypes),
                  configuration,
                  endpoint,
                  channel.MessageContext ?? configuration.CreateMessageContext(),
                  engineFactory,
                  timeProvider,
                  securityPolicies)
        {
            // Build a single owned entry from the supplied certificate and
            // chain. The public ctor transfers ownership of both; the entry
            // AddRefs them, so the originals are disposed here.
            m_instanceCertificateEntry = BuildInstanceCertificateEntry(
                clientCertificate, clientCertificateChain);
            clientCertificate?.Dispose();
            clientCertificateChain?.Dispose();
            m_discoveryServerEndpoints = availableEndpoints;
            m_discoveryProfileUris = discoveryProfileUris;
            m_discoveryEndpointDescription = endpoint.Description;
            ConfigureComplexTypes(complexTypes);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="ISession"/> class.
        /// </summary>
        /// <param name="channel">The channel.</param>
        /// <param name="template">The template session.</param>
        /// <param name="copyEventHandlers">if set to <c>true</c> the event handlers are copied.</param>
        public Session(ITransportChannel channel, Session template, bool copyEventHandlers)
            : this(
                  ValidateSessionChannel(channel, template.ConfiguredComplexTypes),
                  template.m_configuration,
                  template.ConfiguredEndpoint,
                  channel.MessageContext ?? template.m_configuration.CreateMessageContext(),
                  template.SubscriptionEngineFactory,
                  template.m_timeProvider,
                  template.m_securityPolicies)
        {
            // AddRef so the clone has its own reference; the template
            // retains its existing one. Both Sessions independently
            // dispose their respective references in Dispose.
            m_instanceCertificateEntry = template.m_instanceCertificateEntry?.AddRef();
            m_effectiveEndpoint = template.m_effectiveEndpoint;
            m_expectedServerApplicationUri = template.m_expectedServerApplicationUri;
            m_redundantPeerUri = template.m_redundantPeerUri;
            SessionFactory = template.SessionFactory;
            ConfigureComplexTypes(template.ConfiguredComplexTypes);
            DeleteSubscriptionsOnClose = template.DeleteSubscriptionsOnClose;
            TransferSubscriptionsOnReconnect = template.TransferSubscriptionsOnReconnect;
            EnableTokenReuseFailover = template.EnableTokenReuseFailover;
            DeferNotificationDecoding = template.DeferNotificationDecoding;
            PublishRequestCancelDelayOnCloseSession = template.PublishRequestCancelDelayOnCloseSession;
            m_sessionTimeout = template.m_sessionTimeout;
            m_maxRequestMessageSize = template.m_maxRequestMessageSize;
            m_engine.MinPublishRequestCount = template.m_engine.MinPublishRequestCount;
            m_engine.MaxPublishRequestCount = template.m_engine.MaxPublishRequestCount;
            m_preferredLocales = template.PreferredLocales;
            m_sessionName = template.SessionName;
            Handle = template.Handle;
            m_identity = template.Identity;
            m_keepAliveInterval = template.KeepAliveInterval;
            InheritSessionGeneration(template);

            // The keep alive timer is already created (in off state) by the
            // constructor this one chains to; creating a second one here would
            // orphan the first.
            m_checkDomain = template.m_checkDomain;
            ContinuationPointPolicy = template.ContinuationPointPolicy;
            ReturnDiagnostics = template.ReturnDiagnostics;
            if (template.OperationTimeout > 0)
            {
                OperationTimeout = template.OperationTimeout;
            }

            if (copyEventHandlers)
            {
                m_KeepAlive = template.m_KeepAlive;
                m_Publish = template.m_Publish;
                m_notificationHandlerAttached = template.m_notificationHandlerAttached;
                m_PublishError = template.m_PublishError;
                ComplexTypeDeliveryFailed = template.ComplexTypeDeliveryFailed;
                SessionGenerationChanged = template.SessionGenerationChanged;
                m_SubscriptionsChanged = template.m_SubscriptionsChanged;
                m_SessionClosing = template.m_SessionClosing;
                m_SessionConfigurationChanged = template.m_SessionConfigurationChanged;
                m_RenewUserIdentity = template.m_RenewUserIdentity;
            }

            foreach (Subscription subscription in template.Subscriptions)
            {
                AddSubscription(subscription.CloneSubscription(copyEventHandlers));
            }
        }

        private CancellationTokenSource CreateCloseRequestCancellationTokenSource(
            int timeout,
            CancellationToken ct)
        {
            var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(GetCloseRequestTimeout(timeout));
            return timeoutCts;
        }

        private int GetCloseRequestTimeout(int timeout)
        {
            if (timeout > 0)
            {
                return timeout;
            }

            if (OperationTimeout > 0)
            {
                return OperationTimeout;
            }

            if (m_keepAliveInterval > 0)
            {
                return m_keepAliveInterval;
            }

            return kReconnectTimeout;
        }

        /// <summary>
        /// Initializes the session.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="messageContext"/> is null.
        /// </exception>
        private Session(
            ITransportChannel channel,
            ApplicationConfiguration configuration,
            ConfiguredEndpoint endpoint,
            IServiceMessageContext messageContext,
            ISubscriptionEngineFactory? engineFactory = null,
            TimeProvider? timeProvider = null,
            ISecurityPolicyRegistry? securityPolicies = null)
            : base(channel, messageContext.Telemetry)
        {
            if (messageContext == null)
            {
                throw new ArgumentNullException(nameof(messageContext));
            }

            m_timeProvider = timeProvider ?? TimeProvider.System;
            m_securityPolicies = securityPolicies ?? SecurityPolicies.Default;
            m_telemetry = messageContext.Telemetry;
            m_logger = m_telemetry.CreateLogger<Session>();

            SessionFactory ??= new DefaultSessionFactory(m_telemetry)
            {
                ReturnDiagnostics = ReturnDiagnostics,
                SecurityPolicyRegistry = m_securityPolicies
            };

            NamespaceUris = new NamespaceTable();
            ServerUris = new StringTable();
            Factory = EncodeableFactory.Create();
            m_keepAliveInterval = 5000;
            m_sessionName = string.Empty;
            DeleteSubscriptionsOnClose = true;
            PublishRequestCancelDelayOnCloseSession = 5000; // 5 seconds default

            ValidateClientConfiguration(configuration);

            // save configuration information.
            m_configuration = configuration;
            m_effectiveEndpoint = m_endpoint = endpoint;
            m_identity = new UserIdentity();

            // initialize operation limits from client configuration.
            if (m_configuration.ClientConfiguration!.OperationLimits != null)
            {
                OperationLimits clientLimits = m_configuration.ClientConfiguration.OperationLimits;
                OperationLimits.MaxNodesPerRead = clientLimits.MaxNodesPerRead;
                OperationLimits.MaxNodesPerHistoryReadData = clientLimits.MaxNodesPerHistoryReadData;
                OperationLimits.MaxNodesPerHistoryReadEvents = clientLimits.MaxNodesPerHistoryReadEvents;
                OperationLimits.MaxNodesPerWrite = clientLimits.MaxNodesPerWrite;
                OperationLimits.MaxNodesPerHistoryUpdateData = clientLimits.MaxNodesPerHistoryUpdateData;
                OperationLimits.MaxNodesPerHistoryUpdateEvents = clientLimits.MaxNodesPerHistoryUpdateEvents;
                OperationLimits.MaxNodesPerMethodCall = clientLimits.MaxNodesPerMethodCall;
                OperationLimits.MaxNodesPerBrowse = clientLimits.MaxNodesPerBrowse;
                OperationLimits.MaxNodesPerRegisterNodes = clientLimits.MaxNodesPerRegisterNodes;
                OperationLimits.MaxNodesPerTranslateBrowsePathsToNodeIds =
                    clientLimits.MaxNodesPerTranslateBrowsePathsToNodeIds;
                OperationLimits.MaxNodesPerNodeManagement = clientLimits.MaxNodesPerNodeManagement;
                OperationLimits.MaxMonitoredItemsPerCall = clientLimits.MaxMonitoredItemsPerCall;
            }

            NamespaceUris = messageContext.NamespaceUris;
            ServerUris = messageContext.ServerUris;
            Factory = messageContext.Factory;

            // initialize the NodeCache late, it needs references to the namespaceUris
            m_nodeCache = new NodeCache(new NodeCacheContext(this), m_telemetry);

            // Create timer for keep alive event triggering but in off state
            m_keepAliveTimer = m_timeProvider.CreateTimer(
                _ => OnKeepAliveTimer(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);

            // Create the subscription engine. Session defaults to the
            // classic engine (legacy applications + classic Subscription
            // API). ManagedSession explicitly opts in to the V2 engine
            // via its builder.
            SubscriptionEngineFactory = engineFactory
                ?? (ReferenceEquals(m_timeProvider, TimeProvider.System)
                    ? ClassicSubscriptionEngineFactory.Instance
                    : new ClassicSubscriptionEngineFactory(m_timeProvider));
            m_engine = SubscriptionEngineFactory.Create(new SessionEngineContext(this));

            // set the default preferred locales.
            m_preferredLocales = [CultureInfo.CurrentCulture.Name];

            // create a context to use.
            m_systemContext = new SessionSystemContext(m_telemetry)
            {
                SystemHandle = this,
                EncodeableFactory = Factory,
                NamespaceUris = NamespaceUris,
                ServerUris = ServerUris,
                TypeTable = TypeTree,
                PreferredLocales = default,
                SessionId = default,
                UserIdentity = null
            };
        }

        /// <summary>
        /// Check if all required configuration fields are populated.
        /// </summary>
        /// <remarks>
        /// Subsequent code paths in this class dereference <see cref="ApplicationConfiguration.ClientConfiguration"/>,
        /// <see cref="ApplicationConfiguration.SecurityConfiguration"/> and
        /// <see cref="ApplicationConfiguration.CertificateManager"/> using the null-forgiving
        /// (<c>!</c>) operator. This method enforces the matching invariant at session
        /// construction time; the compiler cannot infer the narrowing across method boundaries.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        private static void ValidateClientConfiguration(ApplicationConfiguration configuration)
        {
            string configurationField;
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }
            if (configuration.ClientConfiguration == null)
            {
                configurationField = "ClientConfiguration";
            }
            else if (configuration.SecurityConfiguration == null)
            {
                configurationField = "SecurityConfiguration";
            }
            else
            {
                return;
            }

            throw ServiceResultException.ConfigurationError(
                "The client configuration does not specify the configuration field {0}.",
                configurationField);
        }

        /// <summary>
        /// Returns the security policy of the selected user token policy, which
        /// defines how a UserTokenSignature is calculated (OPC 10000-4 6.1.8), or
        /// the channel policy when the token policy is not available.
        /// </summary>
        private SecurityPolicyInfo GetUserTokenPolicyInfo(
            string tokenSecurityPolicyUri,
            SecurityPolicyInfo channelSecurityPolicy)
        {
            return m_securityPolicies.GetInfo(tokenSecurityPolicyUri) ?? channelSecurityPolicy;
        }

        /// <summary>
        /// Validates the server nonce and security parameters of user identity.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void ValidateServerNonce(
            ByteString serverNonce,
            ByteString previousServerNonce,
            MessageSecurityMode channelSecurityMode = MessageSecurityMode.None,
            bool isNewNonce = true)
        {
            if (channelSecurityMode == MessageSecurityMode.None)
            {
                return;
            }

            // OPC 10000-4 §5.7.2.2 (Table 15) requires the nonce to have a length
            // between 32 and 128 bytes inclusive, independent of the SecurityPolicy
            // and of the Client's own configured NonceLength. Enforce that fixed
            // spec range and reject all-zero nonces here rather than validating the
            // Server nonce against the Client's local NonceLength.
            if (serverNonce.IsNull ||
                serverNonce.Length < 32 ||
                serverNonce.Length > 128 ||
                !Nonce.ValidateNonce(
                    serverNonce.ToArray(),
                    MessageSecurityMode.Sign,
                    32))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNonceInvalid,
                    "The server nonce must contain 32 to 128 non-zero bytes.");
            }

            lock (m_lock)
            {
                if ((!previousServerNonce.IsNull && serverNonce == previousServerNonce) ||
                    (isNewNonce && m_serverNonceHistory.Contains(serverNonce)))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadNonceInvalid,
                        "The server reused a previously returned nonce.");
                }

                if (isNewNonce)
                {
                    m_serverNonceHistory.Add(ByteString.From(serverNonce.Span));
                }
            }
        }

        /// <summary>
        /// Closes the session and the underlying channel.
        /// </summary>
#pragma warning disable CA2215 // Dispose methods should call base class dispose
        protected override void Dispose(bool disposing)
#pragma warning restore CA2215 // Dispose methods should call base class dispose
        {
            if (!m_disposeAsyncCalled)
            {
                DisposeAsyncCore(disposing).AsTask().GetAwaiter().GetResult();
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            GC.SuppressFinalize(this);
            await DisposeAsyncCore(true).ConfigureAwait(false);
        }

        /// <summary>
        /// Disposes the session but leaves the underlying transport channel
        /// open: the caller keeps the ownership of the channel and is
        /// responsible for closing it. Used to honor a close that was
        /// requested with <c>closeChannel: false</c>.
        /// </summary>
        internal async ValueTask DisposeKeepingChannelAsync()
        {
            ReleaseChannel();
            await DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Releases the transport channel from the session without closing
        /// it, so that a replacement session can be recreated on it. The
        /// caller takes the ownership of the channel.
        /// </summary>
        internal void ReleaseChannelWithoutClosing()
        {
            ReleaseChannel();
        }

        /// <summary>
        /// Core async dispose logic for the session.
        /// </summary>
        /// <param name="disposing">True if called from dispose, false otherwise.</param>
#pragma warning disable IDE1006 // Standard IAsyncDisposable pattern name
        protected virtual async ValueTask DisposeAsyncCore(bool disposing)
#pragma warning restore IDE1006
        {
            if (m_disposeAsyncCalled)
            {
                return;
            }
            m_disposeAsyncCalled = true;
            try
            {
                await DisposeComplexTypesAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                m_logger.ComplexTypeRetirementFailed(ex);
            }

            if (disposing)
            {
                if (Disposed)
                {
                    return;
                }

                // Before the keep-alive timer and the channel go away: a publish
                // notification already dispatched still reads session state.
                if (IsDisposeBlockingBackgroundWork)
                {
                    // Disposed from a handler running on this background work
                    // (e.g. Notification), directly or through a wrapper the
                    // handler waits for: the drain would wait for the caller
                    // itself until it times out. Stop and cancel without waiting.
                    BackgroundWork.Dispose();
                }
                else
                {
                    await BackgroundWork.DisposeAsync().ConfigureAwait(false);
                }

                try
                {
                    await StopKeepAliveTimerAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    m_logger.ErrorStoppingKeepAliveTimerDuring(ex);
                }

                try
                {
                    if (Connected && CanReceiveResponses() && TryClaimServerSessionClose())
                    {
                        var request = new CloseSessionRequest
                        {
                            DeleteSubscriptions = DeleteSubscriptionsOnClose
                        };
                        UpdateRequestHeader(request, true, "CloseSession");
                        using CancellationTokenSource timeoutCts =
                            CreateCloseRequestCancellationTokenSource(timeout: 0, CancellationToken.None);
                        await TransportChannel
                            .SendRequestAsync(request, timeoutCts.Token)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    m_logger.ErrorClosingSessionDuringDispose(ex);
                }

                await RetirePendingServerSessionAsync().ConfigureAwait(false);

                m_nodeCache?.Dispose();

                List<Subscription>? subscriptions;
                lock (m_lock)
                {
                    subscriptions = [.. m_subscriptions];
                    m_subscriptions.Clear();
                }

                foreach (Subscription subscription in subscriptions)
                {
                    subscription?.Dispose();
                }
                subscriptions.Clear();

                m_reconnectLock.Dispose();
                m_eccServerEphemeralKey?.Dispose();
                m_eccServerEphemeralKey = null;
                m_instanceCertificateEntry?.Dispose();
                m_instanceCertificateEntry = null;
                m_serverCertificate?.Dispose();
                m_serverCertificate = null;
                m_keepAliveCancellation?.Dispose();
                m_keepAliveCancellation = null;
                if (m_engine is IAsyncDisposable asyncEngine)
                {
                    await asyncEngine.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    m_engine?.Dispose();
                }
            }

            base.Dispose(disposing);

            if (disposing)
            {
                m_keepAliveTimer.Dispose();

                // suppress spurious events
                SessionGenerationChanged = null;
                m_KeepAlive = null;
                m_Publish = null;
                m_PublishError = null;
                m_SubscriptionsChanged = null;
                m_SessionClosing = null;
                m_SessionConfigurationChanged = null;

                Debug.Assert(Disposed);
            }
        }

        /// <summary>
        /// Raised when a keep alive arrives from the server or an error is detected.
        /// </summary>
        /// <remarks>
        /// Once a session is created a timer will periodically read the server state and current time.
        /// If this read operation succeeds this event will be raised each time the keep alive period elapses.
        /// If an error is detected (KeepAliveStopped == true) then this event will be raised as well.
        /// </remarks>
        public event KeepAliveEventHandler KeepAlive
        {
            add => m_KeepAlive += value;
            remove => m_KeepAlive -= value;
        }

        /// <summary>
        /// Raised when a notification message arrives in a publish response.
        /// </summary>
        /// <remarks>
        /// All publish requests are managed by the Session object. When a response arrives it is
        /// validated and passed to the appropriate Subscription object and this event is raised.
        /// </remarks>
        public event NotificationEventHandler Notification
        {
            add
            {
                // Set before the handler can be raised: a classic subscription returns
                // the buffers of messages it no longer caches only while no handler
                // could have been handed one of them.
                Volatile.Write(ref m_notificationHandlerAttached, true);
                m_Publish += value;
            }
            remove => m_Publish -= value;
        }

        /// <summary>
        /// Whether a <see cref="Notification"/> handler was ever attached. Such a handler
        /// can still hold any message it was handed.
        /// </summary>
        internal bool NotificationHandlerAttached => Volatile.Read(ref m_notificationHandlerAttached);

        /// <summary>
        /// Raised when an exception occurs while processing a publish response.
        /// </summary>
        /// <remarks>
        /// Exceptions in a publish response are not necessarily fatal and the Session will
        /// attempt to recover by issuing Republish requests if missing messages are detected.
        /// That said, timeout errors may be a symptom of a OperationTimeout that is too short
        /// when compared to the shortest PublishingInterval/KeepAliveCount amount the current
        /// Subscriptions. The OperationTimeout should be twice the minimum value for
        /// PublishingInterval*KeepAliveCount.
        /// </remarks>
        public event PublishErrorEventHandler PublishError
        {
            add => m_PublishError += value;
            remove => m_PublishError -= value;
        }

        /// <summary>
        /// Raised when a subscription is added or removed
        /// </summary>
        public event EventHandler SubscriptionsChanged
        {
            add => m_SubscriptionsChanged += value;
            remove => m_SubscriptionsChanged -= value;
        }

        /// <summary>
        /// Raised to indicate the session is closing.
        /// </summary>
        public event EventHandler SessionClosing
        {
            add => m_SessionClosing += value;
            remove => m_SessionClosing -= value;
        }

        /// <inheritdoc/>
        public event EventHandler SessionConfigurationChanged
        {
            add => m_SessionConfigurationChanged += value;
            remove => m_SessionConfigurationChanged -= value;
        }

        /// <summary>
        /// A session factory that was used to create the session.
        /// </summary>
        public ISessionFactory SessionFactory { get; set; }

        /// <summary>
        /// Gets the subscription engine factory used by this session.
        /// </summary>
        public ISubscriptionEngineFactory SubscriptionEngineFactory { get; }

        /// <summary>
        /// Gets the active subscription engine. Internal — exposes the
        /// engine for adapter scenarios such as <see cref="ManagedSession"/>
        /// surfacing the new V2 <c>ISubscriptionManager</c>.
        /// </summary>
        internal ISubscriptionEngine SubscriptionEngine => m_engine;

        /// <inheritdoc/>
        public bool TryGetSubscriptionManager(
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)]
            out Subscriptions.ISubscriptionManager? manager)
        {
            if (m_engine is DefaultSubscriptionEngine v2)
            {
                manager = v2.SubscriptionManager;
                return true;
            }
            manager = null;
            return false;
        }

        /// <summary>
        /// Gets the endpoint used to connect to the server.
        /// </summary>
        public ConfiguredEndpoint ConfiguredEndpoint => m_endpoint;

        /// <summary>
        /// Gets the client application configuration used to create this session.
        /// </summary>
        internal ApplicationConfiguration ApplicationConfiguration => m_configuration;

        /// <summary>
        /// Gets the name assigned to the session.
        /// </summary>
        public string SessionName => m_sessionName;

        /// <summary>
        /// Whether the session is reconnecting
        /// </summary>
        public bool Reconnecting { get; private set; }

        /// <summary>
        /// Whether the session is closing
        /// </summary>
        public bool Closing { get; private set; }

        /// <summary>
        /// Gets the period for wich the server will maintain the session if
        /// there is no communication from the client.
        /// </summary>
        public double SessionTimeout => m_sessionTimeout;

        /// <summary>
        /// Gets the local handle assigned to the session.
        /// </summary>
        public object? Handle { get; set; }

        /// <summary>
        /// Gets the user identity currently used for the session.
        /// </summary>
        public IUserIdentity Identity => m_identity;

        /// <summary>
        /// Gets a list of user identities that can be used to connect to the server.
        /// </summary>
        public IEnumerable<IUserIdentity> IdentityHistory => m_identityHistory;

        /// <summary>
        /// Gets the table of namespace uris known to the server.
        /// </summary>
        public NamespaceTable NamespaceUris { get; private set; }

        /// <summary>
        /// Gets the table of remote server uris known to the server.
        /// </summary>
        public StringTable ServerUris { get; private set; }

        /// <summary>
        /// Gets the system context for use with the session.
        /// </summary>
        public ISystemContext SystemContext => m_systemContext;

        /// <summary>
        /// Gets the factory used to create encodeable objects that the server understands.
        /// </summary>
        public IEncodeableFactory Factory { get; private set; }

        /// <summary>
        /// Gets the cache of the server's type tree.
        /// </summary>
        public ITypeTable TypeTree => m_nodeCache.TypeTree;

        /// <summary>
        /// Gets the cache of nodes fetched from the server.
        /// </summary>
        public INodeCache NodeCache => m_nodeCache;

        /// <summary>
        /// Gets the context to use for filter operations.
        /// </summary>
        public IFilterContext FilterContext
            => new FilterContext(NamespaceUris, m_nodeCache.TypeTree, m_preferredLocales, m_telemetry);

        /// <summary>
        /// Gets the locales that the server should use when returning localized text.
        /// </summary>
        public ArrayOf<string> PreferredLocales => m_preferredLocales;

        /// <summary>
        /// Gets the subscriptions owned by the session.
        /// </summary>
        public IEnumerable<Subscription> Subscriptions
        {
            get
            {
                lock (m_lock)
                {
                    return [.. m_subscriptions];
                }
            }
        }

        /// <summary>
        /// Gets the number of subscriptions owned by the session.
        /// </summary>
        public int SubscriptionCount
        {
            get
            {
                lock (m_lock)
                {
                    return m_subscriptions.Count;
                }
            }
        }

        /// <summary>
        /// If the subscriptions are deleted when a session is closed.
        /// </summary>
        /// <remarks>
        /// Default <c>true</c>, set to <c>false</c> if subscriptions need to
        /// be transferred or for durable subscriptions.
        /// </remarks>
        public bool DeleteSubscriptionsOnClose { get; set; }

        /// <inheritdoc/>
        public int PublishRequestCancelDelayOnCloseSession { get; set; }

        /// <summary>
        /// If the subscriptions are transferred when a session is reconnected.
        /// </summary>
        /// <remarks>
        /// Default <c>false</c>, set to <c>true</c> if subscriptions should
        /// be transferred after reconnect. Service must be supported by server.
        /// </remarks>
        public bool TransferSubscriptionsOnReconnect { get; set; }

        /// <summary>
        /// When set, a failover to a redundant server re-activates the existing
        /// session on the new server by reusing the current
        /// <c>AuthenticationToken</c> (OPC UA Part 4 §6.6) instead of
        /// creating a new session, and falls back to re-authentication
        /// (a fresh <c>CreateSession</c>) if the standby rejects the token.
        /// </summary>
        /// <remarks>
        /// Default <c>false</c> (re-authentication on failover). Requires the
        /// server side to mirror session state (see the distributed
        /// high-availability feature); the standby still performs the full
        /// <c>ActivateSession</c> signature validation, so the token alone never
        /// admits a session. This option controls optional token-reuse failover;
        /// network recovery and required HotAndMirrored reactivation reuse the
        /// existing session independently of this setting.
        /// </remarks>
        public bool EnableTokenReuseFailover { get; set; }

        /// <summary>
        /// Whether the notifications of a Publish response are decoded right before
        /// they are dispatched instead of when the response arrives. Default:
        /// <c>true</c>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Under load, responses wait for their subscription. As raw bytes they do not
        /// cost the garbage collector anything while they wait. The classic
        /// <see cref="Subscription"/> also drops the decoded notifications of a
        /// message once it dispatched them and keeps its bytes, so the messages in its
        /// cache (<see cref="Subscription.Notifications"/>,
        /// <see cref="Subscription.LastNotification"/>) are decoded again when they are
        /// read, as new instances. A message that leaves the cache returns its buffers to
        /// the pool unless the application could still hold it (see
        /// <see cref="Subscription.MaxMessageCount"/>).
        /// </para>
        /// <para>
        /// A notification body that cannot be decoded is logged and not delivered,
        /// instead of failing the whole Publish response.
        /// </para>
        /// <para>
        /// The decoder reads this from the message context of the transport, which
        /// sessions on one channel manager can share and which a replaced transport
        /// starts anew. So a session only ever turns it on, and does again before each
        /// Publish. A session that does not want it cannot turn it off for others: it
        /// reads deferred bodies like any other, because they decode on first read.
        /// </para>
        /// </remarks>
        public bool DeferNotificationDecoding
        {
            get => m_deferNotificationDecoding;
            set
            {
                m_deferNotificationDecoding = value;
                ApplyDeferNotificationDecoding();
            }
        }

        /// <summary>
        /// Applies <see cref="DeferNotificationDecoding"/> to the current transport.
        /// </summary>
        internal void ApplyDeferNotificationDecoding()
        {
            if (m_deferNotificationDecoding &&
                NullableTransportChannel?.MessageContext is ServiceMessageContext { DeferNotificationBodies: false } context)
            {
                context.DeferNotificationBodies = true;
            }
            if (m_recycleNotificationBodies &&
                NullableTransportChannel?.MessageContext is ServiceMessageContext { RecycleNotificationBodies: false } recycleContext)
            {
                recycleContext.RecycleNotificationBodies = true;
            }
        }

        /// <summary>
        /// Rent the arrays of the deferred notification bodies from a pool, for a
        /// subscription manager that recycles them after the dispatch (pooled
        /// notifications). Applied to the transport like
        /// <see cref="DeferNotificationDecoding"/>, which it requires; a session only
        /// ever turns it on.
        /// </summary>
        internal bool RecycleNotificationBodies
        {
            get => m_recycleNotificationBodies;
            set
            {
                m_recycleNotificationBodies = value;
                ApplyDeferNotificationDecoding();
            }
        }

        /// <summary>
        /// Whether the endpoint Url domain is checked in the certificate.
        /// </summary>
        public bool CheckDomain => m_checkDomain;

        /// <summary>
        /// Gets or Sets how frequently the server is pinged to see if communication is still working.
        /// </summary>
        /// <remarks>
        /// This interval controls how much time elaspes before a communication error is detected.
        /// If everything is ok the KeepAlive event will be raised each time this period elapses.
        /// </remarks>
        public int KeepAliveInterval
        {
            get => m_keepAliveInterval;
            set
            {
                m_keepAliveInterval = value;
                ResetKeepAliveTimer();
            }
        }

        /// <summary>
        /// Returns true if the session is not receiving keep alives.
        /// </summary>
        /// <remarks>
        /// Set to true if the server does not respond for the
        /// KeepAliveInterval * 1 (KeepAliveIntervalFactor) + 1 Second (KeepAliveGuardBand) *
        /// To change the sensitivity of the keep alive check, set the
        /// <see cref="m_keepAliveIntervalFactor"/> / <see cref="m_keepAliveGuardBand"/> fields.
        /// or if another error was reported.
        /// Set to false is communication is ok or recovered.
        /// </remarks>
        public bool KeepAliveStopped
        {
            get
            {
                StatusCode lastKeepAliveErrorStatusCode = m_lastKeepAliveErrorStatusCode;
                if (StatusCode.IsGood(lastKeepAliveErrorStatusCode) ||
                    lastKeepAliveErrorStatusCode == StatusCodes.BadNoCommunication)
                {
                    TimeSpan elapsed = m_timeProvider.GetElapsedTime(
                        Interlocked.Read(ref m_lastKeepAliveTimestamp));

                    // add a guard band to allow for network lag.
                    return TimeSpan.FromMilliseconds(
                        (m_keepAliveInterval * m_keepAliveIntervalFactor) +
                        m_keepAliveGuardBand) <= elapsed;
                }

                // another error was reported which caused keep alive to stop.
                return true;
            }
        }

        /// <summary>
        /// Gets the time of the last keep alive.
        /// </summary>
        public DateTime LastKeepAliveTime
        {
            get
            {
                long ticks = Interlocked.Read(ref m_lastKeepAliveTime);
                return new DateTime(ticks, DateTimeKind.Utc);
            }
        }

        /// <summary>
        /// Gets the monotonic timestamp (from <see cref="TimeProvider.GetTimestamp"/>) of the
        /// last keep alive. Use together with <see cref="TimeProvider.GetElapsedTime(long)"/>
        /// to compute the elapsed time since the last keep alive without DateTime drift or
        /// 32-bit tick wrap.
        /// </summary>
        public long LastKeepAliveTimestamp => Interlocked.Read(ref m_lastKeepAliveTimestamp);

        /// <summary>
        /// Gets the number of outstanding publish or keep alive requests.
        /// </summary>
        public int OutstandingRequestCount
        {
            get
            {
                lock (m_outstandingRequests)
                {
                    return m_outstandingRequests.Count;
                }
            }
        }

        /// <summary>
        /// Gets the number of outstanding publish or keep alive requests which appear to be missing.
        /// </summary>
        public int DefunctRequestCount
        {
            get
            {
                lock (m_outstandingRequests)
                {
                    int count = 0;

                    for (LinkedListNode<AsyncRequestState>? ii = m_outstandingRequests.First;
                        ii != null;
                        ii = ii.Next)
                    {
                        if (ii.Value.Defunct)
                        {
                            count++;
                        }
                    }

                    return count;
                }
            }
        }

        /// <summary>
        /// Gets the number of good outstanding publish requests.
        /// </summary>
        public int GoodPublishRequestCount
        {
            get
            {
                lock (m_outstandingRequests)
                {
                    int count = 0;

                    for (LinkedListNode<AsyncRequestState>? ii = m_outstandingRequests.First;
                        ii != null;
                        ii = ii.Next)
                    {
                        if (!ii.Value.Defunct && ii.Value.RequestTypeId == DataTypes.PublishRequest)
                        {
                            count++;
                        }
                    }

                    return count;
                }
            }
        }

        /// <summary>
        /// Gets and sets the minimum number of publish requests to be used in the session.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public int MinPublishRequestCount
        {
            get => m_engine.MinPublishRequestCount;
            set => m_engine.MinPublishRequestCount = value;
        }

        /// <summary>
        /// Gets and sets the maximum number of publish requests to be used in the session.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public int MaxPublishRequestCount
        {
            get => m_engine.MaxPublishRequestCount;
            set => m_engine.MaxPublishRequestCount = value;
        }

        /// <inheritdoc/>
        public ContinuationPointPolicy ContinuationPointPolicy { get; set; }
            = ContinuationPointPolicy.Default;

        /// <inheritdoc/>
        public event RenewUserIdentityEventHandler RenewUserIdentity
        {
            add => m_RenewUserIdentity += value;
            remove => m_RenewUserIdentity -= value;
        }

        private event RenewUserIdentityEventHandler? m_RenewUserIdentity;

        /// <inheritdoc/>
        public virtual void Snapshot(out SessionState state)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            Snapshot(out SessionConfiguration configuration);

            // Snapshot subscription state
            var subscriptionStates = new List<SubscriptionState>(SubscriptionCount);
            foreach (Subscription subscription in Subscriptions)
            {
                subscription.Snapshot(out SubscriptionState subscriptionState);
                subscriptionStates.Add(subscriptionState);
            }
            // Clone the configuration rather than constructing a SessionState
            // from it: the record copy constructor of the SessionOptions base
            // would drop every member declared on SessionState itself.
            state = configuration with
            {
                Subscriptions = subscriptionStates
            };
        }

        /// <inheritdoc/>
        public virtual void Restore(SessionState state)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            ThrowIfDisposed();
            RestoreSessionState(state);
            if (state.Subscriptions.IsEmpty)
            {
                return;
            }
            foreach (SubscriptionState subscriptionState in state.Subscriptions)
            {
                // Restore subscription from state
                Subscription subscription = CreateSubscription(subscriptionState);
                subscription.Restore(subscriptionState);
                AddSubscription(subscription);
            }
        }

        /// <inheritdoc/>
        public void Snapshot(out SessionConfiguration sessionConfiguration)
        {
            ByteString serverNonce = !m_serverNonce.IsEmpty ? m_serverNonce : default;
            ByteString clientNonce = m_clientNonce != null ? ByteString.From(m_clientNonce) : default;
            ByteString serverEccEphemeralKey = m_eccServerEphemeralKey?.Data != null
                ? ByteString.From([.. m_eccServerEphemeralKey.Data])
                : default;
            sessionConfiguration = new SessionConfiguration
            {
                SessionName = SessionName,
                SessionId = SessionId,
                AuthenticationToken = AuthenticationToken,
                Identity = Identity,
                ConfiguredEndpoint = ConfiguredEndpoint,
                CheckDomain = CheckDomain,
                ServerNonce = serverNonce,
                ClientNonce = clientNonce,
                ServerEccEphemeralKey = serverEccEphemeralKey,
                UserIdentityTokenPolicy = m_userTokenSecurityPolicyUri
            };
        }

        /// <inheritdoc/>
        public void Restore(SessionConfiguration sessionConfiguration)
        {
            ThrowIfDisposed();
            RestoreSessionState(sessionConfiguration);
        }

        /// <summary>
        /// Restores the session identity, nonces and token policy from a
        /// snapshot. Accepts any <see cref="SessionState"/> so the state and
        /// configuration snapshots round-trip through the same code path.
        /// </summary>
        private void RestoreSessionState(SessionState sessionConfiguration)
        {
            ByteString serverCertificate = m_endpoint.Description?.ServerCertificate ?? default;
            m_sessionName = sessionConfiguration.SessionName ?? "SessionName";

            // The endpoint may carry the full server certificate chain
            // (leaf + issuers); only the leaf is the server certificate.
            Certificate? restoredServerCertificate = null;
            if (!serverCertificate.IsEmpty)
            {
                using CertificateCollection serverCertificateChain =
                    Utils.ParseCertificateChainBlob(serverCertificate, m_telemetry);
                if (serverCertificateChain.Count > 0)
                {
                    restoredServerCertificate = serverCertificateChain[0].AddRef();
                }
            }
            m_serverCertificate?.Dispose();
            m_serverCertificate = restoredServerCertificate;
            m_identity = sessionConfiguration.Identity ?? new UserIdentity();
            m_checkDomain = sessionConfiguration.CheckDomain;
            m_serverNonce = sessionConfiguration.ServerNonce;
            m_clientNonce = !sessionConfiguration.ClientNonce.IsNull
                ? sessionConfiguration.ClientNonce.ToArray()
                : null;
            m_userTokenSecurityPolicyUri = sessionConfiguration.UserIdentityTokenPolicy;
            m_eccServerEphemeralKey?.Dispose();
            if (sessionConfiguration.ServerEccEphemeralKey.Length > 0)
            {
                string? ephemeralKeyPolicyUri = !string.IsNullOrEmpty(m_userTokenSecurityPolicyUri)
                    ? m_userTokenSecurityPolicyUri
                    : m_endpoint.Description?.SecurityPolicyUri ?? SecurityPolicies.None;
                SecurityPolicyInfo? ephemeralKeyPolicy = m_securityPolicies.GetInfo(ephemeralKeyPolicyUri!);
                m_eccServerEphemeralKey = Nonce.CreateNonce(
                    ephemeralKeyPolicy!,
                    sessionConfiguration.ServerEccEphemeralKey.ToArray());
            }
            else
            {
                m_eccServerEphemeralKey = null;
            }

            lock (m_lock)
            {
                m_previousServerNonce = default;
                m_serverNonceHistory.Clear();
                if (!m_serverNonce.IsNull)
                {
                    m_serverNonceHistory.Add(ByteString.From(m_serverNonce.Span));
                }
                SessionCreated(
                    sessionConfiguration.SessionId,
                    sessionConfiguration.AuthenticationToken);
            }
            RaisePendingLifecycleEvents();
        }

        /// <inheritdoc/>
        public bool ApplySessionConfiguration(SessionConfiguration sessionConfiguration)
        {
            if (sessionConfiguration == null)
            {
                throw new ArgumentNullException(nameof(sessionConfiguration));
            }

            Restore(sessionConfiguration);
            return true;
        }

        /// <inheritdoc/>
        public SessionConfiguration SaveSessionConfiguration(Stream? stream = null)
        {
            Snapshot(out SessionConfiguration sessionConfiguration);
            if (stream != null)
            {
                IServiceMessageContext context = MessageContext
                    ?? throw new InvalidOperationException("Missing service message context");
                SnapshotCodec.SaveConfiguration(stream, context, sessionConfiguration);
            }
            return sessionConfiguration;
        }

        /// <inheritdoc/>
        public virtual void Save(
            Stream stream,
            IEnumerable<Subscription> subscriptions,
            IEnumerable<Type>? knownTypes = null)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            // Snapshot subscription state
            var subscriptionStates = new List<SubscriptionState>();
            foreach (Subscription subscription in subscriptions)
            {
                subscription.Snapshot(out SubscriptionState state);
                subscriptionStates.Add(state);
            }

            IServiceMessageContext context = MessageContext
                ?? throw new InvalidOperationException("Missing service message context");
            SnapshotCodec.SaveSubscriptions(
                stream,
                context.NamespaceUris.Count <= 1 ? m_restoredSubscriptionContext ?? context : context,
                subscriptionStates.ToArray());
        }

        /// <inheritdoc/>
        public virtual IEnumerable<Subscription> Load(
            Stream stream,
            bool transferSubscriptions = false,
            IEnumerable<Type>? knownTypes = null)
        {
            using Activity? activity = CachedActivitySource.StartActivity();

            IServiceMessageContext context = MessageContext
                ?? throw new InvalidOperationException("Missing service message context");
            ArrayOf<SubscriptionState> states = SnapshotCodec.LoadSubscriptions(
                stream,
                context.NamespaceUris.Count <= 1 ? m_restoredSubscriptionContext ?? context : context,
                out ServiceMessageContext restoredContext);
            var subscriptions = new SubscriptionCollection(states.Count);
            foreach (SubscriptionState savedState in states)
            {
                SubscriptionState state = savedState;
                if (!transferSubscriptions)
                {
                    // Persisted target identity is for adoption, not authority
                    // for a freshly created server item.
                    state = state with
                    {
                        MonitoredItems = state.MonitoredItems.ConvertAll(item => item with
                        {
                            ServerId = 0,
                            ResolvedNodeId = NodeId.Null
                        })
                    };
                }
                Subscription subscription = CreateSubscription(state);
                subscription.Restore(state);
                AddSubscription(subscription);
                subscriptions.Add(subscription);
            }
            m_restoredSubscriptionContext = restoredContext;
            return subscriptions;
        }

        /// <inheritdoc/>
        public override bool Equals(object? obj)
        {
            if (ReferenceEquals(this, obj))
            {
                return true;
            }

            if (obj is ISession session)
            {
                // Compare the configured endpoints: ISession.Endpoint is the
                // channel's EndpointDescription, which is never equal to a
                // ConfiguredEndpoint and throws once the channel is released.
                if (!m_endpoint.Equals(session.ConfiguredEndpoint))
                {
                    return false;
                }

                if (!m_sessionName.Equals(session.SessionName, StringComparison.Ordinal))
                {
                    return false;
                }

                if (!SessionId.Equals(session.SessionId))
                {
                    return false;
                }

                return true;
            }

            return false;
        }

        /// <inheritdoc/>
        public override int GetHashCode()
        {
            return HashCode.Combine(m_endpoint, m_sessionName, SessionId);
        }

        /// <summary>
        /// An overrideable version of a session clone which is used
        /// internally to create new subclassed clones from a Session class.
        /// </summary>
        public virtual Session CloneSession(ITransportChannel channel, bool copyEventHandlers)
        {
            return new Session(channel, this, copyEventHandlers);
        }

        /// <inheritdoc/>
        public Task OpenAsync(
            string sessionName,
            uint sessionTimeout,
            IUserIdentity identity,
            ArrayOf<string> preferredLocales,
            bool checkDomain,
            bool closeChannel,
            CancellationToken ct)
        {
            return OpenCoreAsync(
                this, sessionName, sessionTimeout, identity, preferredLocales, checkDomain, closeChannel, ct);
        }

        /// <inheritdoc/>
        public void RequireServerApplicationUri(string expectedApplicationUri)
        {
            if (string.IsNullOrWhiteSpace(expectedApplicationUri) ||
                !Uri.TryCreate(expectedApplicationUri, UriKind.Absolute, out _))
            {
                throw new ArgumentException(
                    "An absolute server application URI is required.",
                    nameof(expectedApplicationUri));
            }

            lock (m_lock)
            {
                if (string.Equals(
                    m_expectedServerApplicationUri,
                    expectedApplicationUri,
                    StringComparison.Ordinal))
                {
                    return;
                }

                if (m_expectedServerApplicationUri != null || m_openStarted || !SessionId.IsNull)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState,
                        "The expected server application URI must be configured before opening the session.");
                }

                m_expectedServerApplicationUri = expectedApplicationUri;
            }
        }

        /// <summary>
        /// Requires a certificate-authenticated peer for opening and subsequently recovering this session.
        /// </summary>
        internal void BindRedundantPeerIdentity(string expectedUri)
        {
            Volatile.Write(ref m_redundantPeerUri, expectedUri);
        }

        /// <summary>
        /// Gets the expected application URI retained across recovery on this peer.
        /// </summary>
        internal string? RedundantPeerUri => Volatile.Read(ref m_redundantPeerUri);

        /// <summary>
        /// Opens a short-lived peer session without loading tables, operation limits, or starting keep-alive.
        /// </summary>
        internal Task OpenForRedundancyProbeAsync(
            string sessionName,
            uint sessionTimeout,
            IUserIdentity identity,
            bool checkDomain,
            CancellationToken ct)
        {
            return OpenCoreAsync(
                this, sessionName, sessionTimeout, identity, default, checkDomain, closeChannel: false, ct,
                probeOnly: true);
        }

        private async Task OpenCoreAsync(
            SessionClient serviceClient,
            string sessionName,
            uint sessionTimeout,
            IUserIdentity identity,
            ArrayOf<string> preferredLocales,
            bool checkDomain,
            bool closeChannel,
            CancellationToken ct,
            ArrayOf<EndpointDescription> refreshedEndpoints = default,
            bool probeOnly = false,
            bool deferTypeLoad = false)
        {
            ThrowIfDisposed();
            using Activity? activity = CachedActivitySource.StartActivity();
            string? selectedApplicationUri = m_endpoint.Description.Server.ApplicationUri;
            string? expectedServerApplicationUri;
            lock (m_lock)
            {
                m_openStarted = true;
                expectedServerApplicationUri = RedundantPeerUri ?? m_expectedServerApplicationUri;
            }

            ArrayOf<EndpointDescription> discoveryServerEndpoints = refreshedEndpoints.IsEmpty
                ? m_endpoint.DiscoveryEndpoints
                : refreshedEndpoints;
            ArrayOf<string> discoveryProfileUris = default;
            if (discoveryServerEndpoints.IsEmpty &&
                ReferenceEquals(m_endpoint.Description, m_discoveryEndpointDescription))
            {
                // Explicit constructor metadata only belongs to that description,
                // not to an endpoint adopted by a later recreate or discovery.
                discoveryServerEndpoints = m_discoveryServerEndpoints;
                discoveryProfileUris = m_discoveryProfileUris;
            }
            discoveryServerEndpoints = discoveryServerEndpoints.ConvertAll(endpoint => CoreUtils.Clone(endpoint)!);

            uint maxMessageSize = (uint?)MessageContext?.MaxMessageSize ??
                throw ServiceResultException.Unexpected(
                    "Transport channel is null or does not have a message context");

            if (TransportChannel is ManagedTransportChannelLease lease)
            {
                // A session attaching to a shared channel that another caller
                // is still opening has no installed transport to read the
                // certificate from yet.
                await lease.Entry.WaitForTransportAsync(ct).ConfigureAwait(false);
                using ClientChannelCertificateSnapshot certificates = lease.Entry.SnapshotClientCertificate();
                CertificateEntry? replacement = BuildInstanceCertificateEntry(
                    certificates.Certificate,
                    certificates.Chain);
                CertificateEntry? previous = m_instanceCertificateEntry;
                m_instanceCertificateEntry = replacement;
                m_effectiveEndpoint = m_endpoint;
                previous?.Dispose();
            }

            ITransportChannel activeChannel = serviceClient.TransportChannel;
            ValidateRedundantPeer(activeChannel);

            // Load certificate and chain if not already loaded.
            await LoadInstanceCertificateAsync(false, ct).ConfigureAwait(false);

            OpenValidateIdentity(
                ref identity,
                out UserTokenPolicy identityPolicy,
                out string securityPolicyUri,
                out bool requireEncryption);

            // validate the server certificate /certificate chain.
            IUserIdentityTokenHandler identityToken = identity.TokenHandler.Copy();
            Certificate? serverCertificate = null;
            ByteString certificateData = m_endpoint.Description.ServerCertificate;

            if (certificateData.Length == 0 &&
                requireEncryption &&
                identity.TokenType is UserTokenType.UserName or UserTokenType.IssuedToken)
            {
                // an encrypted user token needs a validated server certificate.
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "The endpoint provides no server certificate to protect the user identity token.");
            }

            if (certificateData.Length > 0)
            {
                using CertificateCollection serverCertificateChain = Utils.ParseCertificateChainBlob(
                    certificateData,
                    m_telemetry);

                if (requireEncryption)
                {
                    ICertificateValidatorEx validator = m_configuration.CertificateManager;
                    CertificateValidationResult result = await validator
                        .ValidateAsync(serverCertificateChain, ct: ct)
                        .ConfigureAwait(false);
                    if (!result.IsValid)
                    {
                        throw new ServiceResultException(result.StatusCode);
                    }

                    // a disabled host name check reports a mismatch instead of
                    // skipping it silently (Part 4 §6.1.3).
                    if (serverCertificateChain.Count > 0)
                    {
                        validator.CheckServerDomain(
                            serverCertificateChain[0], m_endpoint, checkDomain, m_logger);
                    }
                    // save for reconnect
                    m_checkDomain = checkDomain;
                }

                if (serverCertificateChain.Count > 0)
                {
                    serverCertificate = serverCertificateChain[0].AddRef();
                }
            }

            // create a nonce.
            int length = m_configuration.SecurityConfiguration.NonceLength;
            m_clientNonce = Nonce.CreateRandomNonceData(length);
            var clientNonce = ByteString.From(m_clientNonce);

            // send the application instance certificate for the client.
            BuildCertificateData(
                out ByteString clientCertificateData,
                out ByteString clientCertificateChainData);

            var clientDescription = new ApplicationDescription
            {
                ApplicationUri = m_configuration.ApplicationUri,
                ApplicationName = LocalizedText.From(m_configuration.ApplicationName!),
                ApplicationType = ApplicationType.Client,
                ProductUri = m_configuration.ProductUri
            };

            if (sessionTimeout == 0)
            {
                sessionTimeout = (uint)m_configuration.ClientConfiguration!.DefaultSessionTimeout;
            }

            // select the security policy for the user token.
            RequestHeader requestHeader = CreateRequestHeaderPerUserTokenPolicy(
                identityPolicy.SecurityPolicyUri);

            bool successCreateSession = false;
            CreateSessionResponse? response = null;

            // if security none, first try to connect without certificate
            try
            {
                if (m_endpoint.Description.SecurityPolicyUri == SecurityPolicies.None)
                {
                    // first try to connect with client certificate NULL.
                    // The request header still has to be sent: the ECDH key is
                    // requested through its additionalHeader (Part 4 §7.1 /
                    // §7.15) and without it the server returns no ephemeral key
                    // for ECC user token encryption. Sending it is safe against
                    // a server that does not do ECC - Part 4 §7.32 says an
                    // application that does not understand an additional header
                    // should ignore it.
                    try
                    {
                        response = await serviceClient.CreateSessionAsync(
                            requestHeader,
                            clientDescription,
                            selectedApplicationUri,
                            m_endpoint.EndpointUrl!.ToString(),
                            sessionName,
                            clientNonce,
                            default,
                            sessionTimeout,
                            maxMessageSize,
                            ct).ConfigureAwait(false);

                        successCreateSession = true;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        m_logger.CreateSessionFailedClientCertificateNULL(ex);
                        successCreateSession = false;
                    }
                }

                if (!successCreateSession)
                {
                    response = await serviceClient.CreateSessionAsync(
                        requestHeader,
                        clientDescription,
                        selectedApplicationUri,
                        m_endpoint.EndpointUrl!.ToString(),
                        sessionName,
                        clientNonce,
                        clientCertificateChainData.IsEmpty ?
                            clientCertificateData :
                            clientCertificateChainData,
                        sessionTimeout,
                        maxMessageSize,
                        ct).ConfigureAwait(false);
                }
            }
            catch
            {
                serverCertificate?.Dispose();
                throw;
            }
            if (response is null || response.SessionId.IsNull)
            {
                serverCertificate?.Dispose();
                throw ServiceResultException.Unexpected(
                    "Create response returned null session id");
            }
            NodeId sessionId = response.SessionId;
            NodeId sessionCookie = response.AuthenticationToken;
            ByteString serverNonce = response.ServerNonce;
            ByteString serverCertificateData = response.ServerCertificate;
            SignatureData serverSignature = response.ServerSignature;
            ArrayOf<EndpointDescription> serverEndpoints = response.ServerEndpoints;

            if (IsServerSessionRetained)
            {
                // The response arrived after the bound server session was retained for another
                // owner. The new server session is not the retained one and nothing else can
                // reach it, so it is closed past the fence instead of being leaked.
                serverCertificate?.Dispose();
                await CloseLateServerSessionAsync(serviceClient, sessionId, sessionCookie).ConfigureAwait(false);
                throw ServiceResultException.Create(
                    StatusCodes.BadSessionClosed,
                    "The server session was retained for another owner.");
            }

            m_sessionTimeout = response.RevisedSessionTimeout;
            m_maxRequestMessageSize = response.MaxRequestMessageSize;

            // save session id.
            lock (m_lock)
            {
                // save session id and cookie in base
                SessionCreated(sessionId, sessionCookie);
            }
            RaisePendingLifecycleEvents();

            m_logger.RevisedSessionTimeoutValueSessionTimeout(m_sessionTimeout, SessionId);
            m_logger.MaxResponseMessageSizeValueMaxMessageSize(
                maxMessageSize,
                m_maxRequestMessageSize);

            // we need to call CloseSession if CreateSession was successful but some other exception is thrown
            try
            {
                // verify that the server returned the same instance certificate.
                ValidateServerCertificateData(serverCertificateData);

                EndpointDescription authenticatedEndpoint = ValidateServerEndpoints(
                    serverEndpoints,
                    discoveryServerEndpoints,
                    discoveryProfileUris,
                    expectedServerApplicationUri);
                if (!authenticatedEndpoint.UserIdentityTokens.Contains(
                    policy => AreEquivalentUserTokenPolicies(policy, identityPolicy)))
                {
                    // PolicyIds are server-assigned and need not survive a server
                    // restart, so a recreate against a restarted server can see the
                    // same policy under a new id. Adopt it as long as every security
                    // relevant field still matches; anything else is a downgrade.
                    UserTokenPolicy renumberedPolicy = FindRenumberedUserTokenPolicy(
                        authenticatedEndpoint.UserIdentityTokens, identityPolicy) ??
                        throw new ServiceResultException(
                            StatusCodes.BadSecurityChecksFailed,
                            "The server returned a different security policy for the selected user identity token.");
                    identityPolicy = renumberedPolicy;
                    identityToken.UpdatePolicy(renumberedPolicy);
                    identity.TokenHandler.UpdatePolicy(renumberedPolicy);
                }
                UpdateDescription(m_endpoint.Description, authenticatedEndpoint);

                ValidateServerCertificateApplicationUri(serverCertificate, m_endpoint);

                ValidateServerSignature(
                    activeChannel,
                    serverCertificate,
                    serverSignature,
                    clientCertificateData,
                    clientCertificateChainData,
                    m_clientNonce,
                    serverNonce);
                ValidateRedundantPeer(activeChannel);

                // The nonce returned by CreateSession belongs to a brand-new
                // server-side Session, so it is validated as a new nonce
                // (isNewNonce defaults to true) and recorded in the reuse history.
                // The lifetime history is only pre-seeded with the current nonce by
                // Restore(); that seeded nonce is re-checked exclusively through the
                // reactivation/reconnect paths, which pass isNewNonce:false and so
                // never raise a false Bad_NonceInvalid for the nonce being reused as
                // the activation signature input.
                ValidateServerNonce(
                    serverNonce,
                    m_serverNonce,
                    m_endpoint.Description.SecurityMode);

                //  process additional header
                ProcessResponseAdditionalHeader(response.ResponseHeader, serverCertificate);

                // create the client signature.
                SecurityPolicyInfo? securityPolicy = m_securityPolicies.GetInfo(securityPolicyUri);

                // create the client signature.
                byte[] dataToSign = securityPolicy!.GetClientSignatureData(
                    activeChannel.ChannelThumbprint,
                    serverNonce.ToArray(),
                    serverCertificate?.RawData,
                    activeChannel.ServerChannelCertificate,
                    activeChannel.ClientChannelCertificate,
                    m_clientNonce ?? []);

                SignatureData clientSignature = m_securityPolicies.CreateSignatureData(
                    securityPolicyUri,
                    m_instanceCertificateEntry?.Certificate!,
                    dataToSign);

                // select the security policy for the user token.
                string tokenSecurityPolicyUri = ValidateIssuedTokenPolicy(
                    identity,
                    identityPolicy,
                    m_endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None,
                    m_endpoint.Description.SecurityMode,
                    m_securityPolicies);

                // remember the policy actually used to encrypt the user token
                m_userTokenSecurityPolicyUri = tokenSecurityPolicyUri;

                SignatureData? userTokenSignature = null;

                if (identityToken.Token is X509IdentityToken)
                {
                    // sign data with user token, using the user token policy (OPC 10000-4 6.1.8).
                    dataToSign = GetUserTokenPolicyInfo(tokenSecurityPolicyUri, securityPolicy)
                        .GetUserTokenSignatureData(
                            activeChannel.ChannelThumbprint,
                            serverNonce.ToArray(),
                            serverCertificate?.RawData,
                            activeChannel.ServerChannelCertificate,
                            m_instanceCertificateEntry?.Certificate.RawData,
                            activeChannel.ClientChannelCertificate,
                            m_clientNonce ?? [],
                            m_endpoint.Description.SecurityMode);

                    userTokenSignature = await identityToken.SignAsync(
                        dataToSign,
                        tokenSecurityPolicyUri,
                        ct).ConfigureAwait(false);
                }
                else
                {
                    // encrypt token.
                    await identityToken.EncryptAsync(
                        serverCertificate!,
                        serverNonce.ToArray(),
                        tokenSecurityPolicyUri,
                        MessageContext,
                        m_eccServerEphemeralKey,
                        m_instanceCertificateEntry?.Certificate,
                        m_instanceCertificateEntry?.IssuerChain,
                        m_endpoint.Description.SecurityMode != MessageSecurityMode.None,
                        ct).ConfigureAwait(false);
                }

                // copy the preferred locales if provided.
                if (preferredLocales.Count > 0)
                {
                    m_preferredLocales = preferredLocales;
                }

                RequestHeader? header = CreateRequestHeaderForActivateSession(tokenSecurityPolicyUri!);

                // activate session.
                ByteString activationRequestNonce = serverNonce;
                ActivateSessionResponse activateResponse = await serviceClient.ActivateSessionAsync(
                    header,
                    clientSignature,
                    [],
                    m_preferredLocales,
                    new ExtensionObject(identityToken.Token),
                    userTokenSignature,
                    ct)
                .ConfigureAwait(false);

                serverNonce = activateResponse.ServerNonce;
                ValidateServerNonce(
                    serverNonce,
                    activationRequestNonce,
                    m_endpoint.Description.SecurityMode);

                //  process additional header
                ProcessResponseAdditionalHeader(activateResponse.ResponseHeader, serverCertificate);
                ArrayOf<StatusCode> certificateResults = activateResponse.Results;
                ArrayOf<DiagnosticInfo> certificateDiagnosticInfos = activateResponse.DiagnosticInfos;

                for (int i = 0; i < certificateResults.Count; i++)
                {
                    m_logger.ActivateSessionResultIndexResult(
                        i,
                        certificateResults[i],
                        SessionId);
                }

                if (!probeOnly)
                {
                    await FetchNamespaceTablesAsync(serviceClient, ct).ConfigureAwait(false);
                }

                lock (m_lock)
                {
                    // save nonces.
                    m_sessionName = sessionName;
                    m_identity = identity;
                    m_previousServerNonce = activationRequestNonce;
                    m_serverNonce = serverNonce;
                    m_sessionClientCertificate = ByteString.From(clientCertificateData.Span);
                    m_serverCertificate?.Dispose();
                    m_serverCertificate = serverCertificate;

                    // update system context.
                    m_systemContext.PreferredLocales = m_preferredLocales;
                    m_systemContext.SessionId = SessionId;
                    m_systemContext.UserIdentity = identity;
                }

                if (probeOnly)
                {
                    return;
                }

                // fetch operation limits
                await FetchOperationLimitsAsync(serviceClient, ct).ConfigureAwait(false);

                if (!deferTypeLoad)
                {
                    await InitializeComplexTypesAsync(this, ct).ConfigureAwait(false);
                }

                // start keep alive thread.
                await StartKeepAliveTimerAsync().ConfigureAwait(false);

                // raise event that session configuration changed.
                IndicateSessionConfigurationChanged();
            }
            catch (Exception ex)
            {
                m_logger.FailedActivateSessionClosing(ex);

                try
                {
                    // A cancelled open must not wait for a Server that no longer answers,
                    // also when it is cancelled while this waits already.
                    using var closeTimeout = new CancellationTokenSource();
                    using CancellationTokenRegistration cancelled = ct.Register(
                        static state => ((CancellationTokenSource)state!).CancelAfter(s_cancelledOpenCloseTimeout),
                        closeTimeout);
                    if (IsServerSessionRetained)
                    {
                        // The fence blocks the regular close, but this attempt created the
                        // server session, which is not the retained one.
                        await CloseLateServerSessionAsync(
                            serviceClient, sessionId, sessionCookie, closeTimeout.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await serviceClient.CloseSessionAsync(
                            null, false, closeTimeout.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception e)
                {
                    m_logger.CleanupCloseSessionAsyncCloseChannelAsyncRaisedException(e);
                }
                finally
                {
                    lock (m_lock)
                    {
                        SessionCreated(default, default);
                    }
                    RaisePendingLifecycleEvents();
                }
                if (closeChannel)
                {
                    await CloseChannelAsync(CancellationToken.None).ConfigureAwait(false);
                }
                serverCertificate?.Dispose();
                throw;
            }
        }

        /// <inheritdoc/>
        public Task ChangePreferredLocalesAsync(
            ArrayOf<string> preferredLocales,
            CancellationToken ct)
        {
            return UpdateSessionAsync(Identity, preferredLocales, ct);
        }

        /// <summary>
        /// Refreshes the current user identity by asking a provider for a
        /// fresh token and reactivating the existing session with the
        /// current server nonce.
        /// </summary>
        /// <param name="provider">The provider that materializes the new identity.</param>
        /// <param name="overrideUserTokenPolicyUri">
        /// When non-null, forces selection to the user-token policy with this
        /// <see cref="UserTokenPolicy.SecurityPolicyUri"/> and renews any
        /// existing ECC ephemeral key for the new policy. Use this to switch
        /// user-token policies mid-session; pass <see langword="null"/> to let
        /// the selector pin to the policy of the currently-bound ephemeral key.
        /// </param>
        /// <param name="ct">A cancellation token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException">
        /// <c>BadIdentityTokenRejected</c> when no offered policy can be
        /// satisfied by the provider (including the case where
        /// <paramref name="overrideUserTokenPolicyUri"/> is not in the
        /// endpoint's offered <see cref="UserTokenPolicy"/> list), or
        /// <c>BadIdentityChangeNotSupported</c> when the server refuses
        /// user-identity changes on an active session.
        /// </exception>
        public async ValueTask UpdateIdentityAsync(
            IClientIdentityProvider provider,
            string? overrideUserTokenPolicyUri = null,
            CancellationToken ct = default)
        {
            if (provider == null)
            {
                throw new ArgumentNullException(nameof(provider));
            }

            ThrowIfDisposed();
            using Activity? activity = CachedActivitySource.StartActivity();

            await AcquireIdentityUpdateLockAsync(ct).ConfigureAwait(false);
            CancellationTokenSource lockHolder = EnterReconnectLockHolder(ct);
            CancellationToken operationCt = lockHolder.Token;
            try
            {
                IdentitySelectionContext context;
                lock (m_lock)
                {
                    if (!Connected)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadInvalidState,
                            "Not connected to server.");
                    }

                    if (overrideUserTokenPolicyUri != null)
                    {
                        // A null override means "use the default
                        // selection logic". A non-null override must
                        // be a non-whitespace string that is in the
                        // endpoint's offered policies; we reject
                        // whitespace-only / empty strings up-front so
                        // a buggy caller fails fast rather than
                        // silently falling through to the default
                        // selector (CR/SR 3.5).
                        if (string.IsNullOrWhiteSpace(overrideUserTokenPolicyUri))
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadIdentityTokenRejected,
                                "OverrideUserTokenPolicyUriNotOffered (override is empty or whitespace).");
                        }
                        if (!IsUserTokenPolicyUriOffered(overrideUserTokenPolicyUri))
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadIdentityTokenRejected,
                                "OverrideUserTokenPolicyUriNotOffered " +
                                "(override '{0}' is not advertised by the endpoint).",
                                overrideUserTokenPolicyUri);
                        }
                    }

                    bool hasOverride = !string.IsNullOrEmpty(overrideUserTokenPolicyUri);
                    // Pin only when there's actually a bound ephemeral
                    // key; an override request bypasses pinning (the
                    // caller is explicitly asking for a new policy; a key
                    // for it is requested before the new identity is
                    // activated when the token must be encrypted with it).
                    string? boundEphemeralUri =
                        !hasOverride && m_eccServerEphemeralKey != null
                            ? m_userTokenSecurityPolicyUri
                            : null;

                    context = CreateIdentitySelectionContext(
                        m_configuration,
                        m_endpoint.Description,
                        MessageContext,
                        m_instanceCertificateEntry?.Certificate,
                        m_securityPolicies,
                        overrideUserTokenPolicyUri,
                        boundEphemeralUri);
                }

                IUserIdentity identity = await provider.AcquireIdentityAsync(context, operationCt)
                    .ConfigureAwait(false);

                if (identity.TokenType == UserTokenType.IssuedToken)
                {
                    string channelPolicyUri =
                        m_endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None;
                    UserTokenPolicy? selectedPolicy =
                        m_endpoint.Description.FindUserTokenPolicy(
                            identity.TokenHandler.Token.PolicyId!,
                            channelPolicyUri) ??
                        m_endpoint.Description.FindUserTokenPolicy(
                            identity.TokenType,
                            identity.IssuedTokenType,
                            channelPolicyUri) ??
                        throw ServiceResultException.Create(
                            StatusCodes.BadIdentityTokenInvalid,
                            "Endpoint does not support the user identity type provided.");

                    ValidateIssuedTokenPolicy(
                        identity,
                        selectedPolicy,
                        channelPolicyUri,
                        m_endpoint.Description.SecurityMode,
                        m_securityPolicies);
                }

                // The selector lets a policy with an empty SecurityPolicyUri
                // through, as it inherits the channel policy. When the
                // override itself cannot be satisfied (for example an ECC
                // policy whose curve the instance certificate does not
                // match) that fallback would silently encrypt the token
                // under the channel policy instead, and against an
                // EphemeralKey fetched for a different policy. Refuse it
                // before any key is fetched or state is committed.
                if (!string.IsNullOrEmpty(overrideUserTokenPolicyUri))
                {
                    string? selectedPolicyUri = GetEffectiveTokenPolicyUri(identity);
                    if (!string.Equals(
                        selectedPolicyUri,
                        overrideUserTokenPolicyUri,
                        StringComparison.Ordinal))
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadIdentityTokenRejected,
                            "OverrideUserTokenPolicyUriNotSatisfiable (no offered policy for " +
                            "'{0}' can be satisfied; the selected policy uses '{1}').",
                            overrideUserTokenPolicyUri,
                            selectedPolicyUri ?? "<unknown>");
                    }
                }

                string? previousPolicyUri = null;
                Nonce? previousEphemeralKey = null;
                bool overrideCommitted = false;
                bool keyBoundToOverride = false;
                bool fetchEphemeralKey = false;
                if (!string.IsNullOrEmpty(overrideUserTokenPolicyUri))
                {
                    string? originalPolicyUri;
                    lock (m_lock)
                    {
                        originalPolicyUri = m_userTokenSecurityPolicyUri;
                        keyBoundToOverride = m_eccServerEphemeralKey != null &&
                            string.Equals(
                                m_userTokenSecurityPolicyUri,
                                overrideUserTokenPolicyUri,
                                StringComparison.Ordinal);
                    }

                    // Part 6 6.8.2: a token encrypted for an ECC policy needs
                    // the EphemeralKey the server returned for exactly that
                    // policy, and the server only returns it in an activation
                    // response that asked for it (ECDHPolicyUri). Obtain the
                    // key first by reactivating the current identity, then
                    // activate the new identity with it below.
                    fetchEphemeralKey = !keyBoundToOverride &&
                        RequiresEphemeralKey(overrideUserTokenPolicyUri!, identity);
                    if (fetchEphemeralKey)
                    {
                        // The fetch replaces (and disposes) the key of the
                        // current identity: park a copy so a failed activation
                        // of the new identity can fall back to it below.
#pragma warning disable CA2000 // disposed on success, restored into the session on failure
                        previousEphemeralKey = CopyEphemeralKey(originalPolicyUri);
#pragma warning restore CA2000
                        try
                        {
                            await RequestEphemeralKeyAsync(
                                overrideUserTokenPolicyUri!,
                                originalPolicyUri,
                                operationCt).ConfigureAwait(false);
                        }
                        catch
                        {
                            lock (m_lock)
                            {
                                if (m_eccServerEphemeralKey == null)
                                {
                                    m_eccServerEphemeralKey = previousEphemeralKey;
                                    previousEphemeralKey = null;
                                }
                            }
                            previousEphemeralKey?.Dispose();
                            throw;
                        }
                    }

                    // Commit override state ONLY after the new identity
                    // has been materialised — if AcquireIdentityAsync
                    // threw (cert load failure, policy mismatch, etc.)
                    // the previous ephemeral key + URI must remain
                    // intact so the existing identity stays usable.
                    // The key is parked rather than disposed: it is only
                    // ever renewed by a successful activation response, so
                    // a failed override would otherwise leave the previous
                    // identity without the key its next encryption needs.
                    // A key that was just fetched for (or already belongs
                    // to) the override policy stays in place: the new
                    // identity is encrypted with it. The previous key was
                    // parked as a copy before the fetch replaced it.
                    lock (m_lock)
                    {
                        previousPolicyUri = fetchEphemeralKey
                            ? originalPolicyUri
                            : m_userTokenSecurityPolicyUri;
                        if (!fetchEphemeralKey && !keyBoundToOverride)
                        {
                            previousEphemeralKey = m_eccServerEphemeralKey;
                            m_eccServerEphemeralKey = null;
                        }
                        m_userTokenSecurityPolicyUri = overrideUserTokenPolicyUri;
                    }
                    overrideCommitted = true;

                    // Auditable security event (CR/SR 1.10, SR 2.8):
                    // the user-token policy in effect for the active
                    // session has changed at the client's request.
                    m_logger.SessionSessionIdSwitchedUserTokenPolicy(
                        SessionId,
                        previousPolicyUri ?? "<none>",
                        overrideUserTokenPolicyUri);
                }

                try
                {
                    await UpdateSessionAsync(identity, default, operationCt).ConfigureAwait(false);
                    previousEphemeralKey?.Dispose();
                }
                catch when (overrideCommitted)
                {
                    // The server did not accept the new identity, so the old
                    // one stays active. Put the token policy and the ephemeral
                    // key back so reconnects keep encrypting it with the policy
                    // and key it was issued for. A key that already belonged to
                    // the override policy is still the server's current one.
                    // So is a key fetched for the override: the server only
                    // accepts the key of its latest activation response, so it
                    // is kept (with its policy) when the old identity can be
                    // encrypted under that policy. Otherwise the parked key is
                    // the best that is left.
                    lock (m_lock)
                    {
                        if (fetchEphemeralKey &&
                            m_eccServerEphemeralKey != null &&
                            m_identity != null &&
                            m_endpoint.Description.FindUserTokenPolicy(
                                m_identity.TokenType,
                                m_identity.IssuedTokenType,
                                overrideUserTokenPolicyUri!) != null)
                        {
                            previousEphemeralKey?.Dispose();
                        }
                        else
                        {
                            m_userTokenSecurityPolicyUri = previousPolicyUri;
                            if (!keyBoundToOverride)
                            {
                                m_eccServerEphemeralKey?.Dispose();
                                m_eccServerEphemeralKey = previousEphemeralKey;
                            }
                        }
                    }
                    throw;
                }
            }
            catch (ServiceResultException ex)
                when (ex.StatusCode == StatusCodes.BadIdentityChangeNotSupported)
            {
                m_logger.ServerRejectedSessionIdentityChangeSessionId(
                    ex,
                    SessionId);
                throw;
            }
            catch (OperationCanceledException) when (IsInterruptedByChannelRecovery(lockHolder, ct))
            {
                throw InterruptedByChannelRecovery();
            }
            finally
            {
                ExitReconnectLockHolder(lockHolder);
                Reconnecting = false;
                m_reconnectLock.Release();
            }
        }

        /// <summary>
        /// Registers the caller as holder of <see cref="m_reconnectLock"/> for an
        /// operation that sends requests while holding it. A channel-manager
        /// reconnect of this session waits for that lock, and the managed
        /// channel only becomes Ready again once the reconnect returned, so a
        /// holder waiting for Ready would deadlock with it. The reconnect
        /// therefore cancels the holder (see <see cref="BeginReconnectLockInterruption"/>).
        /// </summary>
        private CancellationTokenSource EnterReconnectLockHolder(CancellationToken ct)
        {
            var holder = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Interlocked.Exchange(ref m_reconnectLockHolder, holder);

            // An operation that was queued on the lock behind the interrupted
            // holder takes it while the channel recovery still waits for it:
            // interrupt it right away instead of deadlocking again.
            if (Volatile.Read(ref m_reconnectLockInterrupts) != 0)
            {
                holder.Cancel();
            }
            return holder;
        }

        private void ExitReconnectLockHolder(CancellationTokenSource holder)
        {
            Interlocked.CompareExchange(ref m_reconnectLockHolder, null, holder);
            holder.Dispose();
        }

        /// <summary>
        /// Interrupts the operation currently holding <see cref="m_reconnectLock"/>
        /// across network I/O, and every operation that takes the lock until
        /// <see cref="EndReconnectLockInterruption"/>, so a channel-manager
        /// reconnect can take the lock.
        /// </summary>
        private void BeginReconnectLockInterruption()
        {
            Interlocked.Increment(ref m_reconnectLockInterrupts);
            CancellationTokenSource? holder = Volatile.Read(ref m_reconnectLockHolder);
            if (holder == null)
            {
                return;
            }
            try
            {
                holder.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The holder finished in the meantime.
            }
        }

        /// <summary>
        /// Ends an interruption started by <see cref="BeginReconnectLockInterruption"/>
        /// once the channel-manager reconnect no longer needs the lock.
        /// </summary>
        private void EndReconnectLockInterruption()
        {
            Interlocked.Decrement(ref m_reconnectLockInterrupts);
        }

        private static bool IsInterruptedByChannelRecovery(
            CancellationTokenSource holder,
            CancellationToken ct)
        {
            return holder.IsCancellationRequested && !ct.IsCancellationRequested;
        }

        private static ServiceResultException InterruptedByChannelRecovery()
        {
            return ServiceResultException.Create(
                StatusCodes.BadSecureChannelClosed,
                "The operation was interrupted because the channel is being recovered.");
        }

        private async Task AcquireIdentityUpdateLockAsync(CancellationToken ct)
        {
            while (true)
            {
                await m_reconnectLock.WaitAsync(ct).ConfigureAwait(false);
                if (!Reconnecting)
                {
                    Reconnecting = true;
                    return;
                }

                m_reconnectLock.Release();
                await m_timeProvider.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Whether activating <paramref name="identity"/> under the user-token
        /// policy <paramref name="policyUri"/> encrypts the token with a server
        /// ephemeral key (ECC policies, UserName and IssuedToken tokens).
        /// </summary>
        private bool RequiresEphemeralKey(string policyUri, IUserIdentity identity)
        {
            if (identity.TokenType is not (UserTokenType.UserName or UserTokenType.IssuedToken))
            {
                return false;
            }
            SecurityPolicyInfo? policy = m_securityPolicies.GetInfo(policyUri);
            return policy != null && policy.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None;
        }

        /// <summary>
        /// Copies the current server ephemeral key, which belongs to the
        /// user-token policy <paramref name="policyUri"/>, or returns
        /// <c>null</c> when there is none.
        /// </summary>
        private Nonce? CopyEphemeralKey(string? policyUri)
        {
            byte[]? data;
            lock (m_lock)
            {
                data = m_eccServerEphemeralKey?.Data;
            }
            if (data == null || string.IsNullOrEmpty(policyUri))
            {
                return null;
            }
            SecurityPolicyInfo? policy = m_securityPolicies.GetInfo(policyUri!);
            return policy == null ? null : Nonce.CreateNonce(policy, [.. data]);
        }

        /// <summary>
        /// Reactivates the session with the currently active identity and asks
        /// the server for an ephemeral key for <paramref name="policyUri"/>
        /// (Part 6 6.8.2), so a following activation can encrypt a new
        /// identity for that policy. The caller holds the reconnect lock.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The server did not return an ephemeral key for the policy.
        /// </exception>
        private async Task RequestEphemeralKeyAsync(
            string policyUri,
            string? currentPolicyUri,
            CancellationToken ct)
        {
            ByteString serverNonce;
            ArrayOf<string> preferredLocales;
            IUserIdentity? currentIdentity;
            Nonce? currentKey;
            lock (m_lock)
            {
                serverNonce = m_serverNonce;
                preferredLocales = m_preferredLocales;
                currentIdentity = m_identity;
                currentKey = m_eccServerEphemeralKey;
            }

            await ReactivateExistingSessionAsync(
                currentIdentity,
                preferredLocales,
                serverNonce,
                ct,
                ephemeralKeyPolicyUri: policyUri).ConfigureAwait(false);

            lock (m_lock)
            {
                if (m_eccServerEphemeralKey == null ||
                    ReferenceEquals(m_eccServerEphemeralKey, currentKey))
                {
                    // Keep the current identity's policy with its key.
                    m_userTokenSecurityPolicyUri = currentPolicyUri;
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityPolicyRejected,
                        "The server did not provide an ephemeral key for user token policy '{0}'.",
                        policyUri);
                }
            }
        }

        /// <summary>
        /// The security policy the token of <paramref name="identity"/> is
        /// protected with: its user-token policy's SecurityPolicyUri, or the
        /// channel policy when that is empty.
        /// </summary>
        private string? GetEffectiveTokenPolicyUri(IUserIdentity identity)
        {
            string? policyId = identity.TokenHandler.Token.PolicyId;
            ArrayOf<UserTokenPolicy> offered = m_endpoint.Description.UserIdentityTokens;
            for (int i = 0; i < offered.Count; i++)
            {
                UserTokenPolicy? policy = offered[i];
                if (policy != null && string.Equals(policy.PolicyId, policyId, StringComparison.Ordinal))
                {
                    return string.IsNullOrEmpty(policy.SecurityPolicyUri)
                        ? m_endpoint.Description.SecurityPolicyUri
                        : policy.SecurityPolicyUri;
                }
            }
            return null;
        }

        /// <summary>
        /// Returns <see langword="true"/> when the current endpoint
        /// advertises at least one <see cref="UserTokenPolicy"/> whose
        /// <see cref="UserTokenPolicy.SecurityPolicyUri"/> matches
        /// <paramref name="securityPolicyUri"/> (case-sensitive,
        /// ordinal).
        /// </summary>
        private bool IsUserTokenPolicyUriOffered(string securityPolicyUri)
        {
            ArrayOf<UserTokenPolicy> offered = m_endpoint.Description.UserIdentityTokens;
            for (int i = 0; i < offered.Count; i++)
            {
                if (string.Equals(
                        offered[i]?.SecurityPolicyUri,
                        securityPolicyUri,
                        StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        /// <inheritdoc/>
        public async Task UpdateSessionAsync(
            IUserIdentity? identity,
            ArrayOf<string> preferredLocales,
            CancellationToken ct = default)
        {
            ThrowIfDisposed();
            using Activity? activity = CachedActivitySource.StartActivity();
            ByteString serverNonce = default;

            lock (m_lock)
            {
                // check connection state.
                if (!Connected)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState,
                        "Not connected to server.");
                }

                // get current nonce.
                serverNonce = m_serverNonce;
                preferredLocales = preferredLocales.IsEmpty ?
                    m_preferredLocales :
                    preferredLocales;
            }

            await ReactivateExistingSessionAsync(identity, preferredLocales, serverNonce, ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Re-activates the existing server-side session on the current
        /// transport channel, reusing the stored authentication token and the
        /// supplied server nonce (it does not call CreateSession). Shared by
        /// <see cref="UpdateSessionAsync"/> and the token-reuse failover path
        /// in <see cref="RecreateInPlaceCoreAsync"/>.
        /// </summary>
        /// <param name="identity">The user identity to activate with.</param>
        /// <param name="preferredLocales">The preferred locales.</param>
        /// <param name="serverNonce">
        /// The last server nonce the client holds; the activation signature is
        /// computed over it and the current channel.
        /// </param>
        /// <param name="ct">A cancellation token.</param>
        /// <param name="recoveryClient">An optional client bound to this recovery callback's send channel.</param>
        /// <param name="ephemeralKeyPolicyUri">
        /// When set, the ephemeral key is requested for this user-token policy
        /// instead of the policy the identity is encrypted with, and that
        /// policy stays in effect afterwards (it owns the returned key).
        /// </param>
        /// <exception cref="ServiceResultException"></exception>
        private async Task ReactivateExistingSessionAsync(
            IUserIdentity? identity,
            ArrayOf<string> preferredLocales,
            ByteString serverNonce,
            CancellationToken ct,
            SessionClient? recoveryClient = null,
            string? ephemeralKeyPolicyUri = null)
        {
            ITransportChannel activeChannel = recoveryClient?.TransportChannel ?? TransportChannel;
            ValidateRedundantPeer(activeChannel);

            // get the identity token.
            string securityPolicyUri =
                m_endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None;
            MessageSecurityRules.ThrowIfMismatch(
                m_endpoint.Description.SecurityMode,
                securityPolicyUri);
            SecurityPolicyInfo? securityPolicy = m_securityPolicies.GetInfo(securityPolicyUri);

            // create the client signature.
            byte[] dataToSign = securityPolicy!.GetClientSignatureData(
                activeChannel.ChannelThumbprint,
                serverNonce.ToArray(),
                m_serverCertificate?.RawData,
                activeChannel.ServerChannelCertificate,
                activeChannel.ClientChannelCertificate,
                m_clientNonce ?? []);

            SignatureData clientSignature = m_securityPolicies.CreateSignatureData(
                securityPolicyUri,
                m_instanceCertificateEntry?.Certificate!,
                dataToSign);

            // choose a default token.
            identity ??= new UserIdentity();

            // check that the user identity is supported by the endpoint.
            UserTokenPolicy? identityPolicy =
                m_endpoint.Description.FindUserTokenPolicy(
                    identity.TokenHandler.Token.PolicyId!,
                    securityPolicyUri) ??
                m_endpoint.Description.FindUserTokenPolicy(
                    identity.TokenType,
                    identity.IssuedTokenType,
                    securityPolicyUri)
                    ?? throw ServiceResultException.Create(
                    StatusCodes.BadIdentityTokenInvalid,
                    "Endpoint does not support the user identity type provided.");

            // select the security policy for the user token.
            string tokenSecurityPolicyUri = ValidateIssuedTokenPolicy(
                identity,
                identityPolicy,
                securityPolicyUri,
                m_endpoint.Description.SecurityMode,
                m_securityPolicies);

            bool requireEncryption = tokenSecurityPolicyUri != SecurityPolicies.None;

            EnsureUnencryptedUserNameTokenAllowed(identity, tokenSecurityPolicyUri);

            // validate the server certificate before encrypting tokens.
            if (m_serverCertificate != null &&
                requireEncryption &&
                identity.TokenType != UserTokenType.Anonymous)
            {
                ICertificateValidatorEx validator = m_configuration.CertificateManager;
                CertificateValidationResult result = await validator
                    .ValidateAsync(m_serverCertificate, ct: ct)
                    .ConfigureAwait(false);
                if (!result.IsValid)
                {
                    throw new ServiceResultException(result.StatusCode);
                }
            }

            // validate server nonce and security parameters for user identity.
            ValidateServerNonce(
                serverNonce,
                m_previousServerNonce,
                m_endpoint.Description.SecurityMode,
                isNewNonce: false);

            // sign/encrypt with a disposable token handler copy to avoid mutating stored credentials.
            IUserIdentityTokenHandler identityToken = identity.TokenHandler.Copy();
            identityToken.UpdatePolicy(identityPolicy);

            SignatureData? userTokenSignature = null;

            if (identityToken.Token is X509IdentityToken)
            {
                dataToSign = GetUserTokenPolicyInfo(tokenSecurityPolicyUri, securityPolicy)
                    .GetUserTokenSignatureData(
                        activeChannel.ChannelThumbprint,
                        serverNonce.ToArray(),
                        m_serverCertificate?.RawData,
                        activeChannel.ServerChannelCertificate,
                        m_instanceCertificateEntry?.Certificate.RawData,
                        activeChannel.ClientChannelCertificate,
                        m_clientNonce ?? [],
                        m_endpoint.Description.SecurityMode);

                userTokenSignature = await identityToken.SignAsync(
                    dataToSign,
                    tokenSecurityPolicyUri,
                    ct).ConfigureAwait(false);
            }
            else
            {
                // encrypt token.
                await identityToken.EncryptAsync(
                    m_serverCertificate!,
                    serverNonce.ToArray(),
                    tokenSecurityPolicyUri,
                    MessageContext,
                    m_eccServerEphemeralKey,
                    m_instanceCertificateEntry?.Certificate,
                    m_instanceCertificateEntry?.IssuerChain,
                    m_endpoint.Description.SecurityMode != MessageSecurityMode.None,
                    ct).ConfigureAwait(false);
            }

            // The policy has to be in effect while the response is processed
            // (the ECDH key in the response header is verified against it), but
            // it must not outlive a failed activation: the previously active
            // identity is still the one the server accepts in that case.
            string? previousUserTokenSecurityPolicyUri = m_userTokenSecurityPolicyUri;
            string keyPolicyUri = ephemeralKeyPolicyUri ?? tokenSecurityPolicyUri;
            m_userTokenSecurityPolicyUri = keyPolicyUri;

            ActivateSessionResponse response;
            ByteString activationRequestNonce = serverNonce;
            try
            {
                RequestHeader? requestHeader = CreateRequestHeaderForActivateSession(
                    keyPolicyUri);

                response = await (recoveryClient ?? this).ActivateSessionAsync(
                    requestHeader,
                    clientSignature,
                    [],
                    preferredLocales,
                    new ExtensionObject(identityToken.Token),
                    userTokenSignature,
                    ct).ConfigureAwait(false);

                serverNonce = response.ServerNonce;
                ValidateServerNonce(
                    serverNonce,
                    activationRequestNonce,
                    m_endpoint.Description.SecurityMode);

                ProcessResponseAdditionalHeader(response.ResponseHeader, m_serverCertificate);
            }
            catch
            {
                m_userTokenSecurityPolicyUri = previousUserTokenSecurityPolicyUri;
                throw;
            }

            // save nonce and new values.
            lock (m_lock)
            {
                if (identity != null)
                {
                    m_identity = identity;
                }

                m_previousServerNonce = activationRequestNonce;
                m_serverNonce = serverNonce;
                m_preferredLocales = preferredLocales;

                // update system context.
                m_systemContext.PreferredLocales = m_preferredLocales;
                m_systemContext.SessionId = SessionId;
                m_systemContext.UserIdentity = identity;
            }

            RetireComplexTypes();
            ValueRefreshManager?.RecoverRetiredNotifications();
            IndicateSessionConfigurationChanged();
        }

        /// <inheritdoc/>
        public async Task<bool> RemoveSubscriptionAsync(
            Subscription subscription,
            CancellationToken ct = default)
        {
            ThrowIfDisposed();
            using Activity? activity = CachedActivitySource.StartActivity();
            if (subscription == null)
            {
                throw new ArgumentNullException(nameof(subscription));
            }

            ComplexTypeDeliveryException? deliveryError = null;
            if (subscription.Created)
            {
                try
                {
                    await subscription.DeleteAsync(false, ct).ConfigureAwait(false);
                }
                catch (ComplexTypeDeliveryException ex) when (ex.Response is DeleteSubscriptionsResponse received &&
                    received.Results.Count == 1 &&
                    StatusCode.IsNotBad(received.Results[0]))
                {
                    deliveryError = ex;
                }
            }

            lock (m_lock)
            {
                if (!m_subscriptions.Remove(subscription))
                {
                    return false;
                }

                subscription.Session = null;
            }

            m_SubscriptionsChanged?.Invoke(this, EventArgs.Empty);

            deliveryError?.Rethrow();
            return true;
        }

        /// <inheritdoc/>
        public async Task<bool> RemoveSubscriptionsAsync(
            IEnumerable<Subscription> subscriptions,
            CancellationToken ct = default)
        {
            ThrowIfDisposed();
            using Activity? activity = CachedActivitySource.StartActivity();
            if (subscriptions == null)
            {
                throw new ArgumentNullException(nameof(subscriptions));
            }

            var subscriptionsToDelete = new List<Subscription>();

            bool removed = PrepareSubscriptionsToDelete(subscriptions, subscriptionsToDelete);

            foreach (Subscription subscription in subscriptionsToDelete)
            {
                await subscription.DeleteAsync(true, ct).ConfigureAwait(false);
            }

            if (removed)
            {
                m_SubscriptionsChanged?.Invoke(this, EventArgs.Empty);
            }

            return removed;
        }

        /// <inheritdoc/>
        public async Task<bool> ReactivateSubscriptionsAsync(
            SubscriptionCollection subscriptions,
            bool sendInitialValues,
            CancellationToken ct = default)
        {
            ThrowIfDisposed();
            using Activity? activity = CachedActivitySource.StartActivity();
            ArrayOf<uint> subscriptionIds = CreateSubscriptionIdsForTransfer(subscriptions);
            int failedSubscriptions = 0;

            if (subscriptionIds.Count > 0)
            {
                bool reconnecting = false;
                await m_reconnectLock.WaitAsync(ct).ConfigureAwait(false);
                CancellationTokenSource lockHolder = EnterReconnectLockHolder(ct);
                CancellationToken operationCt = lockHolder.Token;
                try
                {
                    reconnecting = Reconnecting;
                    Reconnecting = true;

                    for (int ii = 0; ii < subscriptions.Count; ii++)
                    {
                        if (!await subscriptions[ii]
                                .TransferAsync(this, subscriptionIds[ii], [], operationCt)
                                .ConfigureAwait(false))
                        {
                            m_logger.SubscriptionIdSubscriptionIdFailedReactivate(
                                subscriptionIds[ii],
                                SessionId);
                            failedSubscriptions++;
                        }
                    }

                    if (sendInitialValues)
                    {
                        try
                        {
                            ArrayOf<ServiceResult> resendResults = await ControlServices.ResendDataAsync(
                                subscriptions.Select(s => s.Id).ToArrayOf(),
                                operationCt).ConfigureAwait(false);
                            for (int ii = 0; ii < resendResults.Count; ii++)
                            {
                                // no need to try for subscriptions which do not exist
                                if (StatusCode.IsNotGood(resendResults[ii].StatusCode))
                                {
                                    m_logger.SubscriptionIdSubscriptionIdFailedResendData(
                                        subscriptionIds[ii],
                                        SessionId);
                                }
                            }
                        }
                        catch (ServiceResultException sre)
                        {
                            m_logger.FailedCallResendDataSubscriptions(sre);
                        }
                    }

                    m_logger.SessionREACTIVATECountSubscriptionsCompletedFailCount(
                        subscriptions.Count,
                        failedSubscriptions,
                        SessionId);
                }
                catch (OperationCanceledException) when (IsInterruptedByChannelRecovery(lockHolder, ct))
                {
                    throw InterruptedByChannelRecovery();
                }
                finally
                {
                    ExitReconnectLockHolder(lockHolder);
                    Reconnecting = reconnecting;
                    m_reconnectLock.Release();
                }

                StartPublishing(OperationTimeout, true);
            }
            else
            {
                m_logger.NoSubscriptionsTransferSubscriptionSkipped();
            }

            return failedSubscriptions == 0;
        }

        /// <inheritdoc/>
        public Task<bool> TransferSubscriptionsAsync(
            SubscriptionCollection subscriptions,
            bool sendInitialValues,
            CancellationToken ct)
        {
            return TransferSubscriptionsCoreAsync(
                subscriptions,
                sendInitialValues,
                false,
                null,
                ct);
        }

        /// <summary>
        /// Moves the tracked acknowledgements of a subscription from the session it left to
        /// this session. When this session tracks no acknowledgements the previous session
        /// ends them itself, so they still end exactly once.
        /// </summary>
        internal void HandOverAcknowledgements(
            Session? previous,
            Subscription subscription,
            List<AcknowledgementHandover> released,
            ArrayOf<uint> availableSequenceNumbers,
            ArrayOf<uint> acknowledgementsToSend)
        {
            if (previous == null ||
                ReferenceEquals(previous, this) ||
                released.Count == 0 ||
                previous.m_engine is not ClassicSubscriptionEngine previousEngine)
            {
                return;
            }

            if (m_engine is ClassicSubscriptionEngine engine && Acknowledgements != null)
            {
                engine.AdoptAcknowledgements(
                    subscription,
                    released,
                    availableSequenceNumbers,
                    acknowledgementsToSend);
            }
            else
            {
                previousEngine.RetireReleasedAcknowledgements(released);
            }
        }

        internal void RetireReleasedAcknowledgements(List<AcknowledgementHandover> released)
        {
            if (m_engine is ClassicSubscriptionEngine engine)
            {
                engine.RetireReleasedAcknowledgements(released);
            }
        }

        /// <summary>
        /// Defers source acknowledgement outcomes until the subscription transfer is resolved.
        /// </summary>
        /// <param name="subscription">The subscription being transferred.</param>
        internal void BeginAcknowledgementTransfer(Subscription subscription)
        {
            if (m_engine is ClassicSubscriptionEngine engine)
            {
                engine.BeginAcknowledgementTransfer(subscription);
            }
        }

        /// <summary>
        /// Applies source acknowledgement outcomes deferred by an unsuccessful transfer.
        /// </summary>
        /// <param name="subscription">The subscription whose transfer was unsuccessful.</param>
        internal void CancelAcknowledgementTransfer(Subscription subscription)
        {
            if (m_engine is ClassicSubscriptionEngine engine)
            {
                engine.CancelAcknowledgementTransfer(subscription);
            }
        }

        /// <summary>
        /// Transfers the subscriptions to this session.
        /// </summary>
        /// <param name="subscriptions">The subscriptions to transfer.</param>
        /// <param name="sendInitialValues">Whether the server resends the
        /// initial values of the monitored items.</param>
        /// <param name="sessionRecreatedInPlace">Set when the session object
        /// itself was re-created in place and the subscriptions therefore
        /// still reference this instance while belonging to the previous
        /// server session.</param>
        /// <param name="notTransferred">Receives every subscription the
        /// server did not take over, so the caller can recreate exactly
        /// those. A subscription the server reports as already belonging to
        /// this session is live and is not added.</param>
        /// <param name="ct">Cancellation token to cancel the operation with.</param>
        private async Task<bool> TransferSubscriptionsCoreAsync(
            SubscriptionCollection subscriptions,
            bool sendInitialValues,
            bool sessionRecreatedInPlace,
            ICollection<Subscription>? notTransferred,
            CancellationToken ct)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            ArrayOf<uint> subscriptionIds = CreateSubscriptionIdsForTransfer(
                subscriptions,
                sessionRecreatedInPlace);
            int failedSubscriptions = 0;
            // Subscriptions the server has taken over so far. Needed when the
            // loop below is abandoned by an exception: those must not be
            // reported as failed and recreated on top of the live ones.
            var transferred = new HashSet<Subscription>();

            if (subscriptionIds.Count > 0)
            {
                bool reconnecting = false;
                await m_reconnectLock.WaitAsync(ct).ConfigureAwait(false);
                CancellationTokenSource lockHolder = EnterReconnectLockHolder(ct);
                CancellationToken operationCt = lockHolder.Token;

                // The server reports the transfer to the old session with a
                // Good_SubscriptionTransferred, which the subscription must
                // not take for an unsolicited transfer (Reconnecting is only
                // set on this session, not on the old one).
                foreach (Subscription subscription in subscriptions)
                {
                    subscription.OnTransferStarting();
                }
                var acknowledgementTransferSources = new Dictionary<Subscription, Session>();
                try
                {
                    reconnecting = Reconnecting;
                    Reconnecting = true;
                    foreach (Subscription subscription in subscriptions)
                    {
                        if (subscription.Session is Session source &&
                            !ReferenceEquals(source, this) &&
                            acknowledgementTransferSources.TryAdd(subscription, source))
                        {
                            source.BeginAcknowledgementTransfer(subscription);
                        }
                    }

                    (TransferSubscriptionsResponse response, ComplexTypeDeliveryException? error) =
                        await SubscriptionServiceDelivery.ReceiveAsync(() => ControlServices.TransferSubscriptionsAsync(
                            null, subscriptionIds, sendInitialValues, operationCt)).ConfigureAwait(false);
                    if (error != null)
                    {
                        m_logger.SubscriptionServiceDeliveryFailed(error, subscriptionIds[0], error.StatusCode);
                    }
                    ArrayOf<TransferResult> results = response.Results;
                    ArrayOf<DiagnosticInfo> diagnosticInfos = response.DiagnosticInfos;
                    ResponseHeader responseHeader = response.ResponseHeader;

                    if (!StatusCode.IsGood(responseHeader.ServiceResult))
                    {
                        m_logger.TransferSubscriptionFailedServiceResult(
                            responseHeader.ServiceResult,
                            SessionId);
                        AddAll(notTransferred, subscriptions);
                        return false;
                    }

                    ValidateResponse(results, subscriptionIds);
                    ValidateDiagnosticInfos(diagnosticInfos, subscriptionIds);

                    for (int ii = 0; ii < subscriptions.Count; ii++)
                    {
                        if (StatusCode.IsGood(results[ii].StatusCode))
                        {
                            (bool transferredSubscription, ArrayOf<uint> acknowledgements) =
                                await subscriptions[ii].TransferWithAcknowledgementsAsync(
                                    this,
                                    subscriptionIds[ii],
                                    results[ii].AvailableSequenceNumbers,
                                    true,
                                    operationCt)
                                .ConfigureAwait(false);
                            if (transferredSubscription)
                            {
                                transferred.Add(subscriptions[ii]);
                                // Messages claimed for republish are acknowledged only after receipt.
                                foreach (uint sequenceNumber in acknowledgements)
                                {
                                    if (m_engine is ClassicSubscriptionEngine classicEngine)
                                    {
                                        classicEngine.AddPendingAcknowledgement(
                                            subscriptionIds[ii],
                                            sequenceNumber);
                                    }
                                }
                            }
                            else
                            {
                                m_logger.SubscriptionIdSubscriptionIdCouldNotBeMoved(
                                    subscriptionIds[ii],
                                    SessionId);
                                failedSubscriptions++;
                                notTransferred?.Add(subscriptions[ii]);
                            }
                        }
                        else if (results[ii].StatusCode == StatusCodes.BadNothingToDo)
                        {
                            // The subscription already belongs to this session,
                            // so it is live and must not be recreated. It also
                            // counts as taken over, so a throw further down the
                            // loop cannot sweep it into notTransferred.
                            transferred.Add(subscriptions[ii]);
                            m_logger.SubscriptionIdSubscriptionIdAlreadyMemberSession(
                                subscriptionIds[ii],
                                SessionId);
                            failedSubscriptions++;
                        }
                        else
                        {
                            m_logger.SubscriptionIdSubscriptionIdFailedTransferStatusCodeStatusCode(
                                subscriptionIds[ii],
                                results[ii].StatusCode,
                                SessionId);
                            failedSubscriptions++;
                            notTransferred?.Add(subscriptions[ii]);
                        }
                    }
                }
                catch (Exception ex)
                {
                    m_logger.SessionTRANSFERASYNCCountSubscriptionsFailed(
                        ex,
                        subscriptions.Count,
                        SessionId);
                    failedSubscriptions++;
                    if (notTransferred != null)
                    {
                        foreach (Subscription subscription in subscriptions)
                        {
                            if (!transferred.Contains(subscription))
                            {
                                notTransferred.Add(subscription);
                            }
                        }
                    }
                }
                finally
                {
                    foreach (KeyValuePair<Subscription, Session> transfer in acknowledgementTransferSources)
                    {
                        transfer.Value.CancelAcknowledgementTransfer(transfer.Key);
                    }
                    ExitReconnectLockHolder(lockHolder);
                    foreach (Subscription subscription in subscriptions)
                    {
                        subscription.OnTransferFinished();
                    }
                    Reconnecting = reconnecting;
                    m_reconnectLock.Release();
                }

                StartPublishing(OperationTimeout, false);
            }
            else
            {
                m_logger.NoSubscriptionsTransferSubscriptionSkipped();
            }

            return failedSubscriptions == 0;

            static void AddAll(
                ICollection<Subscription>? target,
                SubscriptionCollection subscriptions)
            {
                if (target == null)
                {
                    return;
                }
                foreach (Subscription subscription in subscriptions)
                {
                    target.Add(subscription);
                }
            }
        }

        /// <inheritdoc/>
        public Task FetchNamespaceTablesAsync(CancellationToken ct = default)
        {
            return FetchNamespaceTablesAsync(this, ct);
        }

        private async Task FetchNamespaceTablesAsync(ISessionClient serviceClient, CancellationToken ct)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            ArrayOf<ReadValueId> nodesToRead = PrepareNamespaceTableNodesToRead();

            // read from server.
            ReadResponse response = ReferenceEquals(serviceClient, this) && m_serviceAdapter != null
                ? await base.ReadAsync(null, 0, TimestampsToReturn.Neither, nodesToRead, ct).ConfigureAwait(false)
                : await serviceClient.ReadAsync(null, 0, TimestampsToReturn.Neither, nodesToRead, ct)
                    .ConfigureAwait(false);

            ArrayOf<DataValue> values = response.Results;
            ArrayOf<DiagnosticInfo> diagnosticInfos = response.DiagnosticInfos;
            ResponseHeader responseHeader = response.ResponseHeader;

            ValidateResponse(values, nodesToRead);
            ValidateDiagnosticInfos(diagnosticInfos, nodesToRead);

            UpdateNamespaceTable(values, diagnosticInfos, responseHeader);
        }

        /// <inheritdoc/>
        public async Task FetchTypeTreeAsync(ExpandedNodeId typeId, CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            typeId = ToLocalTypeId(typeId);
            await FetchTypeTreeAsync(typeId, [typeId], ct)
                .ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public async Task FetchTypeTreeAsync(
            ArrayOf<ExpandedNodeId> typeIds,
            CancellationToken ct = default)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            typeIds = typeIds.ConvertAll(ToLocalTypeId);
            var visited = new HashSet<ExpandedNodeId>();
            foreach (ExpandedNodeId typeId in typeIds)
            {
                visited.Add(typeId);
            }

            await FetchTypeTreeAsync(typeIds, visited, 0, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The form of a type id that the node cache returns for the node: a
        /// namespace URI of this server is replaced by its index, so the
        /// visited set of a type tree walk recognizes the node again.
        /// </summary>
        private ExpandedNodeId ToLocalTypeId(ExpandedNodeId typeId)
        {
            if (typeId.NamespaceUri == null || typeId.ServerIndex != 0)
            {
                return typeId;
            }
            NodeId nodeId = ExpandedNodeId.ToNodeId(typeId, NamespaceUris);
            return nodeId.IsNull ? typeId : nodeId;
        }

        private async Task FetchTypeTreeAsync(
            ExpandedNodeId typeId,
            HashSet<ExpandedNodeId> visited,
            CancellationToken ct)
        {
            if (await NodeCache.FindAsync(typeId, ct).ConfigureAwait(false) is not Node node)
            {
                return;
            }

            var subTypes = new List<ExpandedNodeId>();
            foreach (IReference reference in node.Find(ReferenceTypeIds.HasSubtype, false))
            {
                ExpandedNodeId targetId = ToLocalTypeId(reference.TargetId);
                if (visited.Add(targetId))
                {
                    subTypes.Add(targetId);
                }
            }

            if (subTypes.Count > 0)
            {
                await FetchTypeTreeAsync(subTypes.ToArrayOf(), visited, 1, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Fetches the subtypes below <paramref name="typeIds"/>, which are
        /// <paramref name="depth"/> levels below the type the walk started at.
        /// </summary>
        private async Task FetchTypeTreeAsync(
            ArrayOf<ExpandedNodeId> typeIds,
            HashSet<ExpandedNodeId> visited,
            int depth,
            CancellationToken ct)
        {
            // Two levels of subtypes per pass, iteratively: the depth of the
            // type tree is chosen by the server.
            ArrayOf<NodeId> referenceTypeIds = [ReferenceTypeIds.HasSubtype];
            for (; ; depth += 2)
            {
                ct.ThrowIfCancellationRequested();
                ArrayOf<INode> nodes = await NodeCache
                    .FindReferencesAsync(typeIds, referenceTypeIds, false, false, ct)
                    .ConfigureAwait(false);
                // Only types not visited before lie beyond the limit; a
                // reference back to a visited type ends the walk there.
                int newTypes = 0;
                foreach (INode node in nodes)
                {
                    if (visited.Add(ToLocalTypeId(node.NodeId)))
                    {
                        newTypes++;
                    }
                }
                ThrowIfDeeperThanTypeHierarchyLimit(newTypes, depth + 1);
                var subTypes = new List<ExpandedNodeId>();
                foreach (INode inode in nodes)
                {
                    if (inode is Node node)
                    {
                        foreach (IReference reference in node.Find(ReferenceTypeIds.HasSubtype, false))
                        {
                            ExpandedNodeId targetId = ToLocalTypeId(reference.TargetId);
                            if (visited.Add(targetId))
                            {
                                subTypes.Add(targetId);
                            }
                        }
                    }
                }
                if (subTypes.Count == 0)
                {
                    return;
                }
                ThrowIfDeeperThanTypeHierarchyLimit(subTypes.Count, depth + 2);
                typeIds = subTypes.ToArrayOf();
            }
        }

        /// <summary>
        /// Fails when types were found at a level below the type hierarchy limit.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static void ThrowIfDeeperThanTypeHierarchyLimit(int count, int level)
        {
            if (count > 0 && level > Client.NodeCache.MaxTypeHierarchyDepth)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadQueryTooComplex,
                    "The type tree is deeper than {0} levels.",
                    Client.NodeCache.MaxTypeHierarchyDepth);
            }
        }

        /// <inheritdoc/>
        public Task FetchOperationLimitsAsync(CancellationToken ct)
        {
            return FetchOperationLimitsAsync(this, ct);
        }

        private async Task FetchOperationLimitsAsync(SessionClient serviceClient, CancellationToken ct)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            if (ReferenceEquals(serviceClient, this) && m_serviceAdapter != null)
            {
                // Bootstrap values are protocol metadata. Never start dictionary discovery for their headers.
                serviceClient = GetBatchClient(GetComplexTypes());
            }

            // Helper extraction
            static uint GetUInt32(ref int index, ArrayOf<DataValue> values, ArrayOf<ServiceResult> errors)
            {
                DataValue value = values[index];
                ServiceResult error = errors.Count > 0 ? errors[index] : ServiceResult.Good;
                index++;
                return ServiceResult.IsNotBad(error) ? value.WrappedValue.GetUInt32() : default;
            }
            static ushort GetUInt16(ref int index, ArrayOf<DataValue> values, ArrayOf<ServiceResult> errors)
            {
                DataValue value = values[index];
                ServiceResult error = errors.Count > 0 ? errors[index] : ServiceResult.Good;
                index++;
                return ServiceResult.IsNotBad(error) ? value.WrappedValue.GetUInt16() : default;
            }
            static double GetDouble(ref int index, ArrayOf<DataValue> values, ArrayOf<ServiceResult> errors)
            {
                DataValue value = values[index];
                ServiceResult error = errors.Count > 0 ? errors[index] : ServiceResult.Good;
                index++;
                return ServiceResult.IsNotBad(error) ? value.WrappedValue.GetDouble() : default;
            }
            // Apply operation limit logic: if client value is 0, use server value;
            // otherwise use min(client, server)
            static uint ApplyOperationLimit(uint clientLimit, uint serverLimit)
            {
                if (clientLimit == 0)
                {
                    return serverLimit;
                }
                if (serverLimit == 0)
                {
                    return clientLimit;
                }
                return Math.Min(clientLimit, serverLimit);
            }
            // Cap an operation limit to the effective max array length. Each operation
            // limit bounds the length of the operations array of its corresponding
            // request, which the server also constrains via MaxArrayLength (Part 4
            // section 5.6.2 and Part 12 section 6.5.2). A limit of 0 (unlimited) is bound
            // to the array length and any larger limit is reduced to it. maxArrayLength
            // is expected to be non-zero (callers guard the unlimited case).
            static uint CapToArrayLength(uint operationLimit, uint maxArrayLength)
            {
                return operationLimit == 0 || operationLimit > maxArrayLength
                    ? maxArrayLength
                    : operationLimit;
            }

            // First we read the node read max to optimize the second read.
            ArrayOf<NodeId> nodeIds =
            [
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerRead
            ];
            (ArrayOf<DataValue> values, ArrayOf<ServiceResult> errors) =
                await serviceClient.ReadValuesAsync(nodeIds, ct).ConfigureAwait(false);
            int index = 0;
            OperationLimits.MaxNodesPerRead = ApplyOperationLimit(
                OperationLimits.MaxNodesPerRead,
                GetUInt32(ref index, values, errors));
            if (serviceClient is SessionClientBatched batched)
            {
                batched.OperationLimits.MaxNodesPerRead = OperationLimits.MaxNodesPerRead;
            }

            nodeIds =
            [
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryReadData,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryReadEvents,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerWrite,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerRead,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryUpdateData,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerHistoryUpdateEvents,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerMethodCall,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerBrowse,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerRegisterNodes,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerNodeManagement,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxMonitoredItemsPerCall,
        VariableIds.Server_ServerCapabilities_OperationLimits_MaxNodesPerTranslateBrowsePathsToNodeIds,
        VariableIds.Server_ServerCapabilities_MaxBrowseContinuationPoints,
        VariableIds.Server_ServerCapabilities_MaxHistoryContinuationPoints,
        VariableIds.Server_ServerCapabilities_MaxQueryContinuationPoints,
        VariableIds.Server_ServerCapabilities_MaxStringLength,
        VariableIds.Server_ServerCapabilities_MaxArrayLength,
        VariableIds.Server_ServerCapabilities_MaxByteStringLength,
        VariableIds.Server_ServerCapabilities_MinSupportedSampleRate,
        VariableIds.Server_ServerCapabilities_MaxSessions,
        VariableIds.Server_ServerCapabilities_MaxSubscriptions,
        VariableIds.Server_ServerCapabilities_MaxMonitoredItems,
        VariableIds.Server_ServerCapabilities_MaxMonitoredItemsPerSubscription,
        VariableIds.Server_ServerCapabilities_MaxMonitoredItemsQueueSize,
        VariableIds.Server_ServerCapabilities_MaxSubscriptionsPerSession,
        VariableIds.Server_ServerCapabilities_MaxWhereClauseParameters,
        VariableIds.Server_ServerCapabilities_MaxSelectClauseParameters
            ];

            (values, errors) = await serviceClient.ReadValuesAsync(nodeIds, ct).ConfigureAwait(false);
            index = 0;
            OperationLimits.MaxNodesPerHistoryReadData = ApplyOperationLimit(
                OperationLimits.MaxNodesPerHistoryReadData, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerHistoryReadEvents = ApplyOperationLimit(
                OperationLimits.MaxNodesPerHistoryReadEvents, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerWrite = ApplyOperationLimit(
                OperationLimits.MaxNodesPerWrite, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerRead = ApplyOperationLimit(
                OperationLimits.MaxNodesPerRead, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerHistoryUpdateData = ApplyOperationLimit(
                OperationLimits.MaxNodesPerHistoryUpdateData, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerHistoryUpdateEvents = ApplyOperationLimit(
                OperationLimits.MaxNodesPerHistoryUpdateEvents, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerMethodCall = ApplyOperationLimit(
                OperationLimits.MaxNodesPerMethodCall, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerBrowse = ApplyOperationLimit(
                OperationLimits.MaxNodesPerBrowse, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerRegisterNodes = ApplyOperationLimit(
                OperationLimits.MaxNodesPerRegisterNodes, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerNodeManagement = ApplyOperationLimit(
                OperationLimits.MaxNodesPerNodeManagement, GetUInt32(ref index, values, errors));
            OperationLimits.MaxMonitoredItemsPerCall = ApplyOperationLimit(
                OperationLimits.MaxMonitoredItemsPerCall, GetUInt32(ref index, values, errors));
            OperationLimits.MaxNodesPerTranslateBrowsePathsToNodeIds = ApplyOperationLimit(
                OperationLimits.MaxNodesPerTranslateBrowsePathsToNodeIds, GetUInt32(ref index, values, errors));

            ServerCapabilities.MaxBrowseContinuationPoints = GetUInt16(ref index, values, errors);
            ServerCapabilities.MaxHistoryContinuationPoints = GetUInt16(ref index, values, errors);
            ServerCapabilities.MaxQueryContinuationPoints = GetUInt16(ref index, values, errors);
            ServerCapabilities.MaxStringLength = GetUInt32(ref index, values, errors);
            ServerCapabilities.MaxArrayLength = GetUInt32(ref index, values, errors);
            ServerCapabilities.MaxByteStringLength = GetUInt32(ref index, values, errors);
            ServerCapabilities.MinSupportedSampleRate = GetDouble(ref index, values, errors);
            ServerCapabilities.MaxSessions = GetUInt32(ref index, values, errors);
            ServerCapabilities.MaxSubscriptions = GetUInt32(ref index, values, errors);
            ServerCapabilities.MaxMonitoredItems = GetUInt32(ref index, values, errors);
            ServerCapabilities.MaxMonitoredItemsPerSubscription = GetUInt32(ref index, values, errors);
            ServerCapabilities.MaxMonitoredItemsQueueSize = GetUInt32(ref index, values, errors);
            ServerCapabilities.MaxSubscriptionsPerSession = GetUInt32(ref index, values, errors);
            ServerCapabilities.MaxWhereClauseParameters = GetUInt32(ref index, values, errors);
            ServerCapabilities.MaxSelectClauseParameters = GetUInt32(ref index, values, errors);

            uint maxByteStringLength = (uint?)m_configuration.TransportQuotas?.MaxByteStringLength ?? 0u;
            if (maxByteStringLength != 0 &&
                (ServerCapabilities.MaxByteStringLength == 0 ||
                    ServerCapabilities.MaxByteStringLength > maxByteStringLength))
            {
                ServerCapabilities.MaxByteStringLength = maxByteStringLength;
            }

            // array length quota. The smaller value is the effective array length the
            // client can exchange with the server (mirrors the MaxByteStringLength
            // handling above). A value of 0 on either side means no limit.
            int maxArrayLengthQuota = m_configuration.TransportQuotas?.MaxArrayLength ?? 0;
            uint maxArrayLength = maxArrayLengthQuota > 0 ? (uint)maxArrayLengthQuota : 0u;
            if (maxArrayLength != 0 &&
                (ServerCapabilities.MaxArrayLength == 0 ||
                    ServerCapabilities.MaxArrayLength > maxArrayLength))
            {
                ServerCapabilities.MaxArrayLength = maxArrayLength;
            }

            // Cap each operation limit to the effective max array length. The number of
            // operations in a request cannot exceed MaxArrayLength, so any operation
            // limit that is unlimited (0) or larger than the array length is reduced to
            // it. This keeps the batching in SessionClientBatched within what the server
            // will accept.
            uint effectiveArrayLength = ServerCapabilities.MaxArrayLength;
            if (effectiveArrayLength != 0)
            {
                OperationLimits.MaxNodesPerRead = CapToArrayLength(
                    OperationLimits.MaxNodesPerRead, effectiveArrayLength);
                OperationLimits.MaxNodesPerHistoryReadData = CapToArrayLength(
                    OperationLimits.MaxNodesPerHistoryReadData, effectiveArrayLength);
                OperationLimits.MaxNodesPerHistoryReadEvents = CapToArrayLength(
                    OperationLimits.MaxNodesPerHistoryReadEvents, effectiveArrayLength);
                OperationLimits.MaxNodesPerWrite = CapToArrayLength(
                    OperationLimits.MaxNodesPerWrite, effectiveArrayLength);
                OperationLimits.MaxNodesPerHistoryUpdateData = CapToArrayLength(
                    OperationLimits.MaxNodesPerHistoryUpdateData, effectiveArrayLength);
                OperationLimits.MaxNodesPerHistoryUpdateEvents = CapToArrayLength(
                    OperationLimits.MaxNodesPerHistoryUpdateEvents, effectiveArrayLength);
                OperationLimits.MaxNodesPerMethodCall = CapToArrayLength(
                    OperationLimits.MaxNodesPerMethodCall, effectiveArrayLength);
                OperationLimits.MaxNodesPerBrowse = CapToArrayLength(
                    OperationLimits.MaxNodesPerBrowse, effectiveArrayLength);
                OperationLimits.MaxNodesPerRegisterNodes = CapToArrayLength(
                    OperationLimits.MaxNodesPerRegisterNodes, effectiveArrayLength);
                OperationLimits.MaxNodesPerNodeManagement = CapToArrayLength(
                    OperationLimits.MaxNodesPerNodeManagement, effectiveArrayLength);
                OperationLimits.MaxMonitoredItemsPerCall = CapToArrayLength(
                    OperationLimits.MaxMonitoredItemsPerCall, effectiveArrayLength);
                OperationLimits.MaxNodesPerTranslateBrowsePathsToNodeIds = CapToArrayLength(
                    OperationLimits.MaxNodesPerTranslateBrowsePathsToNodeIds, effectiveArrayLength);
            }
        }

        /// <summary>
        /// Recreates a session based on a specified template.
        /// </summary>
        /// <param name="ct">Cancellation Token to cancel operation with</param>
        /// <returns>The new session object.</returns>
        protected internal async Task<Session> RecreateAsync(
            CancellationToken ct = default)
        {
            ServiceMessageContext messageContext = m_configuration
                .CreateMessageContext(Factory);

            // The channel takes ownership of the cert and chain. AddRef so the
            // original Session retains its references for its own lifetime.
#pragma warning disable CA2000 // ownership of the chain transfers to the channel created below, which disposes it
            CertificateCollection? channelChain = m_configuration.SecurityConfiguration.SendCertificateChain
                ? CloneInstanceCertificateChain()
                : null;
#pragma warning restore CA2000
            // create the channel object used to connect to the server.
            ITransportChannel channel = await UaChannelBase.CreateUaBinaryChannelAsync(
                m_configuration,
                ConfiguredEndpoint.Description,
                ConfiguredEndpoint.Configuration!,
                m_instanceCertificateEntry?.Certificate.AddRef(),
                channelChain,
                messageContext,
                securityPolicies: m_securityPolicies,
                ct).ConfigureAwait(false);

            // create the session object.
            Session session = CloneSession(channel, true);

            try
            {
                session.RecreateRenewUserIdentity();
                UserIdentity? tempIdentity = session.Identity == null ? new UserIdentity() : null;
                // open the session.
                await session
                    .OpenCoreAsync(
                        session,
                        SessionName,
                        (uint)SessionTimeout,
                        session.Identity ?? tempIdentity!,
                        PreferredLocales,
                        m_checkDomain,
                        closeChannel: true,
                        ct,
                        deferTypeLoad: true)
                    .ConfigureAwait(false);

                await session.RecreateSubscriptionsAsync(
                    TransferSubscriptionsOnReconnect,
                    Subscriptions,
                    ct).ConfigureAwait(false);
                session.ScheduleFullTypeReload();
            }
            catch (Exception e)
            {
                session.Dispose();
                ThrowCouldNotRecreateSessionException(e, SessionName);
            }
            return session;
        }

        /// <summary>
        /// Recreates a session based on a specified template.
        /// </summary>
        /// <param name="connection">The waiting reverse connection.</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <returns>The new session object.</returns>
        protected internal async Task<Session> RecreateAsync(
            ITransportWaitingConnection connection,
            CancellationToken ct = default)
        {
            ServiceMessageContext messageContext = m_configuration
                .CreateMessageContext(Factory);

            // The channel takes ownership of the cert and chain. AddRef so the
            // original Session retains its references for its own lifetime.
#pragma warning disable CA2000 // ownership of the chain transfers to the channel created below, which disposes it
            CertificateCollection? channelChain = m_configuration.SecurityConfiguration.SendCertificateChain
                ? CloneInstanceCertificateChain()
                : null;
#pragma warning restore CA2000
            // create the channel object used to connect to the server.
            ITransportChannel channel = await UaChannelBase.CreateUaBinaryChannelAsync(
                m_configuration,
                connection,
                ConfiguredEndpoint.Description,
                ConfiguredEndpoint.Configuration!,
                m_instanceCertificateEntry?.Certificate.AddRef(),
                channelChain,
                messageContext,
                securityPolicies: m_securityPolicies,
                ct).ConfigureAwait(false);

            // create the session object.
            Session session = CloneSession(channel, true);

            try
            {
                session.RecreateRenewUserIdentity();
                UserIdentity? tempIdentity = session.Identity == null ? new UserIdentity() : null;
                // open the session.
                await session
                    .OpenCoreAsync(
                        session,
                        SessionName,
                        (uint)SessionTimeout,
                        session.Identity ?? tempIdentity!,
                        PreferredLocales,
                        CheckDomain,
                        closeChannel: true,
                        ct,
                        deferTypeLoad: true)
                    .ConfigureAwait(false);

                await session.RecreateSubscriptionsAsync(
                    TransferSubscriptionsOnReconnect,
                    Subscriptions,
                    ct).ConfigureAwait(false);
                session.ScheduleFullTypeReload();
            }
            catch (Exception e)
            {
                session.Dispose();
                ThrowCouldNotRecreateSessionException(e, SessionName);
            }

            return session;
        }

        /// <summary>
        /// Recreates a session based on a specified template using the provided channel.
        /// </summary>
        /// <param name="transportChannel">The waiting reverse connection.</param>
        /// <param name="ct">Cancellation token to cancel the operation with</param>
        /// <returns>The new session object.</returns>
        protected internal async Task<Session> RecreateAsync(
            ITransportChannel transportChannel,
            CancellationToken ct = default)
        {
            if (transportChannel == null)
            {
                return await RecreateAsync(ct).ConfigureAwait(false);
            }

            // create the session object.
            Session session = CloneSession(transportChannel, true);

            try
            {
                session.RecreateRenewUserIdentity();
                // open the session.
                await session
                    .OpenCoreAsync(
                        session,
                        SessionName,
                        (uint)SessionTimeout,
                        session.Identity ?? new UserIdentity(),
                        PreferredLocales,
                        CheckDomain,
                        closeChannel: false,
                        ct,
                        deferTypeLoad: true)
                    .ConfigureAwait(false);

                // create the subscriptions.
                await session.RecreateSubscriptionsAsync(
                    false,
                    Subscriptions,
                    ct).ConfigureAwait(false);
                session.ScheduleFullTypeReload();
            }
            catch (Exception e)
            {
                session.Dispose();
                ThrowCouldNotRecreateSessionException(e, SessionName);
            }

            return session;
        }

        /// <summary>
        /// Re-establishes the session in place on the same
        /// <see cref="Session"/> instance instead of allocating a new one.
        /// Tears down the current channel, optionally switches to a new
        /// <paramref name="endpoint"/>, and re-runs the
        /// <c>CreateSession</c>/<c>ActivateSession</c> sequence so the
        /// server assigns a fresh session id. The
        /// in-memory subscription engine (<see cref="m_engine"/>),
        /// subscription manager, and per-subscription contexts continue
        /// to reference <c>this</c>; once the new session is activated
        /// the V2 engine is given a chance to drive transfer-or-recreate
        /// against the new session id, and the
        /// classic template-based recreate runs for V1 subscriptions
        /// owned by <see cref="Subscriptions"/>.
        /// </summary>
        /// <remarks>
        /// Designed to be the production wiring used by
        /// <c>ManagedSession.HandleFailoverAsync</c> so that the inner
        /// <see cref="Session"/> reference stays stable across a
        /// failover. Differs from <c>ReconnectAsync</c> by
        /// performing a full <c>CreateSession</c> against the server
        /// (new server-side session id) instead of just re-activating
        /// the existing one. Differs from
        /// <see cref="RecreateAsync(CancellationToken)"/> overloads in
        /// that the receiver is reused rather than cloned into a new
        /// <see cref="Session"/> instance.
        /// </remarks>
        /// <param name="endpoint">Optional replacement endpoint. When
        /// non-null and not the same instance as the current
        /// <see cref="ConfiguredEndpoint"/> the new endpoint is adopted
        /// before the channel is rebuilt.</param>
        /// <param name="connection">Optional waiting reverse
        /// connection. Mutually exclusive with
        /// <paramref name="channel"/>.</param>
        /// <param name="channel">Optional pre-built transport channel.
        /// Mutually exclusive with <paramref name="connection"/>. When
        /// neither is supplied a new outbound channel is built against
        /// <see cref="ConfiguredEndpoint"/>.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <exception cref="ServiceResultException"></exception>
        protected internal Task RecreateInPlaceAsync(
            ConfiguredEndpoint? endpoint = null,
            ITransportWaitingConnection? connection = null,
            ITransportChannel? channel = null,
            CancellationToken ct = default)
        {
            return RecreateInPlaceCoreAsync(
                endpoint,
                connection,
                channel,
                budget: null,
                ct,
                bindSuppliedChannel: channel != null);
        }

        /// <summary>
        /// Recreate the server-side session in place while sharing an
        /// outer reconnect retry budget with the channel manager.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="budget"/> is <c>null</c>.</exception>
        internal Task RecreateInPlaceAsync(
            ConfiguredEndpoint? endpoint,
            IRetryBudget budget,
            CancellationToken ct = default)
        {
            return RecreateInPlaceAsync(endpoint, budget, connection: null, ct);
        }

        /// <summary>
        /// Recreate the server-side session in place, optionally over a
        /// waiting reverse connection.
        /// </summary>
        /// <param name="endpoint">Optional replacement endpoint.</param>
        /// <param name="budget">The outer reconnect retry budget.</param>
        /// <param name="connection">Optional waiting reverse connection.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <param name="retirePreviousSession">
        /// When <see langword="true"/> and a new session is created, the previous session is closed on the
        /// previous channel once the subscriptions are restored. Used when the previous Server is still
        /// reachable, so its session is not left allocated until it times out.
        /// </param>
        /// <param name="expectedPeerUri">The expected application URI of the replacement peer, if changing peers.</param>
        /// <exception cref="ArgumentNullException"><paramref name="budget"/> is <c>null</c>.</exception>
        internal Task RecreateInPlaceAsync(
            ConfiguredEndpoint? endpoint,
            IRetryBudget budget,
            ITransportWaitingConnection? connection,
            CancellationToken ct,
            bool retirePreviousSession = false,
            string? expectedPeerUri = null)
        {
            if (budget == null)
            {
                throw new ArgumentNullException(nameof(budget));
            }

            return RecreateInPlaceCoreAsync(
                endpoint,
                connection,
                channel: null,
                budget,
                ct,
                retirePreviousSession: retirePreviousSession,
                expectedPeerUri: expectedPeerUri);
        }

        internal Task ReactivateOnNetworkEndpointAsync(
            ConfiguredEndpoint endpoint,
            ITransportWaitingConnection? connection,
            IRetryBudget budget,
            CancellationToken ct)
        {
            return RecreateInPlaceCoreAsync(
                endpoint,
                connection,
                channel: null,
                budget,
                ct,
                networkRecovery: true);
        }

        /// <summary>
        /// Forgets the server session this client is bound to without closing it
        /// on the server. Afterwards the client is no longer connected, so a later
        /// close or dispose only tears down the local state and the channel and
        /// never sends CloseSession. Used when another client (a promoted replica)
        /// takes the same server session over by reactivating it.
        /// </summary>
        internal void AbandonServerSession()
        {
            // Fence first: no teardown path may reach the server session from here on.
            Volatile.Write(ref m_serverSessionFate, kServerSessionRetained);
            DeleteSubscriptionsOnClose = false;
            lock (m_lock)
            {
                SessionCreated(default, default);
            }
            RaisePendingLifecycleEvents();
        }

        internal Task ReactivateMirroredSessionAsync(
            ConfiguredEndpoint endpoint,
            CancellationToken ct = default)
        {
            return ReactivateMirroredSessionAsync(endpoint, connection: null, ct);
        }

        internal Task ReactivateMirroredSessionAsync(
            ConfiguredEndpoint endpoint,
            ITransportWaitingConnection? connection,
            CancellationToken ct,
            string? expectedPeerUri = null)
        {
            if (endpoint == null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            return RecreateInPlaceCoreAsync(
                endpoint,
                connection,
                channel: null,
                budget: null,
                ct,
                recreateSubscriptions: false,
                requireTokenReuse: true,
                expectedPeerUri: expectedPeerUri);
        }

        private async Task RecreateInPlaceCoreAsync(
            ConfiguredEndpoint? endpoint,
            ITransportWaitingConnection? connection,
            ITransportChannel? channel,
            IRetryBudget? budget,
            CancellationToken ct,
            bool recreateSubscriptions = true,
            bool requireTokenReuse = false,
            SessionClient? recoveryClient = null,
            bool networkRecovery = false,
            bool bindSuppliedChannel = false,
            bool retirePreviousSession = false,
            bool allowTokenReuse = true,
            string? expectedPeerUri = null)
        {
            ThrowIfDisposed();
            using Activity? activity = CachedActivitySource.StartActivity();

            NodeId previousSessionId = SessionId;
            NodeId previousAuthenticationToken = AuthenticationToken;
            ITransportChannel? retainedChannel = null;
            RetiredServerSession? retired = null;
            IManagedTransportChannel? oldManagedLease = ManagedChannel;
            IClientChannelManager? manager = oldManagedLease?.Manager ?? ChannelManager;
            IManagedTransportChannel? newManagedLease = null;
            bool managedLeaseActivated = false;
            ConfiguredEndpoint previousEndpoint = m_endpoint;
            ConfiguredEndpoint targetEndpoint = endpoint ?? previousEndpoint;
            string? previousPeerUri = RedundantPeerUri;
            string? peerUri = expectedPeerUri ?? previousPeerUri;
            bool peerAuthenticated = false;
            bool resetReconnect = false;
            bool publishingPaused = false;
            bool reused = false;

            // A channel recovery that is still activating this session on the Server being
            // left would refuse the switch or change the session while it runs.
            using IDisposable? abandonedRecovery = expectedPeerUri == null
                ? null
                : await AbandonChannelRecoveryAsync(oldManagedLease, ct).ConfigureAwait(false);
            await m_reconnectLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Reconnecting || (bindSuppliedChannel && ChannelRecoveryInProgress))
                {
                    m_reconnectLock.Release();
                    throw ServiceResultException.Create(
                        StatusCodes.BadInvalidState,
                        "Session is already attempting to reconnect.");
                }

                Reconnecting = true;
                resetReconnect = true;
                try
                {
                    RetireComplexTypes();
                }
                finally
                {
                    m_reconnectLock.Release();
                }
                ValueRefreshManager?.BeginValueRecovery();

                if (peerUri != null)
                {
                    ServerPeerIdentity.ValidateEndpoint(targetEndpoint, peerUri);
                }

                if (manager != null)
                {
                    if (channel != null && RequiresSessionRecreation(channel))
                    {
                        m_instanceCertificateEntry?.Dispose();
                        m_instanceCertificateEntry = null;
                    }
                    await LoadInstanceCertificateAsync(targetEndpoint, ct).ConfigureAwait(false);
                    if (channel == null &&
                        targetEndpoint.Description.SecurityPolicyUri != SecurityPolicies.None &&
                        m_instanceCertificateEntry != null)
                    {
#pragma warning disable CA2000 // ownership of the chain transfers to the channel manager, which disposes it
                        manager.UpdateClientCertificate(
                            m_instanceCertificateEntry.Certificate.AddRef(),
                            CloneInstanceCertificateChain());
#pragma warning restore CA2000
                    }
                }

                if (manager != null &&
                    channel == null &&
                    oldManagedLease != null &&
                    !requireTokenReuse &&
                    (expectedPeerUri == null || string.Equals(peerUri, previousPeerUri, StringComparison.Ordinal)))
                {
                    var targetKey = ManagedChannelKey.FromEndpoint(
                        targetEndpoint,
                        m_instanceCertificateEntry?.Certificate,
                        connection);
                    if (oldManagedLease.Key.Equals(targetKey) &&
                        oldManagedLease.State is not (ChannelState.Closed or ChannelState.Faulted))
                    {
                        if (endpoint != null && !ReferenceEquals(endpoint, m_endpoint))
                        {
                            m_endpoint = endpoint;
                            m_effectiveEndpoint = endpoint;
                        }

                        // The manager calls this session back as the recovery owner.
                        await m_reconnectLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        Reconnecting = false;
                        resetReconnect = false;
                        m_reconnectLock.Release();
                        abandonedRecovery?.Dispose();
                        await ReconnectManagedChannelAsync(manager, oldManagedLease, budget, ct, connection)
                            .ConfigureAwait(false);
                        return;
                    }
                }

#if OPCUA_V1_CLIENT
                if (m_engine is not ClassicSubscriptionEngine)
#endif
                {
                    publishingPaused = true;
                    if (m_engine is DefaultSubscriptionEngine v2Engine &&
                        v2Engine.SubscriptionManager is Subscriptions.SubscriptionManager v2Manager)
                    {
                        v2Manager.SetSessionRecoveryPaused(true);
                        // Keep admission, but not the semaphore, while cancellation unwinds parked
                        // publish attempts and rolls their acknowledgements back before any reset.
                        await v2Manager.DrainAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        m_engine.PausePublishing();
                    }
                }

                m_logger.SessionRECREATEPLACESessionIdStarting(previousSessionId);

                await StopKeepAliveTimerAsync().ConfigureAwait(false);

                // need to refresh the identity (reprompt for password,
                // refresh token).
                if (peerUri == null)
                {
                    RecreateRenewUserIdentity();
                }

                // Switch endpoint before the channel is built.
                if (endpoint != null && !ReferenceEquals(endpoint, m_endpoint))
                {
                    m_endpoint = endpoint;
                    m_effectiveEndpoint = endpoint;
                }

                bool tryTokenReuse = allowTokenReuse &&
                    (EnableTokenReuseFailover || requireTokenReuse || networkRecovery) &&
                    !SessionId.IsNull &&
                    (!m_serverNonce.IsNull || m_endpoint.Description.SecurityMode == MessageSecurityMode.None);

                // Build / install the new transport channel.
                if (channel != null)
                {
                    AuthenticateTarget(recoveryClient?.TransportChannel ?? channel);
                    TransportChannel = channel;
                    if (bindSuppliedChannel)
                    {
                        BindReconnectedChannel(channel);
                    }
                }
                else if (manager != null)
                {
                    newManagedLease = await manager.GetAsync(
                        m_endpoint,
                        _ => this,
                        connection,
                        ct).ConfigureAwait(false);

                    if ((peerUri != null || tryTokenReuse) && newManagedLease is ManagedTransportChannelLease lease)
                    {
                        await lease.Entry.WaitForTransportAsync(ct).ConfigureAwait(false);
                    }
                    AuthenticateTarget(newManagedLease);
                    m_managedChannel = newManagedLease;
                    // Keep the old lease alive until the new session is fully reactivated.
                    InitializeChannel(newManagedLease);
                }
                else
                {
                    ITransportChannel newChannel;
                    IServiceMessageContext messageContext = NullableTransportChannel?.MessageContext ??
                        CreateMaintenanceRecoveryMessageContext();

                    if (connection != null)
                    {
                        newChannel = await UaChannelBase
                            .CreateUaBinaryChannelAsync(
                                m_configuration,
                                connection,
                                m_endpoint.Description,
                                m_endpoint.Configuration!,
                                m_instanceCertificateEntry?.Certificate.AddRef(),
#pragma warning disable CA2000 // ownership of the chain transfers to the channel, which disposes it
                                m_configuration.SecurityConfiguration
                                        .SendCertificateChain
                                    ? CloneInstanceCertificateChain()
                                    : null,
#pragma warning restore CA2000
                                messageContext,
                                    securityPolicies: m_securityPolicies,
                                    ct)
                                .ConfigureAwait(false);
                    }
                    else
                    {
                        newChannel = await UaChannelBase
                            .CreateUaBinaryChannelAsync(
                                m_configuration,
                                m_endpoint.Description,
                                m_endpoint.Configuration!,
                                m_instanceCertificateEntry?.Certificate.AddRef(),
#pragma warning disable CA2000 // ownership of the chain transfers to the channel, which disposes it
                                m_configuration.SecurityConfiguration
                                        .SendCertificateChain
                                    ? CloneInstanceCertificateChain()
                                    : null,
#pragma warning restore CA2000
                                messageContext,
                                    securityPolicies: m_securityPolicies,
                                    ct)
                                .ConfigureAwait(false);
                    }

                    try
                    {
                        AuthenticateTarget(newChannel);
                    }
                    catch
                    {
                        newChannel.Dispose();
                        throw;
                    }

                    if (retirePreviousSession)
                    {
                        // The previous channel stays open to close the previous session on it.
                        retainedChannel = NullableTransportChannel;
                        InitializeChannel(newChannel);
                    }
                    else
                    {
                        TransportChannel = newChannel;
                    }
                }

                if (peerUri != null)
                {
                    RecreateRenewUserIdentity();
                }

                // Token-reuse fast reconnect: re-activate the
                // existing session on the failover server by reusing the current
                // AuthenticationToken instead of CreateSession. Any failure
                // falls through to the full re-authentication below.
                if (tryTokenReuse &&
                    !HasSessionClientCertificateChanged(
                        (recoveryClient?.TransportChannel ?? TransportChannel).ClientChannelCertificate))
                {
                    try
                    {
                        // Adopt the failover server's certificate for the reused
                        // activation (the new channel to it is already built).
                        ByteString failoverCertData = m_endpoint.Description.ServerCertificate;
                        if (failoverCertData.Length > 0)
                        {
                            using CertificateCollection failoverChain =
                                Utils.ParseCertificateChainBlob(failoverCertData, m_telemetry);
                            if (failoverChain.Count > 0)
                            {
                                Certificate adopted = failoverChain[0].AddRef();
                                lock (m_lock)
                                {
                                    m_serverCertificate?.Dispose();
                                    m_serverCertificate = adopted;
                                }
                            }
                        }

                        await ReactivateExistingSessionAsync(
                                m_identity ?? new UserIdentity(),
                                m_preferredLocales,
                                m_serverNonce,
                                ct,
                                recoveryClient)
                            .ConfigureAwait(false);
                        reused = true;
                        m_logger.SessionTOKENREUSEFAILOVERSessionIdSucceeded(SessionId);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        m_logger.TokenReuseFailoverReactivationFailedFalling(ex);
                        if (requireTokenReuse ||
                            (networkRecovery &&
                                (ex is not ServiceResultException failure ||
                                    !RequiresSessionRecreate(failure.StatusCode))))
                        {
                            throw;
                        }
                    }
                }

                if (!reused && requireTokenReuse)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState,
                        "HotAndMirrored failover requires token-reuse session reactivation.");
                }

                if (!reused)
                {
                    // Clear server-assigned identity so OpenAsync below
                    // performs a full CreateSession rather than a re-
                    // activation of the (now invalid) prior session id.
                    lock (m_lock)
                    {
                        SessionCreated(default, default);
                    }
                    RaisePendingLifecycleEvents();

                    if (retirePreviousSession && !previousAuthenticationToken.IsNull)
                    {
                        ITransportChannel? previousChannel = manager == null
                            ? retainedChannel
                            : ReferenceEquals(oldManagedLease, newManagedLease) ? null : oldManagedLease;
                        if (previousChannel != null)
                        {
                            retired = new RetiredServerSession(
                                previousSessionId,
                                previousAuthenticationToken,
                                previousChannel);
                            retainedChannel = null;
                        }
                    }

                    UserIdentity? tempIdentity = m_identity == null
                        ? new UserIdentity()
                        : null;

                    // Only tear the channel down on activation failure when this
                    // method created it. A caller supplied channel or a channel
                    // manager lease is owned elsewhere and the error handling
                    // below restores the previous lease.
                    bool ownsChannel = channel == null && manager == null;
                    ArrayOf<EndpointDescription> refreshedEndpoints = default;
                    if (!m_endpoint.DiscoveryEndpoints.IsEmpty)
                    {
                        using var discovery = new RecoveryDiscoveryClient(
                            (recoveryClient ?? this).TransportChannel, m_telemetry);
                        try
                        {
                            GetEndpointsResponse response = await discovery.GetEndpointsAsync(
                                null, m_endpoint.Description.EndpointUrl, default, default, ct).ConfigureAwait(false);
                            if (response.Endpoints.IsEmpty)
                            {
                                throw new ServiceResultException(
                                    StatusCodes.BadSecurityChecksFailed, "Discovery returned no server endpoints.");
                            }
                            refreshedEndpoints = response.Endpoints;
                        }
                        catch (ServiceResultException exception) when (
                            exception.StatusCode == StatusCodes.BadServiceUnsupported ||
                            exception.StatusCode == StatusCodes.BadNotSupported ||
                            exception.StatusCode == StatusCodes.BadTimeout ||
                            exception.StatusCode == StatusCodes.BadNotConnected ||
                            exception.StatusCode == StatusCodes.BadConnectionClosed ||
                            exception.StatusCode == StatusCodes.BadSecureChannelClosed ||
                            exception.StatusCode == StatusCodes.BadCommunicationError ||
                            exception.StatusCode == StatusCodes.BadNoCommunication)
                        {
                            ct.ThrowIfCancellationRequested();
                            m_logger.RecreationDiscoveryUnavailableUsingStoredSnapshot(exception);
                        }
                        catch (TimeoutException exception)
                        {
                            ct.ThrowIfCancellationRequested();
                            m_logger.RecreationDiscoveryUnavailableUsingStoredSnapshot(exception);
                        }
                    }
                    await OpenCoreAsync(
                            recoveryClient ?? this,
                            m_sessionName,
                            (uint)m_sessionTimeout,
                            m_identity ?? tempIdentity!,
                            m_preferredLocales,
                            m_checkDomain,
                            ownsChannel,
                            ct,
                            refreshedEndpoints,
                            deferTypeLoad: true)
                        .ConfigureAwait(false);
                }

                if (recreateSubscriptions && (!networkRecovery || !reused))
                {
                    // The time limit of an earlier recovery that was replaced before it
                    // restored the subscriptions does not apply to this one.
                    Volatile.Write(ref m_deferredRecoveryDeadline, null);
                    m_pendingSubscriptionRecovery = new PendingSubscriptionRecovery(previousSessionId, reused);
                    if (recoveryClient == null)
                    {
                        await CompleteSessionRecoveryAsync(ct).ConfigureAwait(false);
                    }
                }

                managedLeaseActivated = true;
                CompleteChannelSwitch(endsAbandonment: abandonedRecovery != null);
                if (newManagedLease != null &&
                    oldManagedLease != null &&
                    !ReferenceEquals(oldManagedLease, newManagedLease) &&
                    !ReferenceEquals(retired?.Channel, oldManagedLease))
                {
                    oldManagedLease.Dispose();
                }

                m_logger.SessionRECREATEPLACECompletedOldSessionIdNewSessionId(
                    previousSessionId,
                    SessionId);
            }
            catch (Exception ex)
            {
                if (peerUri != null && !peerAuthenticated)
                {
                    m_endpoint = previousEndpoint;
                    m_effectiveEndpoint = previousEndpoint;
                }

                if (newManagedLease != null && !managedLeaseActivated)
                {
                    if (oldManagedLease != null &&
                        !ReferenceEquals(oldManagedLease, newManagedLease))
                    {
                        // Its callbacks were turned away while the new lease was bound.
                        Volatile.Write(ref m_channelReactivationSkipped, true);
                        m_managedChannel = oldManagedLease;
                        InitializeChannel(oldManagedLease);
                    }
                    else if (ReferenceEquals(m_managedChannel, newManagedLease))
                    {
                        m_managedChannel = oldManagedLease;
                        DisposeChannel();
                    }

                    newManagedLease.Dispose();
                }

                m_logger.SessionRECREATEPLACESessionIdFailed(
                    ex,
                    previousSessionId);
                if (retired != null)
                {
                    // The client no longer holds the previous session, so it is closed now.
                    await RetireServerSessionAsync(
                        retired,
                        disposeChannel: !ReferenceEquals(retired.Channel, m_managedChannel),
                        ct).ConfigureAwait(false);
                }
                throw;
            }
            finally
            {
                try
                {
                    if (publishingPaused && m_pendingSubscriptionRecovery == null)
                    {
                        await ResumePublishingAfterRecoveryAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (resetReconnect)
                    {
                        await m_reconnectLock
                            .WaitAsync(CancellationToken.None)
                            .ConfigureAwait(false);
                        Reconnecting = false;
                        m_reconnectLock.Release();
                    }
                    if (retainedChannel != null)
                    {
                        await CloseRetainedChannelAsync(retainedChannel).ConfigureAwait(false);
                    }
                }
            }

            if (retired != null)
            {
                await RetireAfterSubscriptionRecoveryAsync(retired, ct).ConfigureAwait(false);
            }

            if (reused)
            {
                ValueRefreshManager?.RecoverRetiredNotifications();
                ct.ThrowIfCancellationRequested();
                await StartKeepAliveTimerAsync().ConfigureAwait(false);
                if (networkRecovery || !recreateSubscriptions)
                {
                    ValueRefreshManager?.RecordReactivatedValueRefresh();
                }
#if OPCUA_V1_CLIENT
                if (m_engine is ClassicSubscriptionEngine)
                {
                    StartPublishing(OperationTimeout, true);
                }
#endif
            }

            if (recoveryClient == null)
            {
                SchedulePostRecoveryWork();
            }

            void AuthenticateTarget(ITransportChannel candidate)
            {
                if (peerUri != null)
                {
                    ServerPeerIdentity.Validate(candidate, targetEndpoint, peerUri);
                    BindRedundantPeerIdentity(peerUri);
                    peerAuthenticated = true;
                }
            }
        }

        /// <summary>
        /// Restores subscriptions only after their session and ordinary service path are available.
        /// </summary>
        /// <exception cref="ServiceResultException">The subscription recovery deadline expires.</exception>
        internal async Task CompleteSessionRecoveryAsync(CancellationToken ct, bool initialConnect = false)
        {
            if (Volatile.Read(ref m_subscriptionRecoveryDeferrals) != 0)
            {
                return;
            }
            if (m_pendingSubscriptionRecovery == null)
            {
                SchedulePostRecoveryWork(initialConnect);
                return;
            }

            // Single flight: a second caller waits for the running recovery and
            // then only acts if that one left the recovery pending (failed).
            await m_subscriptionRecoveryGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await CompleteSessionRecoveryCoreAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                m_subscriptionRecoveryGate.Release();
            }
            SchedulePostRecoveryWork(initialConnect);
        }

        private Subscriptions.SubscriptionManager? ValueRefreshManager =>
            (m_engine as DefaultSubscriptionEngine)?.SubscriptionManager as Subscriptions.SubscriptionManager;

        private void SchedulePostRecoveryWork(bool initialConnect = false)
        {
            if (!IsSessionAvailable())
            {
                return;
            }
            if (ValueRefreshManager is { HasValueRefresh: true } manager)
            {
                manager.ScheduleValueRefresh(this, IsSessionAvailable);
            }
            if (!initialConnect)
            {
                ScheduleFullTypeReload();
            }

            bool IsSessionAvailable()
            {
                return !Reconnecting &&
                    !Closing &&
                    !Disposed &&
                    Connected &&
                    (ManagedChannel is null or { State: ChannelState.Ready }) &&
                    m_pendingSubscriptionRecovery == null &&
                    Volatile.Read(ref m_subscriptionRecoveryDeferrals) == 0;
            }
        }

        private async Task CompleteSessionRecoveryCoreAsync(CancellationToken ct)
        {
            if (Volatile.Read(ref m_subscriptionRecoveryDeferrals) != 0)
            {
                return;
            }
            PendingSubscriptionRecovery? pending = m_pendingSubscriptionRecovery;
            if (pending == null)
            {
                return;
            }
            ReconnectDeadline? deadline = Interlocked.Exchange(ref m_deferredRecoveryDeadline, null);
            TimeSpan remaining = deadline?.Remaining ?? TimeSpan.MaxValue;
            using CancellationTokenSource timeout = m_timeProvider.CreateCancellationTokenSource(
                remaining == TimeSpan.MaxValue ? Timeout.InfiniteTimeSpan : remaining);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            CancellationToken recoveryToken = linked.Token;
            bool recovered = false;
            try
            {
                if (remaining == TimeSpan.Zero)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSecureChannelClosed, "The subscription recovery deadline expired.");
                }
                recoveryToken.ThrowIfCancellationRequested();
#if OPCUA_V1_CLIENT
                await RecreateSubscriptionsAsync(
                    TransferSubscriptionsOnReconnect && !pending.ReusedSession,
                    Subscriptions,
                    recoveryToken,
                    sessionRecreatedInPlace: !pending.ReusedSession).ConfigureAwait(false);
#endif
                await m_engine.RecreateSubscriptionsAsync(pending.PreviousSessionId, recoveryToken)
                    .ConfigureAwait(false);
                recoveryToken.ThrowIfCancellationRequested();
                if (deadline?.Remaining == TimeSpan.Zero)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSecureChannelClosed, "The subscription recovery deadline expired.");
                }
                m_pendingSubscriptionRecovery = null;
                recovered = true;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested &&
                !ct.IsCancellationRequested)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecureChannelClosed, "The subscription recovery deadline expired.");
            }
            finally
            {
                await ResumePublishingAfterRecoveryAsync().ConfigureAwait(false);
            }

            if (recovered)
            {
                await RetirePendingServerSessionAsync(ct).ConfigureAwait(false);
            }
        }

        private async Task ResumePublishingAfterRecoveryAsync()
        {
            if (m_engine is DefaultSubscriptionEngine engine &&
                engine.SubscriptionManager is Subscriptions.SubscriptionManager manager)
            {
                await manager.DrainAsync(CancellationToken.None).ConfigureAwait(false);
                manager.SetSessionRecoveryPaused(m_pendingSubscriptionRecovery != null);
            }
            else
            {
                m_engine.ResumePublishing();
            }
        }

        internal static bool RequiresSessionRecreate(StatusCode statusCode)
        {
            return statusCode == StatusCodes.BadApplicationSignatureInvalid ||
                statusCode == StatusCodes.BadSecurityChecksFailed ||
                statusCode == StatusCodes.BadIdentityChangeNotSupported ||
                statusCode == StatusCodes.BadSessionIdInvalid ||
                statusCode == StatusCodes.BadSessionClosed ||
                statusCode == StatusCodes.BadSessionNotActivated ||
                statusCode == StatusCodes.BadSecureChannelIdInvalid ||
                statusCode == StatusCodes.BadIdentityTokenInvalid;
        }

        /// <inheritdoc/>
        public override Task<StatusCode> CloseAsync(CancellationToken ct = default)
        {
            return CloseAsync(m_keepAliveInterval, true, ct);
        }

        /// <inheritdoc/>
        public virtual Task<StatusCode> CloseAsync(
            int timeout,
            bool closeChannel,
            CancellationToken ct = default)
        {
            return CloseCoreAsync(timeout, closeChannel, drainPublishRequests: true, ct);
        }

        /// <summary>
        /// Creates a raw channel context that shares the session's current address tables.
        /// </summary>
        private ServiceMessageContext CreateMaintenanceRecoveryMessageContext()
        {
            ServiceMessageContext context = m_configuration.CreateMessageContext(Factory);
            context.NamespaceUris = NamespaceUris;
            context.ServerUris = ServerUris;
            return context;
        }

        /// <summary>
        /// Closes the session, optionally waiting for pending Publish requests first.
        /// </summary>
        private async Task<StatusCode> CloseCoreAsync(
            int timeout,
            bool closeChannel,
            bool drainPublishRequests,
            CancellationToken ct)
        {
            // check if already called.
            if (Disposed)
            {
                return StatusCodes.Good;
            }

            if (Closing)
            {
                return StatusCodes.Bad;
            }

            StatusCode result = StatusCodes.Good;

            Closing = true;
            RetireComplexTypes();

            using Activity? activity = CachedActivitySource.StartActivity();
            try
            {
                // stop the keep alive timer.
                await StopKeepAliveTimerAsync().ConfigureAwait(false);

                // check if correctly connected.
                bool connected = Connected;

                // halt all background threads.
                if (connected && m_SessionClosing != null)
                {
                    try
                    {
                        m_SessionClosing(this, EventArgs.Empty);
                    }
                    catch (Exception e)
                    {
                        m_logger.SessionUnexpectedErrorRaisingSessionClosingEvent(e);
                    }
                }

                // close the session with the server, unless it is retained for another owner.
                if (connected)
                {
                    try
                    {
                        if (CanReceiveResponses() && TryClaimServerSessionClose())
                        {
                            using CancellationTokenSource timeoutCts =
                                CreateCloseRequestCancellationTokenSource(timeout, ct);

                            if (drainPublishRequests)
                            {
                                await WaitForOrCancelOutstandingPublishRequestsAsync(timeoutCts.Token)
                                    .ConfigureAwait(false);
                            }

                            // close the session and delete all subscriptions if specified.
                            var requestHeader = new RequestHeader
                            {
                                TimeoutHint = (uint)GetCloseRequestTimeout(timeout)
                            };
                            CloseSessionResponse response = await base.CloseSessionAsync(
                                requestHeader,
                                DeleteSubscriptionsOnClose,
                                timeoutCts.Token).ConfigureAwait(false);
                        }
                    }
                    // don't throw errors on disconnect, but return them
                    // so the caller can log the error.
                    catch (ServiceResultException sre)
                    {
                        m_logger.ErrorClosingSessionDuringClose(sre);
                        result = sre.StatusCode;
                    }
                    catch (Exception e1)
                    {
                        m_logger.ErrorClosingSessionDuringClose(e1);
                        result = StatusCodes.Bad;
                    }
                    finally
                    {
                        if (closeChannel)
                        {
                            try
                            {
                                await CloseChannelAsync(ct).ConfigureAwait(false);
                            }
                            catch (Exception e2)
                            {
                                m_logger.ErrorClosingChannelDuringClose(e2);
                            }
                        }

                        // raised notification indicating the session is closed.
                        lock (m_lock)
                        {
                            SessionCreated(default, default);
                        }
                        RaisePendingLifecycleEvents();
                    }
                }

                // clean up. Asynchronously: the synchronous Dispose blocks a thread
                // until the subscription engine has stopped, and many sessions closed
                // at once that way starve the thread pool their own close needs.
                if (closeChannel)
                {
                    await DisposeAsync().ConfigureAwait(false);
                }

                return result;
            }
            finally
            {
                Closing = false;
            }
        }

        /// <summary>
        /// Closes the server session and releases its channel while retaining local subscriptions for recovery.
        /// </summary>
        internal async Task WithdrawForMaintenanceAsync(CancellationToken ct)
        {
            if (m_engine is DefaultSubscriptionEngine engine &&
                engine.SubscriptionManager is Subscriptions.SubscriptionManager manager)
            {
                manager.SetSessionRecoveryPaused(true);
            }
            else
            {
                m_engine.PausePublishing();
            }
            try
            {
                // CloseSession ends pending Publish requests without spending the close budget draining them.
                await CloseCoreAsync(timeout: 2000, closeChannel: false, drainPublishRequests: false, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                IManagedTransportChannel? managed = Interlocked.Exchange(ref m_managedChannel, null);
                if (managed != null)
                {
                    ReleaseChannel();
                    managed.Dispose();
                }
                else
                {
                    DisposeChannel();
                }
            }
        }

        /// <inheritdoc/>
        public async Task ReloadInstanceCertificateAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();
            using Activity? activity = CachedActivitySource.StartActivity();
            await AcquireIdentityUpdateLockAsync(ct).ConfigureAwait(false);
            try
            {
                MessageSecurityRules.ThrowIfMismatch(
                    m_endpoint.Description.SecurityMode,
                    m_endpoint.Description.SecurityPolicyUri);
                string policy = m_endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None;
                CertificateEntry? replacement = policy == SecurityPolicies.None
                    ? null
                    : await LoadInstanceCertificateEntryAsync(
                        m_configuration, policy, m_telemetry, m_channelManager != null, ct).ConfigureAwait(false);
                if (replacement != null && !replacement.Certificate.HasPrivateKey)
                {
                    replacement.Dispose();
                    throw ServiceResultException.ConfigurationError(
                        "Client certificate configured for security policy {0} is missing a private key.", policy);
                }
                CertificateEntry? previous = m_instanceCertificateEntry;
                m_instanceCertificateEntry = replacement;
                m_effectiveEndpoint = m_endpoint;
                previous?.Dispose();
            }
            finally
            {
                Reconnecting = false;
                m_reconnectLock.Release();
            }
        }

        /// <inheritdoc/>
        public Task ReconnectAsync(
            ITransportWaitingConnection? connection,
            ITransportChannel? channel,
            CancellationToken ct)
        {
            return ReconnectCoreAsync(
                connection,
                channel,
                budget: null,
                ct,
                bindSuppliedChannel: channel != null);
        }

        /// <summary>
        /// Reconnect the session while sharing an outer reconnect retry
        /// budget with the channel manager.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="budget"/> is <c>null</c>.</exception>
        internal Task ReconnectAsync(
            IRetryBudget budget,
            CancellationToken ct)
        {
            return ReconnectWithConnectionAsync(budget, connection: null, ct);
        }

        internal Task ReconnectWithConnectionAsync(
            IRetryBudget budget,
            ITransportWaitingConnection? connection,
            CancellationToken ct)
        {
            if (budget == null)
            {
                throw new ArgumentNullException(nameof(budget));
            }

            return ReconnectCoreAsync(
                connection,
                channel: null,
                budget,
                ct);
        }

        private async Task ReconnectCoreAsync(
            ITransportWaitingConnection? connection,
            ITransportChannel? channel,
            IRetryBudget? budget,
            CancellationToken ct,
            SessionClient? recoveryClient = null,
            bool bindSuppliedChannel = false)
        {
            ThrowIfDisposed();

            // When a channel manager is wired and the caller did not
            // explicitly supply a channel, delegate the
            // reconnect to the central manager so that the underlying
            // channel is reconnected once and ALL participant sessions
            // sharing it are notified in parallel via OnReconnectAsync.
            // A fresh reverse connection must reach the manager before this
            // session takes admission, because the manager calls the session back.
            IManagedTransportChannel? managed = ManagedChannel;
            IClientChannelManager? mgr = managed?.Manager ?? ChannelManager;
            if (channel == null &&
                mgr != null &&
                managed != null)
            {
                await ReconnectManagedChannelAsync(mgr, managed, budget, ct, connection).ConfigureAwait(false);
                return;
            }

            if (RequiresAnonymousSignSessionRecreation())
            {
                await RecreateInPlaceCoreAsync(
                    endpoint: null,
                    connection,
                    channel,
                    budget,
                    ct,
                    recoveryClient: recoveryClient,
                    bindSuppliedChannel: bindSuppliedChannel).ConfigureAwait(false);
                return;
            }

            using Activity? activity = CachedActivitySource.StartActivity();
            bool resetReconnect = false;
            try
            {
                await m_reconnectLock.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (ObjectDisposedException) when (Disposed)
            {
                // The session was disposed while this reconnect was pending (for
                // example during teardown); the reconnect is moot, so fail
                // gracefully instead of surfacing an unobserved exception.
                return;
            }
            try
            {
                bool recreateForCertificateChange;
                try
                {
                    if (Reconnecting || (bindSuppliedChannel && ChannelRecoveryInProgress))
                    {
                        m_logger.SessionAlreadyAttemptingReconnect();

                        throw ServiceResultException.Create(
                            StatusCodes.BadInvalidState,
                            "Session is already attempting to reconnect.");
                    }

                    recreateForCertificateChange = mgr == null &&
                        channel == null &&
                        recoveryClient == null &&
                        m_instanceCertificateEntry is { } entry &&
                        HasSessionClientCertificateChanged(entry.Certificate.RawData);
                    if (!recreateForCertificateChange)
                    {
                        Reconnecting = true;
                        resetReconnect = true;
                        RetireComplexTypes();
                    }
                }
                finally
                {
                    m_reconnectLock.Release();
                }

                if (recreateForCertificateChange)
                {
                    // Reconnecting the existing unmanaged channel would retain its previous certificate.
                    await RecreateInPlaceCoreAsync(
                        endpoint: null, connection, channel: null, budget, ct,
                        retirePreviousSession: true, allowTokenReuse: false).ConfigureAwait(false);
                    return;
                }

                ValueRefreshManager?.BeginValueRecovery();
                m_logger.SessionRECONNECTSessionIdStarting(SessionId);

                await StopKeepAliveTimerAsync().ConfigureAwait(false);

                // need to refresh the identity (reprompt for password, refresh token).
                RecreateRenewUserIdentity();

                //
                // It is possible the session was created and a previous configuration was
                // applied, then reconnect can be called even though we are not connected
                // But while valid we also want to check that otherwise the endpoint was not
                // changed.
                //
                await LoadInstanceCertificateAsync(true, ct).ConfigureAwait(false);

                string securityPolicyUri = m_endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None;
                SecurityPolicyInfo? securityPolicy = m_securityPolicies.GetInfo(securityPolicyUri);
                EndpointDescription endpoint = m_endpoint.Description;

                // check that the user identity is supported by the endpoint. The
                // stored token policy is the normalized URI, so prefer the policy
                // that resolves to it over a lookup by the advertised string.
                UserTokenPolicy? identityPolicy = (m_userTokenSecurityPolicyUri != null
                    ? FindUserTokenPolicyByEffectivePolicy(
                        endpoint,
                        m_identity,
                        m_userTokenSecurityPolicyUri,
                        m_securityPolicies)
                    : null) ??
                    endpoint.FindUserTokenPolicy(
                        m_identity.TokenType,
                        m_identity.IssuedTokenType,
                        m_userTokenSecurityPolicyUri ?? endpoint.SecurityPolicyUri!);

                if (identityPolicy == null)
                {
                    m_logger.ReconnectEndpointDoesNotSupportUser();

                    throw ServiceResultException.Create(
                        StatusCodes.BadIdentityTokenInvalid,
                        "Endpoint does not support the user identity type provided.");
                }

                // select the security policy for the user token.
                string tokenSecurityPolicyUri = ValidateIssuedTokenPolicy(
                    m_identity,
                    identityPolicy,
                    endpoint.SecurityPolicyUri ?? SecurityPolicies.None,
                    endpoint.SecurityMode,
                    m_securityPolicies);

                if (m_identity.TokenType != UserTokenType.IssuedToken &&
                    m_userTokenSecurityPolicyUri != null)
                {
                    tokenSecurityPolicyUri = m_userTokenSecurityPolicyUri;
                }
                else
                {
                    m_userTokenSecurityPolicyUri = tokenSecurityPolicyUri;
                }

                EnsureUnencryptedUserNameTokenAllowed(m_identity, tokenSecurityPolicyUri);

                // validate server nonce and security parameters for user identity.
                ValidateServerNonce(
                    m_serverNonce,
                    m_previousServerNonce,
                    m_endpoint.Description.SecurityMode,
                    isNewNonce: false);

                // sign/encrypt with a disposable token handler copy to avoid mutating stored credentials.
                IUserIdentityTokenHandler identityToken = m_identity.TokenHandler.Copy();
                identityToken.UpdatePolicy(identityPolicy);

                if (m_identity.TokenType == UserTokenType.IssuedToken &&
                    tokenSecurityPolicyUri != SecurityPolicies.None &&
                    endpoint.SecurityMode == MessageSecurityMode.None)
                {
                    if (m_serverCertificate == null)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadSecurityChecksFailed,
                            "A trusted server certificate is required to encrypt an issued token.");
                    }

                    ICertificateValidatorEx validator = m_configuration.CertificateManager;
                    CertificateValidationResult result = await validator
                        .ValidateAsync(m_serverCertificate, ct: ct)
                        .ConfigureAwait(false);
                    if (!result.IsValid)
                    {
                        throw new ServiceResultException(result.StatusCode);
                    }
                }

                m_logger.SessionREPLACINGChannelSessionId(SessionId);

                // A failed recreate closes and releases the channel it owned, so the
                // session can have no channel here. The replacement channel must not
                // read MessageContext, which throws BadSecureChannelClosed without one.
                IServiceMessageContext channelMessageContext = NullableTransportChannel?.MessageContext ??
                    CreateMaintenanceRecoveryMessageContext();

                if (connection != null)
                {
                    ITransportChannel? transportChannel = NullableTransportChannel;

                    // check if the channel supports reconnect.
                    if (transportChannel != null &&
                        (transportChannel.SupportedFeatures & TransportChannelFeatures.Reconnect) != 0)
                    {
                        await transportChannel.ReconnectAsync(connection, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // initialize the channel which will be created with the server.
                        transportChannel = await UaChannelBase.CreateUaBinaryChannelAsync(
                            m_configuration,
                            connection,
                            m_endpoint.Description,
                            m_endpoint.Configuration!,
                            m_instanceCertificateEntry?.Certificate.AddRef(),
#pragma warning disable CA2000 // ownership of the chain transfers to the channel, which disposes it
                            m_configuration.SecurityConfiguration.SendCertificateChain
                                ? CloneInstanceCertificateChain()
                                : null,
#pragma warning restore CA2000
                            channelMessageContext,
                            securityPolicies: m_securityPolicies,
                            ct).ConfigureAwait(false);

                        // disposes the existing channel.
                        TransportChannel = transportChannel;
                    }
                }
                else if (channel != null)
                {
                    TransportChannel = channel;
                    if (bindSuppliedChannel)
                    {
                        BindReconnectedChannel(channel);
                    }
                }
                else
                {
                    ITransportChannel? transportChannel = NullableTransportChannel;

                    // check if the channel supports reconnect.
                    if (transportChannel != null &&
                        (transportChannel.SupportedFeatures & TransportChannelFeatures.Reconnect) != 0)
                    {
                        await transportChannel.ReconnectAsync(ct: ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // initialize the channel which will be created with the server.
                        transportChannel = await UaChannelBase.CreateUaBinaryChannelAsync(
                            m_configuration,
                            m_endpoint.Description,
                            m_endpoint.Configuration!,
                            m_instanceCertificateEntry?.Certificate.AddRef(),
#pragma warning disable CA2000 // ownership of the chain transfers to the channel, which disposes it
                            m_configuration.SecurityConfiguration.SendCertificateChain
                                ? CloneInstanceCertificateChain()
                                : null,
#pragma warning restore CA2000
                            channelMessageContext,
                            securityPolicies: m_securityPolicies,
                            ct).ConfigureAwait(false);

                        // disposes the existing channel.
                        TransportChannel = transportChannel;
                    }
                }

                ITransportChannel activeChannel = recoveryClient?.TransportChannel ?? TransportChannel;
                ValidateRedundantPeer(activeChannel);

                byte[] channelThumbprint = activeChannel.ChannelThumbprint;
                byte[] serverChannelCertificate = activeChannel.ServerChannelCertificate;
                byte[] clientChannelCertificate = activeChannel.ClientChannelCertificate;

                // HTTPS channels populate the server TLS certificate lazily after the first request.
                // Reconnect signs before that, so use the server certificate from the session state.
                if ((serverChannelCertificate == null || serverChannelCertificate.Length == 0) &&
                    m_serverCertificate != null)
                {
                    serverChannelCertificate = m_serverCertificate.RawData;
                }

                if ((clientChannelCertificate == null || clientChannelCertificate.Length == 0) &&
                    m_instanceCertificateEntry != null)
                {
                    clientChannelCertificate = m_instanceCertificateEntry.Certificate.RawData;
                }

                // create the client signature.
                byte[] dataToSign = securityPolicy!.GetClientSignatureData(
                    channelThumbprint,
                    m_serverNonce.ToArray(),
                    m_serverCertificate?.RawData,
                    serverChannelCertificate,
                    clientChannelCertificate,
                    m_clientNonce ?? []);

                SignatureData clientSignature = m_securityPolicies.CreateSignatureData(
                    endpoint.SecurityPolicyUri!,
                    m_instanceCertificateEntry?.Certificate!,
                    dataToSign);

                dataToSign = GetUserTokenPolicyInfo(tokenSecurityPolicyUri, securityPolicy)
                    .GetUserTokenSignatureData(
                        channelThumbprint,
                        m_serverNonce.ToArray(),
                        m_serverCertificate?.RawData,
                        serverChannelCertificate,
                        m_instanceCertificateEntry?.Certificate.RawData,
                        clientChannelCertificate,
                        m_clientNonce ?? [],
                        endpoint.SecurityMode);

                SignatureData? userTokenSignature = null;

                if (identityToken.Token is X509IdentityToken)
                {
                    userTokenSignature = await identityToken.SignAsync(
                        dataToSign,
                        tokenSecurityPolicyUri,
                        ct).ConfigureAwait(false);
                }
                else
                {
                    // encrypt token.
                    await identityToken.EncryptAsync(
                        m_serverCertificate!,
                        m_serverNonce.ToArray(),
                        tokenSecurityPolicyUri,
                        MessageContext,
                        m_eccServerEphemeralKey,
                        m_instanceCertificateEntry?.Certificate,
                        m_instanceCertificateEntry?.IssuerChain,
                        m_endpoint.Description.SecurityMode != MessageSecurityMode.None,
                        ct).ConfigureAwait(false);
                }

                m_logger.SessionREACTIVATINGSessionId(SessionId);

                RequestHeader header = CreateRequestHeaderForActivateSession(
                    tokenSecurityPolicyUri!) ??
                    new RequestHeader();

                header.TimeoutHint = kReconnectTimeout;

                using CancellationTokenSource timeoutCts = m_timeProvider
                    .CreateCancellationTokenSource(TimeSpan.FromMilliseconds(kReconnectTimeout / 2));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                    ct, timeoutCts.Token);
                try
                {
                    // reactivate session.
                    ActivateSessionResponse activateResult = await (recoveryClient ?? this).ActivateSessionAsync(
                        header,
                        clientSignature,
                        [],
                        m_preferredLocales,
                        new ExtensionObject(identityToken.Token),
                        userTokenSignature,
                        timeout.Token).ConfigureAwait(false);

                    ByteString serverNonce = activateResult.ServerNonce;
                    ValidateServerNonce(
                        serverNonce,
                        m_serverNonce,
                        m_endpoint.Description.SecurityMode);
                    ProcessResponseAdditionalHeader(
                        activateResult.ResponseHeader,
                        m_serverCertificate);
                    ArrayOf<StatusCode> certificateResults = activateResult.Results;
                    ArrayOf<DiagnosticInfo> certificateDiagnosticInfos = activateResult.DiagnosticInfos;

                    m_logger.SessionRECONNECTSessionIdCompletedSuccessfully(SessionId);

                    lock (m_lock)
                    {
                        m_previousServerNonce = m_serverNonce;
                        m_serverNonce = serverNonce;
                    }

                    // Never pass the caller token here: if it fired the session would
                    // stay Reconnecting forever and every later reconnect would fail.
                    await m_reconnectLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    if (m_engine is DefaultSubscriptionEngine engine &&
                        engine.SubscriptionManager is Subscriptions.SubscriptionManager manager)
                    {
                        manager.OnSessionReactivated();
                        manager.RecordReactivatedValueRefresh();
                    }
                    Volatile.Write(ref m_channelReactivationSkipped, false);
                    Reconnecting = false;
                    resetReconnect = false;
                    m_reconnectLock.Release();

                    StartPublishing(OperationTimeout, true);

                    await StartKeepAliveTimerAsync().ConfigureAwait(false);

                    IndicateSessionConfigurationChanged();
                    if (recoveryClient == null)
                    {
                        SchedulePostRecoveryWork();
                    }
                }
                catch (OperationCanceledException)
                    when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    var error = ServiceResult.Create(
                        StatusCodes.BadRequestTimeout,
                        "ACTIVATE SESSION timed out. {0}/{1}",
                        GoodPublishRequestCount,
                        OutstandingRequestCount);

                    m_logger.ACTIVATESESSIONASYNCTimedOutGoodRequestCount(
                        GoodPublishRequestCount,
                        OutstandingRequestCount,
                        SessionId);
                    throw new ServiceResultException(error);
                }
            }
            finally
            {
                if (resetReconnect)
                {
                    await m_reconnectLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    Reconnecting = false;
                    m_reconnectLock.Release();
                }
            }
        }

#if OPCUA_V1_CLIENT
        /// <inheritdoc/>
        public async Task<(bool, ServiceResult)> RepublishAsync(
            uint subscriptionId,
            uint sequenceNumber,
            CancellationToken ct)
        {
            using Activity? activity = CachedActivitySource.StartActivity();

            // Republish is part of the classic publish flow. The V2 subscription
            // engine republishes for its own subscriptions internally; a classic
            // subscription the V2 engine delivers to still recovers through here.
            if (m_engine is DefaultSubscriptionEngine defaultEngine)
            {
                return await RepublishToSessionSubscriptionAsync(
                    defaultEngine, subscriptionId, sequenceNumber, ct).ConfigureAwait(false);
            }
            if (m_engine is not ClassicSubscriptionEngine classicEngine)
            {
                throw new InvalidOperationException(
                    "RepublishAsync is only supported when the session uses the classic " +
                    "subscription engine. The V2 engine handles republish internally.");
            }

            // send republish request.
            var requestHeader = new RequestHeader
            {
                TimeoutHint = (uint)OperationTimeout,
                ReturnDiagnostics = (uint)(int)ReturnDiagnostics,
                RequestHandle = NewRequestHandle()
            };

            try
            {
                m_logger.RequestingRepublishAsyncSubscriptionIdSequenceNumber(
                    subscriptionId,
                    sequenceNumber,
                    SessionId);

                // request republish.
                RepublishResponse response = await ReceiveRepublishAsync(
                    requestHeader,
                    subscriptionId,
                    sequenceNumber,
                    ct)
                    .ConfigureAwait(false);
                ResponseHeader responseHeader = response.ResponseHeader;
                NotificationMessage notificationMessage = response.NotificationMessage;

                m_logger.ReceivedRepublishAsyncSubscriptionIdSequenceNumberServiceResult(
                    subscriptionId,
                    sequenceNumber,
                    responseHeader.ServiceResult,
                    SessionId);

                // process response.
                classicEngine.ProcessPublishResponse(
                    responseHeader,
                    subscriptionId,
                    default,
                    false,
                    notificationMessage,
                    republished: true);

                return (true, ServiceResult.Good);
            }
            catch (Exception e)
            {
                return classicEngine.ProcessRepublishResponseError(e, subscriptionId, sequenceNumber);
            }
        }

        /// <summary>
        /// Republishes a message for a classic subscription the V2 engine delivers
        /// to, and hands the copy to the subscription like a Publish response. The
        /// recovered message is acknowledged with the engine's next Publish request.
        /// The result follows the classic engine: a message the server no longer
        /// holds is handled, any other failure is not.
        /// </summary>
        private async Task<(bool, ServiceResult)> RepublishToSessionSubscriptionAsync(
            DefaultSubscriptionEngine engine,
            uint subscriptionId,
            uint sequenceNumber,
            CancellationToken ct)
        {
            var requestHeader = new RequestHeader
            {
                TimeoutHint = (uint)OperationTimeout,
                ReturnDiagnostics = (uint)(int)ReturnDiagnostics,
                RequestHandle = NewRequestHandle()
            };
            var context = new SessionEngineContext(this);
            // Captured before the request, so the acknowledgement cannot be
            // attributed to a subscription that replaces this one meanwhile.
            AcknowledgementScope? scope = engine.GetSessionSubscriptionScope(subscriptionId);
            try
            {
                m_logger.RequestingRepublishAsyncSubscriptionIdSequenceNumber(
                    subscriptionId,
                    sequenceNumber,
                    SessionId);
                RepublishResponse response = await ReceiveRepublishAsync(
                    requestHeader,
                    subscriptionId,
                    sequenceNumber,
                    ct)
                    .ConfigureAwait(false);
                ResponseHeader responseHeader = response.ResponseHeader;
                NotificationMessage notificationMessage = response.NotificationMessage;
                m_logger.ReceivedRepublishAsyncSubscriptionIdSequenceNumberServiceResult(
                    subscriptionId,
                    sequenceNumber,
                    responseHeader.ServiceResult,
                    SessionId);
                if (context.TryDispatchRepublishedToSessionSubscription(
                        subscriptionId,
                        notificationMessage,
                        responseHeader.StringTable,
                        scope) &&
                    notificationMessage.NotificationData.Count != 0)
                {
                    engine.QueueSessionAcknowledgement(
                        subscriptionId,
                        notificationMessage.SequenceNumber,
                        scope);
                }
                return (true, ServiceResult.Good);
            }
            catch (Exception e)
            {
                var error = new ServiceResult(e);
                bool handled = true;
                if (error.StatusCode == StatusCodes.BadEncodingLimitsExceeded)
                {
                    // The message cannot be received; release it on the server.
                    engine.QueueSessionAcknowledgement(subscriptionId, sequenceNumber, scope);
                }
                else if (error.StatusCode != StatusCodes.BadSubscriptionIdInvalid &&
                    error.StatusCode != StatusCodes.BadMessageNotAvailable)
                {
                    handled = false;
                }
                m_logger.ReceivedRepublishAsyncSubscriptionIdSequenceNumberServiceResult(
                    subscriptionId,
                    sequenceNumber,
                    error.StatusCode,
                    SessionId);
                context.OnPublishError(error, subscriptionId, sequenceNumber);
                return (handled, error);
            }
        }
#endif

        /// <summary>
        /// Recreate the subscriptions in a recreated session.
        /// </summary>
        /// <param name="transferSubscriptionTemplates">Uses Transfer service
        /// if set to <c>true</c>.</param>
        /// <param name="subscriptionsTemplate">The template for the subscriptions.</param>
        /// <param name="ct">Cancellation token to cancel operation with</param>
        /// <param name="sessionRecreatedInPlace">Set when this session object
        /// was re-activated in place, i.e. the subscriptions passed in are the
        /// live ones owned by this instance rather than fresh templates.</param>
        private async Task RecreateSubscriptionsAsync(
            bool transferSubscriptionTemplates,
            IEnumerable<Subscription> subscriptionsTemplate,
            CancellationToken ct,
            bool sessionRecreatedInPlace = false)
        {
            using Activity? activity = CachedActivitySource.StartActivity();
            bool transferred = false;
            // Per-subscription outcome of the transfer. Only an in-place
            // recreate needs it: a subscription the server did take over is
            // live on this session and must not be reset, even when the
            // transfer of a sibling failed. Null means the outcome is unknown
            // (no transfer attempted, or the transfer call itself failed), in
            // which case every subscription is treated as lost.
            HashSet<Subscription>? notTransferred = null;
            if (transferSubscriptionTemplates)
            {
                try
                {
                    HashSet<Subscription>? outcome = sessionRecreatedInPlace ? [] : null;
                    transferred = await TransferSubscriptionsCoreAsync(
                        [.. subscriptionsTemplate],
                        false,
                        sessionRecreatedInPlace,
                        outcome,
                        ct)
                        .ConfigureAwait(false);
                    notTransferred = outcome;
                }
                catch (ServiceResultException sre)
                {
                    if (sre.StatusCode == StatusCodes.BadServiceUnsupported)
                    {
                        TransferSubscriptionsOnReconnect = false;
                        m_logger.TransferSubscriptionUnsupportedTransferSubscriptionsOnReconnectSetFalse();
                    }
                    else
                    {
                        m_logger.TransferSubscriptionsFailed(sre);
                    }
                }
                catch (Exception ex)
                {
                    m_logger.UnexpectedTransferSubscriptionsError(ex);
                }
            }

            if (!transferred)
            {
                // Create the subscriptions which were not transferred.
                foreach (Subscription subscription in Subscriptions)
                {
                    if (subscription.Created)
                    {
                        if (!sessionRecreatedInPlace)
                        {
                            continue;
                        }

                        if (notTransferred != null && !notTransferred.Contains(subscription))
                        {
                            // The server took this one over (or reported it as
                            // already belonging to this session), so it is live
                            // here and must be left alone.
                            continue;
                        }

                        // Transfer was not requested or did not succeed, so the
                        // server side subscription is unreachable from the new
                        // session (Part 4 §5.14.1.3) and is left to expire on
                        // its own lifetime. Drop the stale ids and the
                        // monitored item state and create it again.
                        await subscription.ResetForSessionRecreateAsync()
                            .ConfigureAwait(false);
                    }

                    await subscription.CreateForRecoveryAsync(ct).ConfigureAwait(false);
                }
            }
        }

        /// <inheritdoc/>
        public bool AddSubscription(Subscription subscription)
        {
            ThrowIfDisposed();
            if (subscription == null)
            {
                throw new ArgumentNullException(nameof(subscription));
            }

            lock (m_lock)
            {
                if (m_subscriptions.Contains(subscription))
                {
                    return false;
                }

                subscription.Session = this;
                subscription.Telemetry = m_telemetry;
                m_subscriptions.Add(subscription);
            }

            m_SubscriptionsChanged?.Invoke(this, EventArgs.Empty);

            return true;
        }

        /// <inheritdoc/>
        public bool RemoveTransferredSubscription(Subscription subscription)
        {
            ThrowIfDisposed();
            if (subscription == null)
            {
                throw new ArgumentNullException(nameof(subscription));
            }

            bool removed = RemoveTransferredSubscriptionCore(subscription);
            if (removed)
            {
                m_SubscriptionsChanged?.Invoke(this, EventArgs.Empty);
            }
            return removed;
        }

        internal bool RemoveTransferredSubscriptionForTransfer(
            Subscription subscription,
            out List<AcknowledgementHandover> released)
        {
            ThrowIfDisposed();
            if (subscription == null)
            {
                throw new ArgumentNullException(nameof(subscription));
            }

            if (m_engine is ClassicSubscriptionEngine engine)
            {
                bool removed = engine.ReleaseAcknowledgementsOf(
                    subscription,
                    () => RemoveTransferredSubscriptionCore(subscription),
                    out released);
                if (removed)
                {
                    try
                    {
                        m_SubscriptionsChanged?.Invoke(this, EventArgs.Empty);
                    }
                    catch
                    {
                        engine.RetireReleasedAcknowledgements(released);
                        throw;
                    }
                }
                return removed;
            }

            released = [];
            return RemoveTransferredSubscription(subscription);
        }

        internal bool RestoreTransferredSubscription(
            Subscription subscription,
            List<AcknowledgementHandover> released)
        {
            ThrowIfDisposed();
            if (subscription == null)
            {
                throw new ArgumentNullException(nameof(subscription));
            }

            if (m_engine is ClassicSubscriptionEngine engine)
            {
                bool restored = engine.RestoreAcknowledgementsOf(
                    subscription,
                    released,
                    () => AddTransferredSubscriptionCore(subscription));
                if (restored)
                {
                    m_SubscriptionsChanged?.Invoke(this, EventArgs.Empty);
                }
                return restored;
            }

            return AddSubscription(subscription);
        }

        private bool RemoveTransferredSubscriptionCore(Subscription subscription)
        {
            if (subscription.Session != this)
            {
                return false;
            }

            lock (m_lock)
            {
                if (!m_subscriptions.Remove(subscription))
                {
                    return false;
                }

                subscription.Session = null;
            }
            return true;
        }

        private bool AddTransferredSubscriptionCore(Subscription subscription)
        {
            lock (m_lock)
            {
                if (m_subscriptions.Contains(subscription))
                {
                    return false;
                }
                subscription.Session = this;
                subscription.Telemetry = m_telemetry;
                m_subscriptions.Add(subscription);
            }
            return true;
        }

        /// <summary>
        /// Handles an error when validating the application instance certificate provided by the server.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected virtual void OnApplicationCertificateError(
            ByteString serverCertificate,
            ServiceResult result)
        {
            throw new ServiceResultException(result);
        }

        /// <summary>
        /// Starts a timer to check that the connection to the server is still available.
        /// </summary>
        internal async ValueTask StartKeepAliveTimerAsync()
        {
            int keepAliveInterval = m_keepAliveInterval;

            m_lastKeepAliveErrorStatusCode = StatusCodes.Good;
            UpdateLastKeepAliveTime();

            m_serverState = ServerState.Unknown;

            ArrayOf<ReadValueId> nodesToRead =
            [
                // read the server state.
                new ReadValueId
                {
                    NodeId = VariableIds.Server_ServerStatus_State,
                    AttributeId = Attributes.Value,
                    DataEncoding = QualifiedName.Null,
                    IndexRange = null
                }
            ];

            await StopKeepAliveTimerAsync().ConfigureAwait(false);

            lock (m_lock)
            {
                ThrowIfDisposed();

                if (m_keepAliveWorker == null)
                {
                    var keepAliveCancellation = new CancellationTokenSource();

                    m_keepAliveWorker = Task.Run(
                        () => OnSendKeepAliveAsync(nodesToRead, keepAliveCancellation.Token),
                        keepAliveCancellation.Token);

                    m_keepAliveCancellation?.Dispose();
                    m_keepAliveCancellation = keepAliveCancellation;
                }

                // send initial keep alive, not deferred by earlier responses.
                Volatile.Write(ref m_keepAliveDeferredFrom, 0);
                m_keepAliveTimer.Change(TimeSpan.Zero, TimeSpan.FromMilliseconds(m_keepAliveInterval));
            }
        }

        /// <inheritdoc/>
        public override void SessionCreated(NodeId sessionId, NodeId sessionCookie)
        {
            lock (m_requestContextIdentity)
            {
                RetireComplexTypes();
                base.SessionCreated(sessionId, sessionCookie);
                if (!sessionCookie.IsNull)
                {
                    m_hadSession = true;
                }
                m_requestContextGeneration++;
                ObserveServerSession(sessionId);
                RequestContextChanged?.Invoke();
            }
            RaisePendingLifecycleEvents();
        }

        /// <inheritdoc/>
        /// <remarks>
        /// A request with a null authenticationToken is a session-less
        /// invocation (OPC 10000-4 §6.3.1). Once this Session has been
        /// created, a request without token is not sent: after the Session
        /// was closed, it fails locally with Bad_SessionIdInvalid instead of
        /// reaching the Server as a session-less invocation. CreateSession
        /// and ActivateSession are not affected, unless the server session
        /// was retained for another owner: then no request is sent at all.
        /// </remarks>
        protected override void UpdateRequestHeader(IServiceRequest request, bool useDefaults)
        {
            if (IsServerSessionRetained)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSessionClosed,
                    "The server session was retained for another owner.");
            }

            base.UpdateRequestHeader(request, useDefaults);

            if (m_hadSession &&
                request.RequestHeader.AuthenticationToken.IsNull &&
                request is not (CreateSessionRequest or ActivateSessionRequest))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSessionIdInvalid,
                    "The Session has been closed.");
            }
        }

        /// <inheritdoc/>
        protected override void RequestCompleted(
            IServiceRequest request,
            IServiceResponse response,
            string serviceName)
        {
            StatusCode? sr = response?.ResponseHeader?.ServiceResult;
            if (sr != null && StatusCode.IsGood(sr.Value))
            {
                if (m_applicationOwner is Session owner)
                {
                    // Keep request accounting local, but only the current physical session owns the timer.
                    lock (owner.m_requestContextIdentity)
                    {
                        if (ReferenceEquals(owner.m_applicationClient?.Session, this) &&
                            owner.m_complexTypes?.IsCurrent == true)
                        {
                            owner.RecordSuccessfulResponse();
                        }
                    }
                }
                else
                {
                    RecordSuccessfulResponse();
                }
            }
            base.RequestCompleted(request, response!, serviceName);
        }

        /// <summary>
        /// Records the current time as the last point in time the server proved
        /// it is alive. Both the wall clock time exposed by
        /// <see cref="LastKeepAliveTime"/> and the monotonic timestamp used by
        /// <see cref="KeepAliveStopped"/> are updated.
        /// </summary>
        private void UpdateLastKeepAliveTime()
        {
            Interlocked.Exchange(
                ref m_lastKeepAliveTime,
                m_timeProvider.GetUtcNow().UtcDateTime.Ticks);
            Interlocked.Exchange(ref m_lastKeepAliveTimestamp, m_timeProvider.GetTimestamp());
        }

        /// <summary>
        /// Defers the next keep alive to one keep alive interval from now.
        /// </summary>
        /// <remarks>
        /// Called for every successful response, so it only records the time
        /// instead of moving the timer, which takes the timer queue lock. The
        /// timer callback moves the timer when it fires before the deferred time.
        /// </remarks>
        private void DeferKeepAlive()
        {
            Volatile.Write(ref m_keepAliveDeferredFrom, m_timeProvider.GetTimestamp());
        }

        /// <summary>
        /// Signals the keep alive worker unless a response arrived within the
        /// last keep alive interval. Then the timer is moved to one interval after
        /// that response, which is when moving it on every response would have
        /// made it fire.
        /// </summary>
        private void OnKeepAliveTimer()
        {
            long deferredFrom = Volatile.Read(ref m_keepAliveDeferredFrom);
            if (deferredFrom != 0)
            {
                var interval = TimeSpan.FromMilliseconds(m_keepAliveInterval);
                TimeSpan remaining = interval - m_timeProvider.GetElapsedTime(deferredFrom);
                if (remaining > TimeSpan.Zero)
                {
                    lock (m_lock)
                    {
                        if (m_keepAliveWorker != null && !Disposed)
                        {
                            try
                            {
                                m_keepAliveTimer.Change(remaining, interval);
                            }
                            catch (ObjectDisposedException)
                            {
                                // the session is being disposed
                            }
                        }
                    }
                    return;
                }
            }
            m_keepAliveEvent.Set();
        }

        /// <summary>
        /// Reset the timer used to send keep alive messages.
        /// </summary>
        private void ResetKeepAliveTimer()
        {
            lock (m_lock)
            {
                if (m_keepAliveWorker != null)
                {
                    m_keepAliveTimer.Change(TimeSpan.FromMilliseconds(m_keepAliveInterval),
                        TimeSpan.FromMilliseconds(m_keepAliveInterval));
                }
            }
        }

        /// <summary>
        /// Stops the keep alive timer.
        /// </summary>
        internal async ValueTask StopKeepAliveTimerAsync()
        {
            Task? keepAliveWorker;
            CancellationTokenSource? keepAliveCancellation;

            lock (m_lock)
            {
                ThrowIfDisposed();

                keepAliveWorker = m_keepAliveWorker;
                keepAliveCancellation = m_keepAliveCancellation;

                m_keepAliveWorker = null;
                m_keepAliveCancellation = null;

                m_keepAliveTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            if (keepAliveWorker == null)
            {
                Debug.Assert(keepAliveCancellation == null);
                return;
            }
            Debug.Assert(keepAliveCancellation != null);
            try
            {
                await keepAliveCancellation!.CancelAsync().ConfigureAwait(false);
                if (!m_inKeepAliveCallback)
                {
                    // Make sure no circular loops. Bound the wait: when the
                    // keep-alive worker is blocked inside a ReadAsync whose
                    // underlying socket operation does not honour the CT
                    // (observed on macOS net10.0 CI), awaiting the task
                    // unconditionally hangs Session teardown for the full
                    // server response timeout (up to KeepAliveInterval * 2,
                    // typically 10 s).  Race the worker against a short
                    // deadline; if it wins the race we surface its exception
                    // normally; if the deadline wins we log a warning and
                    // abandon the task — it runs on the thread pool (not a
                    // foreground thread) so it will not prevent process exit.
                    using var deadlineCts = new CancellationTokenSource();
                    Task winner = await Task
                        .WhenAny(keepAliveWorker, Task.Delay(s_keepAliveStopTimeout, deadlineCts.Token))
                        .ConfigureAwait(false);
                    // Stop the deadline timer once the worker won.
                    deadlineCts.Cancel();

                    if (winner == keepAliveWorker)
                    {
                        await keepAliveWorker.ConfigureAwait(false);
                    }
                    else
                    {
                        m_logger.KeepAliveWorkerDidNotStopWithinTimeout(
                            (int)s_keepAliveStopTimeout.TotalSeconds);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                m_logger.KeepAliveTaskDidNotStop(ex);
            }
            finally
            {
                keepAliveCancellation!.Dispose();
            }
        }

        /// <summary>
        /// Returns true while the transport can still deliver a response for a
        /// request in flight. <see cref="SessionClient.Connected"/> alone is not
        /// a transport-health check: it only reports that a session id exists,
        /// which is still the case while the peer is unreachable and the session
        /// is reconnecting or its keep alive has stopped.
        /// </summary>
        private bool CanReceiveResponses()
        {
            if (!Connected || Reconnecting || KeepAliveStopped)
            {
                return false;
            }

            ChannelState? channelState = ManagedChannel?.State;

            return channelState is null or
                ChannelState.Ready or
                ChannelState.TransportConnectedSessionReactivating;
        }

        /// <summary>
        /// Waits for outstanding publish requests to complete or cancels them.
        /// </summary>
        private async Task WaitForOrCancelOutstandingPublishRequestsAsync(CancellationToken ct)
        {
            // Snapshot the publish requests that are in flight right now. Only
            // these are waited for: the subscription engine keeps refilling the
            // publish pipeline, so counting the requests queued after the close
            // started would keep the wait running to the full timeout even
            // though everything pending at close time has long completed.
            int outstandingCount = 0;
            List<Task> pending = [];
            lock (m_outstandingRequests)
            {
                foreach (AsyncRequestState state in m_outstandingRequests)
                {
                    if (state.RequestTypeId == DataTypes.PublishRequest && !state.Defunct)
                    {
                        outstandingCount++;

                        // A response can only still arrive for a request whose
                        // task has not completed yet.
                        if (!state.Result.IsCompleted)
                        {
                            pending.Add(state.Result);
                        }
                    }
                }
            }

            if (outstandingCount == 0)
            {
                m_logger.NoOutstandingPublishRequestsCancel();
                return;
            }

            m_logger.WaitingCountOutstandingPublishRequestsComplete(outstandingCount);

            // Wait for the requests in flight, but only while a response can
            // still arrive: without a live transport the wait would just delay
            // the close by the full timeout.
            if (pending.Count > 0 &&
                CanReceiveResponses() &&
                PublishRequestCancelDelayOnCloseSession != 0)
            {
                TimeSpan waitTimeout = PublishRequestCancelDelayOnCloseSession < 0
                    ? Timeout.InfiniteTimeSpan
                    : TimeSpan.FromMilliseconds(PublishRequestCancelDelayOnCloseSession);

                using var timeoutCancellation = CancellationTokenSource
                    .CreateLinkedTokenSource(ct);
                Task completion = WhenAllCompletedAsync(pending);
                Task timeout = m_timeProvider.Delay(waitTimeout, timeoutCancellation.Token);

                Task completed = await Task.WhenAny(completion, timeout).ConfigureAwait(false);

                await timeoutCancellation.CancelAsync().ConfigureAwait(false);

                if (completed == completion)
                {
                    m_logger.AllOutstandingPublishRequestsCompleted();
                }
                else if (ct.IsCancellationRequested)
                {
                    m_logger.CancellationRequestedWhileWaitingPublishRequests();
                }
                else
                {
                    m_logger.TimeoutWaitingCountPublishRequestsComplete(pending.Count);
                }
            }

            // Cancel the publish requests that are still in flight. A request
            // whose task already completed needs no Cancel round trip.
            List<uint> requestsToCancel = [];
            lock (m_outstandingRequests)
            {
                foreach (AsyncRequestState state in m_outstandingRequests)
                {
                    if (state.RequestTypeId == DataTypes.PublishRequest &&
                        !state.Defunct &&
                        !state.Result.IsCompleted)
                    {
                        requestsToCancel.Add(state.RequestId);
                    }
                }
            }

            if (requestsToCancel.Count > 0 && CanReceiveResponses())
            {
                m_logger.CancellingCountOutstandingPublishRequests(requestsToCancel.Count);

                // Cancel each outstanding publish request
                foreach (uint requestHandle in requestsToCancel)
                {
                    try
                    {
                        var requestHeader = new RequestHeader
                        {
                            TimeoutHint = (uint)OperationTimeout
                        };

                        await CancelAsync(requestHeader, requestHandle, ct).ConfigureAwait(false);

                        m_logger.CancelledPublishRequestHandleHandle(requestHandle, SessionId);
                    }
                    catch (Exception ex)
                    {
                        // Log but don't throw - we're closing anyway
                        m_logger.ErrorCancellingPublishRequestHandleHandle(
                            ex,
                            requestHandle,
                            SessionId);
                    }
                }
            }
        }

        /// <summary>
        /// Completes once all of the supplied tasks completed, ignoring their
        /// outcome. The publish completion handler reports the failures.
        /// </summary>
        private static Task WhenAllCompletedAsync(List<Task> tasks)
        {
            return Task.WhenAll(tasks).ContinueWith(
                ObserveCompletedTask,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static void ObserveCompletedTask(Task completed)
        {
            _ = completed.Exception;
        }

        /// <summary>
        /// Removes a completed async request.
        /// </summary>
        private AsyncRequestState? RemoveRequest(Task result, uint requestId, uint typeId)
        {
            lock (m_outstandingRequests)
            {
                for (LinkedListNode<AsyncRequestState>? ii = m_outstandingRequests.First;
                    ii != null;
                    ii = ii.Next)
                {
                    if (ReferenceEquals(result, ii.Value.Result) ||
                        (requestId == ii.Value.RequestId && typeId == ii.Value.RequestTypeId))
                    {
                        AsyncRequestState state = ii.Value;
                        m_outstandingRequests.Remove(ii);
                        return state;
                    }
                }

                return null;
            }
        }

        /// <summary>
        /// Adds a new async request.
        /// </summary>
        private void AsyncRequestStarted(Task result, Activity? activity, uint requestId, uint typeId)
        {
            lock (m_outstandingRequests)
            {
                // check if the request completed asynchronously.
                AsyncRequestState? state = RemoveRequest(result, requestId, typeId);

                // add a new request.
                if (state == null)
                {
                    state = new AsyncRequestState
                    {
                        Activity = activity,
                        Defunct = false,
                        RequestId = requestId,
                        RequestTypeId = typeId,
                        Result = result,
                        Timestamp = m_timeProvider.GetTimestamp()
                    };

                    m_outstandingRequests.AddLast(state);
                }
                else
                {
                    state.Dispose();
                }
            }
        }

        /// <summary>
        /// Removes a completed async request.
        /// </summary>
        private void AsyncRequestCompleted(Task result, uint requestId, uint typeId)
        {
            lock (m_outstandingRequests)
            {
                // remove the request.
                AsyncRequestState? state = RemoveRequest(result, requestId, typeId);

                if (state != null)
                {
                    // mark any old requests as defunct (i.e. the should have returned before this request).
                    var maxAge = TimeSpan.FromMilliseconds(1000);

                    for (LinkedListNode<AsyncRequestState>? ii = m_outstandingRequests.First;
                        ii != null;
                        ii = ii.Next)
                    {
                        if (ii.Value.RequestTypeId == typeId &&
                            m_timeProvider.GetElapsedTime(
                                ii.Value.Timestamp,
                                state.Timestamp) > maxAge)
                        {
                            ii.Value.Defunct = true;
                        }
                    }

                    state.Dispose();
                }

                // add a dummy placeholder since the begin request has not completed yet.
                if (state == null)
                {
                    state = new AsyncRequestState
                    {
                        Defunct = true,
                        RequestId = requestId,
                        RequestTypeId = typeId,
                        Result = result,
                        Timestamp = m_timeProvider.GetTimestamp(),
                        Activity = null
                    };

                    m_outstandingRequests.AddLast(state);
                }
            }
        }

        /// <summary>
        /// Sends a keep alive by reading from the server.
        /// </summary>
        private async Task OnSendKeepAliveAsync(
            ArrayOf<ReadValueId> nodesToRead,
            CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && !Disposed)
            {
                await m_keepAliveEvent.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // check if session has been closed.
                    if (!Connected || Disposed)
                    {
                        continue;
                    }

                    // check if session has been closed.
                    if (Reconnecting)
                    {
                        m_logger.SessionSessionIdKeepAliveIgnoredWhileReconnecting(SessionId);
                        continue;
                    }

                    // raise error if keep alives are not coming back.
                    if (KeepAliveStopped &&
                        !OnKeepAliveError(
                            ServiceResult.Create(
                                StatusCodes.BadNoCommunication,
                                "Server not responding to keep alive requests.")
                        ))
                    {
                        continue;
                    }

                    long timeoutHint = Math.Min(2L * KeepAliveInterval, int.MaxValue);
                    var requestHeader = new RequestHeader
                    {
                        RequestHandle = NewRequestHandle(),
                        TimeoutHint = (uint)timeoutHint,
                        ReturnDiagnostics = 0
                    };

                    // Part 4 7.32: the client applies timeoutHint to the call
                    // itself. Without it the read waits for the transport's
                    // OperationTimeout (minutes) on a silent server, and no
                    // keep-alive error - hence no reconnect - is raised until then.
                    using CancellationTokenSource readTimeout =
                        m_timeProvider.CreateCancellationTokenSource(
                            TimeSpan.FromMilliseconds(timeoutHint));
                    using var readCancellation =
                        CancellationTokenSource.CreateLinkedTokenSource(ct, readTimeout.Token);
                    ReadResponse result;
                    try
                    {
                        result = await ControlServices.ReadAsync(
                            requestHeader,
                            0,
                            TimestampsToReturn.Neither,
                            nodesToRead,
                            readCancellation.Token).ConfigureAwait(false);
                    }
                    catch (Exception) when (
                        readTimeout.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadNoCommunication,
                            "Keep alive read timed out after {0} ms.",
                            timeoutHint);
                    }

                    // read the server status.
                    ArrayOf<DataValue> values = result.Results;
                    ArrayOf<DiagnosticInfo> diagnosticInfos = result.DiagnosticInfos;
                    ResponseHeader responseHeader = result.ResponseHeader;

                    ValidateResponse(values, nodesToRead);
                    ValidateDiagnosticInfos(diagnosticInfos, nodesToRead);

                    // validate value returned.
                    ServiceResult error = ValidateDataValue(
                        values[0],
                        TypeInfo.Scalars.Int32,
                        0,
                        diagnosticInfos,
                        responseHeader);

                    if (ServiceResult.IsBad(error))
                    {
                        m_logger.KeepAliveReadFailedServiceResultEndpointUrl(
                            error,
                            m_endpoint.Description?.EndpointUrl,
                            GoodPublishRequestCount,
                            OutstandingRequestCount,
                            SessionId);
                        throw new ServiceResultException(error);
                    }

                    // send notification that keep alive completed.
                    if (!values[0].WrappedValue.TryGetValue(out ServerState serverState))
                    {
                        serverState = ServerState.Unknown;
                    }
                    OnKeepAlive(serverState, (DateTime)responseHeader.Timestamp);
                }
                catch (ServiceResultException sre)
                {
                    // The transport can report cancellation of this worker as a service error.
                    if (!ct.IsCancellationRequested)
                    {
                        OnKeepAliveError(sre.Result);
                    }
                }
                catch (ObjectDisposedException) when (Disposed)
                {
                    // This should not happen, but we fail gracefully anyway
                }
                catch (TaskCanceledException)
                {
                    //expected exception type
                }
                catch (Exception e)
                {
                    m_logger.CouldNotSendKeepAliveRequest(
                        e.GetType().FullName,
                        e.Message,
                        SessionId);
                }
            }
        }

        /// <summary>
        /// Called when the server returns a keep alive response.
        /// </summary>
        protected virtual void OnKeepAlive(ServerState currentState, DateTime currentTime)
        {
            // restart publishing if keep alives recovered.
            if (KeepAliveStopped)
            {
                // ignore if already reconnecting.
                if (Reconnecting)
                {
                    return;
                }

                m_lastKeepAliveErrorStatusCode = StatusCodes.Good;
                UpdateLastKeepAliveTime();

                lock (m_outstandingRequests)
                {
                    for (LinkedListNode<AsyncRequestState>? ii = m_outstandingRequests.First;
                        ii != null;
                        ii = ii.Next)
                    {
                        if (ii.Value.RequestTypeId == DataTypes.PublishRequest)
                        {
                            ii.Value.Defunct = true;
                        }
                    }
                }

                StartPublishing(OperationTimeout, false);
            }
            else
            {
                m_lastKeepAliveErrorStatusCode = StatusCodes.Good;
                UpdateLastKeepAliveTime();
            }

            // save server state.
            m_serverState = currentState;

            KeepAliveEventHandler? callback = m_KeepAlive;

            if (callback != null)
            {
                try
                {
                    callback(this, new KeepAliveEventArgs(null, currentState, currentTime));
                }
                catch (Exception e)
                {
                    m_logger.SessionUnexpectedErrorInvokingKeepAliveCallback(e);
                }
            }
        }

        /// <summary>
        /// Called when a error occurs during a keep alive.
        /// </summary>
        protected virtual bool OnKeepAliveError(ServiceResult result)
        {
            m_lastKeepAliveErrorStatusCode = result.StatusCode;
            if (result.StatusCode == StatusCodes.BadNoCommunication)
            {
                //keep alive read timed out
                TimeSpan elapsed = m_timeProvider.GetElapsedTime(
                    Interlocked.Read(ref m_lastKeepAliveTimestamp));
                // Log the configured endpoint: ClientBase.Endpoint dereferences the
                // transport channel, which is null once the channel was detached.
                m_logger.KEEPALIVELATEDurationMsEndpointUrl(
                    elapsed.TotalMilliseconds,
                    m_endpoint.Description?.EndpointUrl,
                    GoodPublishRequestCount,
                    OutstandingRequestCount,
                    SessionId);
            }

            KeepAliveEventHandler? callback = m_KeepAlive;

            if (callback != null)
            {
                try
                {
                    m_inKeepAliveCallback = true;
                    var args = new KeepAliveEventArgs(
                        result,
                        ServerState.Unknown,
                        m_timeProvider.GetUtcNow().UtcDateTime);
                    callback(this, args);
                    return !args.CancelKeepAlive;
                }
                catch (Exception e)
                {
                    m_logger.SessionUnexpectedErrorInvokingKeepAliveCallback(e);
                }
                finally
                {
                    // Must be cleared even when the handler throws, otherwise
                    // teardown never awaits the keep alive worker.
                    m_inKeepAliveCallback = false;
                }
            }

            return true;
        }

        /// <summary>
        /// Prepare a list of subscriptions to delete.
        /// </summary>
        private bool PrepareSubscriptionsToDelete(
            IEnumerable<Subscription> subscriptions,
            List<Subscription> subscriptionsToDelete)
        {
            bool removed = false;
            lock (m_lock)
            {
                foreach (Subscription subscription in subscriptions)
                {
                    if (m_subscriptions.Remove(subscription))
                    {
                        if (subscription.Created)
                        {
                            subscriptionsToDelete.Add(subscription);
                        }

                        removed = true;
                    }
                }
            }
            return removed;
        }

        /// <summary>
        /// Prepares the list of node ids to read to fetch the namespace table.
        /// </summary>
        private static ArrayOf<ReadValueId> PrepareNamespaceTableNodesToRead()
        {
            return
            [
                // request namespace array.
                new ReadValueId
                {
                    NodeId = VariableIds.Server_NamespaceArray,
                    AttributeId = Attributes.Value
                },
                // request server array.
                new ReadValueId
                {
                    NodeId = VariableIds.Server_ServerArray,
                    AttributeId = Attributes.Value
                }
            ];
        }

        /// <summary>
        /// Updates the NamespaceTable with the result of the
        /// <see cref="PrepareNamespaceTableNodesToRead"/> read operation.
        /// Throws in case of types not matching or empty namespace
        /// array returned.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void UpdateNamespaceTable(
            ArrayOf<DataValue> values,
            ArrayOf<DiagnosticInfo> diagnosticInfos,
            ResponseHeader responseHeader)
        {
            // validate namespace array.
            ServiceResult result = ValidateDataValue(
                values[0],
                TypeInfo.Arrays.String,
                0,
                diagnosticInfos,
                responseHeader);

            if (ServiceResult.IsBad(result))
            {
                throw ServiceResultException.Create(result.StatusCode.Code,
                    "Cannot read NamespaceArray node. Validation of returned value failed.");
            }

            if (!values[0].WrappedValue.TryGetValue(out ArrayOf<string> namespaceArray) ||
                namespaceArray.IsEmpty)
            {
                throw ServiceResultException.Unexpected(
                    "Retrieved namespace list contain no entries.");
            }
            if (namespaceArray[0] != Namespaces.OpcUa)
            {
                throw ServiceResultException.Unexpected(
                    "Retrieved namespaces are missing OPC UA namespace at index 0.");
            }

            NamespaceUris.Update(namespaceArray.ToArray()!);

            if (StatusCode.IsBad(values[1].StatusCode))
            {
                // Gracefully handle not loading server array.
                m_logger.CannotReadServerArrayNodeStatusCodeSkipping(values[1].StatusCode);
                return;
            }

            // validate server array.
            result = ValidateDataValue(
                values[1],
                TypeInfo.Arrays.String,
                1,
                diagnosticInfos,
                responseHeader);

            if (ServiceResult.IsBad(result))
            {
                throw ServiceResultException.Create(result.StatusCode.Code,
                    "Cannot read ServerArray node. Validation of returned value failed.");
            }

            if (values[1].WrappedValue.TryGetValue(out ArrayOf<string> serverArray))
            {
                ServerUris.Update(serverArray.ToArray()!);
            }
        }

#if OPCUA_V1_CLIENT
        /// <summary>
        /// Sends an additional publish request.
        /// Only valid when using the classic subscription engine; the V2
        /// engine drives publishing through its own worker pool.
        /// </summary>
        public bool BeginPublish(int timeout)
        {
            if (m_engine is ClassicSubscriptionEngine classicEngine)
            {
                return classicEngine.BeginPublish(timeout);
            }
            return false;
        }
#endif

        /// <summary>
        /// Create the publish requests for the active subscriptions.
        /// </summary>
        public void StartPublishing(int timeout, bool fullQueue)
        {
            m_engine.StartPublishing(timeout, fullQueue);
        }

        /// <summary>
        /// Helper to refresh the identity (reprompt for password, refresh token) in case of a Recreate of the Session.
        /// </summary>
        /// <exception cref="ServiceResultException">Restored username credentials have not been supplied.</exception>
        public virtual void RecreateRenewUserIdentity()
        {
            if (m_RenewUserIdentity != null)
            {
                IUserIdentity renewed = m_RenewUserIdentity(this, m_identity);
                m_identity = renewed ?? new UserIdentity();
            }
            if (m_identity?.TokenHandler is UserNameIdentityTokenHandler { DecryptedPassword: null })
            {
                throw new ServiceResultException(
                    StatusCodes.BadIdentityTokenInvalid,
                    "Restored user credentials must be supplied through the snapshot Identity or RenewUserIdentity.");
            }
        }

        /// <summary>
        /// Helper to throw a recreate session exception.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static void ThrowCouldNotRecreateSessionException(Exception e, string sessionName)
        {
            throw ServiceResultException.Create(
                StatusCodes.BadCommunicationError,
                e,
                "Could not recreate session {0}:{1}",
                sessionName,
                e.Message);
        }

        /// <summary>
        /// Resolves the token policy and rejects issued tokens that would be sent without token
        /// encryption over a channel that does not provide equivalent protection.
        /// </summary>
        /// <param name="identity">The identity being activated.</param>
        /// <param name="tokenPolicy">The endpoint policy selected for the identity.</param>
        /// <param name="channelSecurityPolicyUri">The channel security policy URI.</param>
        /// <param name="channelSecurityMode">The negotiated channel security mode.</param>
        /// <param name="securityPolicies">The security policy registry used by this session.</param>
        /// <returns>The effective user-token security policy URI.</returns>
        /// <exception cref="ServiceResultException">
        /// The issued-token profile changed, the effective token policy is unsupported, or the token
        /// would not be encrypted over a sufficiently protected channel.
        /// </exception>
        internal static string ValidateIssuedTokenPolicy(
            IUserIdentity identity,
            UserTokenPolicy tokenPolicy,
            string channelSecurityPolicyUri,
            MessageSecurityMode channelSecurityMode,
            ISecurityPolicyRegistry securityPolicies)
        {
            string effectivePolicyUri = string.IsNullOrEmpty(tokenPolicy.SecurityPolicyUri)
                ? channelSecurityPolicyUri
                : tokenPolicy.SecurityPolicyUri!;

            if (identity.TokenType != UserTokenType.IssuedToken)
            {
                // The server supplies the token policy string. Resolve names and
                // aliases to the canonical policy URI so that every later compare
                // (unencrypted token guard, certificate validation, encryption)
                // sees the same value. An unknown policy cannot protect a token.
                SecurityPolicyInfo? info = securityPolicies.GetInfo(effectivePolicyUri);
                if (info != null)
                {
                    return info.Uri;
                }

                if (identity.TokenType == UserTokenType.Anonymous)
                {
                    return effectivePolicyUri;
                }

                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "The user token security policy '{0}' is not supported.",
                    effectivePolicyUri);
            }

            string? identityProfileUri = identity.IssuedTokenType?.Namespace;
            if (!string.IsNullOrEmpty(identityProfileUri) &&
                !string.Equals(
                    identityProfileUri,
                    tokenPolicy.IssuedTokenType,
                    StringComparison.Ordinal))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadIdentityTokenInvalid,
                    "The issued-token profile changed from '{0}' to '{1}'.",
                    identityProfileUri,
                    tokenPolicy.IssuedTokenType ?? "<unspecified>");
            }

            SecurityPolicyInfo? tokenSecurityPolicy = securityPolicies.GetInfo(effectivePolicyUri);
            if (tokenSecurityPolicy == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "The issued-token security policy '{0}' is not supported.",
                    effectivePolicyUri);
            }

            if (tokenSecurityPolicy.Uri == SecurityPolicies.None &&
                !MessageSecurityRules.ProvidesConfidentiality(channelSecurityMode, channelSecurityPolicyUri))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "An IssuedToken without token encryption requires a SignAndEncrypt channel.");
            }

            return tokenSecurityPolicy.Uri;
        }

        /// <summary>
        /// Finds the user token policy for the identity whose security policy,
        /// resolved like <see cref="ValidateIssuedTokenPolicy"/> resolves it,
        /// is <paramref name="effectivePolicyUri"/>. A policy with the
        /// identity's policy id is preferred.
        /// </summary>
        internal static UserTokenPolicy? FindUserTokenPolicyByEffectivePolicy(
            EndpointDescription endpoint,
            IUserIdentity identity,
            string effectivePolicyUri,
            ISecurityPolicyRegistry securityPolicies)
        {
            string channelPolicyUri = endpoint.SecurityPolicyUri ?? SecurityPolicies.None;
            string? issuedTokenType = identity.IssuedTokenType?.Namespace;
            string? policyId = identity.TokenHandler.Token.PolicyId;
            UserTokenPolicy? match = null;
            foreach (UserTokenPolicy policy in endpoint.UserIdentityTokens)
            {
                if (policy == null ||
                    policy.TokenType != identity.TokenType ||
                    (identity.TokenType == UserTokenType.IssuedToken &&
                        !string.Equals(policy.IssuedTokenType, issuedTokenType, StringComparison.Ordinal)))
                {
                    continue;
                }

                string policyUri = string.IsNullOrEmpty(policy.SecurityPolicyUri)
                    ? channelPolicyUri
                    : policy.SecurityPolicyUri!;
                if (securityPolicies.GetInfo(policyUri)?.Uri != effectivePolicyUri)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(policyId) &&
                    string.Equals(policy.PolicyId, policyId, StringComparison.Ordinal))
                {
                    return policy;
                }

                match ??= policy;
            }

            return match;
        }

        /// <summary>
        /// Validates the identity for an open call.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void OpenValidateIdentity(
            ref IUserIdentity identity,
            out UserTokenPolicy identityPolicy,
            out string securityPolicyUri,
            out bool requireEncryption)
        {
            // check connection state.
            lock (m_lock)
            {
                if (Connected)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState,
                        "Already connected to server.");
                }
            }

            securityPolicyUri = m_endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None;

            // catch security policies which are not supported by core
            if (m_securityPolicies.GetDisplayName(securityPolicyUri) == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "The chosen security policy is not supported by the client to connect to the server.");
            }

            // get the identity token.
            identity ??= new UserIdentity();

            // check that the user identity is supported by the endpoint.
            identityPolicy = m_endpoint.Description.FindUserTokenPolicy(
                identity.TokenHandler.Token.PolicyId!,
                securityPolicyUri!)!;

            bool updateIdentityPolicy = identityPolicy == null;
            // try looking up by TokenType if the policy id was not found.
            identityPolicy ??= m_endpoint.Description.FindUserTokenPolicy(
                identity.TokenType,
                identity.IssuedTokenType,
                securityPolicyUri) ??
                throw ServiceResultException.Create(
                    StatusCodes.BadIdentityTokenInvalid,
                    "Endpoint does not support the user identity type provided.");

            string effectiveTokenPolicyUri = ValidateIssuedTokenPolicy(
                identity,
                identityPolicy,
                securityPolicyUri,
                m_endpoint.Description.SecurityMode,
                m_securityPolicies);
            if (updateIdentityPolicy)
            {
                identity.TokenHandler.UpdatePolicy(identityPolicy);
            }

            EnsureUnencryptedUserNameTokenAllowed(identity, effectiveTokenPolicyUri);

            // the effective token policy is the normalized token policy URI, or
            // the channel policy when the token policy is empty.
            requireEncryption =
                securityPolicyUri != SecurityPolicies.None ||
                effectiveTokenPolicyUri != SecurityPolicies.None;
        }

        /// <summary>
        /// Rejects a UserName identity token whose password would travel in
        /// plain text, or logs a warning when the application opted in through
        /// <see cref="SecurityConfiguration.AllowUnencryptedUserNameTokens"/>.
        /// The password is unprotected when the effective user token security
        /// policy is <see cref="SecurityPolicies.None"/> and the channel does
        /// not encrypt either. TLS below an HTTPS or WSS endpoint is not message
        /// security, so it needs the opt-in as well. Every path that submits an
        /// identity token calls this before the token is encoded: the initial activation, a
        /// re-activation with a changed identity and a reconnect.
        /// </summary>
        /// <param name="identity">The identity about to be activated.</param>
        /// <param name="effectiveTokenPolicyUri">
        /// The security policy the token is protected with, after an empty
        /// user token policy was resolved to the channel security policy.
        /// </param>
        /// <exception cref="ServiceResultException"></exception>
        private void EnsureUnencryptedUserNameTokenAllowed(
            IUserIdentity identity,
            string effectiveTokenPolicyUri)
        {
            if (identity.TokenType != UserTokenType.UserName ||
                effectiveTokenPolicyUri != SecurityPolicies.None ||
                MessageSecurityRules.ProvidesConfidentiality(
                    m_endpoint.Description.SecurityMode,
                    m_endpoint.Description.SecurityPolicyUri))
            {
                return;
            }

            // The password would be sent in plain text. Legacy devices which offer
            // no encrypted user token policy can be allowed explicitly through
            // SecurityConfiguration.AllowUnencryptedUserNameTokens.
            if (!m_configuration.SecurityConfiguration.AllowUnencryptedUserNameTokens)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "A UserName identity token without token encryption requires a SignAndEncrypt channel " +
                    "(see OPC 10000-4 v1.05.07 7.40.4). " +
                    "Set SecurityConfiguration.AllowUnencryptedUserNameTokens to allow sending the password in plain text.");
            }

            m_logger.SendingUnencryptedUserNameToken(
                m_endpoint.Description.SecurityMode,
                m_endpoint.EndpointUrl);
        }

        internal static IdentitySelectionContext CreateIdentitySelectionContext(
            ApplicationConfiguration configuration,
            EndpointDescription endpoint,
            IServiceMessageContext messageContext,
            Certificate? instanceCertificate,
            ISecurityPolicyRegistry securityPolicies,
            string? overrideUserTokenPolicyUri = null,
            string? currentEphemeralKeyPolicyUri = null)
        {
            ArrayOf<string> enabledPolicies;
            if (!string.IsNullOrEmpty(overrideUserTokenPolicyUri))
            {
                enabledPolicies = [overrideUserTokenPolicyUri!];
            }
            else if (configuration.SecurityConfiguration != null &&
                !configuration.SecurityConfiguration.SupportedSecurityPolicies.IsNull)
            {
                // The channel policy was already accepted for this endpoint, so a user-token
                // policy naming it must pass the client gate too. Without this the client
                // contradicts itself and rejects the server's own policy as NotEnabledByClient
                // whenever SupportedSecurityPolicies is narrower than the negotiated channel.
                // Policies with an empty SecurityPolicyUri inherit the channel policy and are
                // already accepted unconditionally by the gate.
                enabledPolicies = UnionWithChannelPolicy(
                    configuration.SecurityConfiguration.SupportedSecurityPolicies,
                    endpoint.SecurityPolicyUri);
            }
            else
            {
                enabledPolicies = [endpoint.SecurityPolicyUri ?? SecurityPolicies.None];
            }

            CertificateKeyAlgorithm algorithm = CryptoUtils.GetCertificateKeyAlgorithm(instanceCertificate);
            return new IdentitySelectionContext(
                endpoint, endpoint.UserIdentityTokens, messageContext, enabledPolicies)
            {
                ClientInstanceCertificateAlgorithm = algorithm,
                ClientInstanceCertificateKeySize = algorithm == CertificateKeyAlgorithm.RSA
                    ? CryptoUtils.GetRsaPublicKeySize(instanceCertificate)
                    : 0,
                CurrentEphemeralKeyPolicyUri = currentEphemeralKeyPolicyUri,
                SecurityPolicyRegistry = securityPolicies
            };
        }

        /// <summary>
        /// Adds the negotiated channel security policy to the client's supported set.
        /// </summary>
        /// <param name="supportedPolicies">The configured client policies.</param>
        /// <param name="channelPolicyUri">The endpoint's channel security policy.</param>
        /// <returns>The supported policies including the channel policy.</returns>
        private static ArrayOf<string> UnionWithChannelPolicy(
            ArrayOf<string> supportedPolicies,
            string? channelPolicyUri)
        {
            if (string.IsNullOrEmpty(channelPolicyUri) || supportedPolicies.Count == 0)
            {
                return supportedPolicies;
            }

            ReadOnlySpan<string> span = supportedPolicies.Span;
            for (int ii = 0; ii < span.Length; ii++)
            {
                if (string.Equals(span[ii], channelPolicyUri, StringComparison.Ordinal))
                {
                    return supportedPolicies;
                }
            }

            string[] union = new string[supportedPolicies.Count + 1];
            span.CopyTo(union);
            union[^1] = channelPolicyUri!;
            return new ArrayOf<string>(union);
        }

        private void BuildCertificateData(
            out ByteString clientCertificateData,
            out ByteString clientCertificateChainData)
        {
            // send the application instance certificate for the client.
            clientCertificateData = ByteString.From(m_instanceCertificateEntry?.Certificate.RawData);
            clientCertificateChainData = default;

            if (m_instanceCertificateEntry != null &&
                m_configuration.SecurityConfiguration.SendCertificateChain)
            {
                // The encoded chain blob is the leaf followed by its issuers.
                clientCertificateChainData =
                    m_instanceCertificateEntry.GetEncodedChainBlob().ToByteString();
            }
        }

        /// <summary>
        /// Validates the server certificate returned.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void ValidateServerCertificateData(ByteString serverCertificateData)
        {
            if (!serverCertificateData.IsEmpty &&
                !m_endpoint.Description.ServerCertificate.IsEmpty &&
                serverCertificateData != m_endpoint.Description.ServerCertificate)
            {
                try
                {
                    // verify for certificate chain in endpoint.
                    using CertificateCollection serverCertificateChain =
                        Utils.ParseCertificateChainBlob(
                            m_endpoint.Description.ServerCertificate,
                            m_telemetry);
                    using CertificateCollection returnedCertificateChain =
                        Utils.ParseCertificateChainBlob(serverCertificateData, m_telemetry);

                    if (serverCertificateChain.Count == 0 ||
                        returnedCertificateChain.Count == 0 ||
                        !serverCertificateChain[0].RawData.AsSpan()
                            .SequenceEqual(returnedCertificateChain[0].RawData))
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadCertificateInvalid,
                            "Server did not return the certificate used to create the secure channel.");
                    }
                }
                catch (Exception)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadCertificateInvalid,
                        "Server did not return the certificate used to create the secure channel.");
                }
            }
        }

        /// <summary>
        /// Validates the server signature created with the client nonce.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void ValidateServerSignature(
            ITransportChannel activeChannel,
            Certificate? serverCertificate,
            SignatureData serverSignature,
            ByteString clientCertificateData,
            ByteString clientCertificateChainData,
            byte[]? clientNonce,
            ByteString serverNonce)
        {
            if (serverSignature == null || serverSignature.Signature.IsEmpty)
            {
                m_logger.ServerSignatureNullEmpty();
                if (m_endpoint.Description.SecurityMode != MessageSecurityMode.None)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadApplicationSignatureInvalid,
                        "The server did not sign the secured CreateSession response.");
                }
                return;
            }

            // validate the server's signature.
            SecurityPolicyInfo? securityPolicy = m_securityPolicies.GetInfo(m_endpoint.Description.SecurityPolicyUri!);

            byte[] dataToSign = securityPolicy!.GetServerSignatureData(
                activeChannel.ChannelThumbprint,
                clientNonce,
                activeChannel.ServerChannelCertificate,
                clientCertificateData.ToArray(),
                activeChannel.ClientChannelCertificate,
                serverNonce.ToArray());

            if (!m_securityPolicies.VerifySignatureData(
                    serverSignature,
                    securityPolicy,
                    serverCertificate!,
                    dataToSign))
            {
                // validate the signature with complete chain if the check with leaf certificate failed.
                if (!clientCertificateChainData.IsEmpty)
                {
                    dataToSign = securityPolicy.GetServerSignatureData(
                        activeChannel.ChannelThumbprint,
                        clientNonce,
                        activeChannel.ServerChannelCertificate,
                        clientCertificateChainData.ToArray(),
                        activeChannel.ClientChannelCertificate,
                        serverNonce.ToArray());

                    if (!m_securityPolicies.VerifySignatureData(
                            serverSignature,
                            securityPolicy,
                            serverCertificate!,
                            dataToSign))
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadApplicationSignatureInvalid,
                            "Server did not provide a correct signature for the nonce data provided by the client.");
                    }
                }
                else
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadApplicationSignatureInvalid,
                        "Server did not provide a correct signature for the nonce data provided by the client.");
                }
            }
        }

        /// <summary>
        /// Validates the ServerCertificate ApplicationUri to match the ApplicationUri
        /// of the Endpoint (Spec Part 4 5.4.1) returned by the CreateSessionResponse.
        /// Ensure the endpoint was matched in <see cref="ValidateServerEndpoints"/>
        /// with the applicationUri of the server description before the validation.
        /// </summary>
        private void ValidateServerCertificateApplicationUri(
            Certificate? serverCertificate,
            ConfiguredEndpoint endpoint)
        {
            if (serverCertificate != null)
            {
                ICertificateValidatorEx validator = m_configuration.CertificateManager;
                validator.ValidateApplicationUri(serverCertificate, endpoint);
            }
        }

        private void ValidateRedundantPeer(ITransportChannel channel)
        {
            if (RedundantPeerUri is string expectedUri)
            {
                ServerPeerIdentity.Validate(channel, m_endpoint, expectedUri);
            }
        }

        /// <summary>
        /// Validates the server endpoints returned.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private EndpointDescription ValidateServerEndpoints(
            ArrayOf<EndpointDescription> serverEndpoints,
            ArrayOf<EndpointDescription> discoveryServerEndpoints,
            ArrayOf<string> discoveryProfileUris,
            string? expectedServerApplicationUri)
        {
            // OPC 10000-4 §5.7.2.2: a Client with configured security options ignores the list.
            bool verifyWithDiscovery =
                m_configuration.ClientConfiguration?.VerifyServerEndpointsWithDiscovery != false;
            if (!discoveryServerEndpoints.IsEmpty && verifyWithDiscovery)
            {
                // Compare EndpointDescriptions returned at GetEndpoints with values returned at
                // CreateSession. Only those with the transport profile of the current
                // SecureChannel are compared (OPC 10000-4 §5.7.2.2): a server may describe its
                // endpoints on other transports differently.
                string? channelTransportProfileUri = m_endpoint.Description.TransportProfileUri;
                discoveryServerEndpoints = ConfiguredEndpoint.FilterByTransportProfile(
                    discoveryServerEndpoints, channelTransportProfileUri);

                // GetEndpoints may describe more than one Server application, CreateSession
                // returns the endpoints of this Server only. Only the discovery list is
                // filtered: every option of the signed CreateSession list must still be
                // found in it, so relabelled discovery entries cannot hide an option.
                discoveryServerEndpoints = ConfiguredEndpoint.FilterByServerApplication(
                    discoveryServerEndpoints,
                    m_endpoint.Description.Server?.ApplicationUri);
                ArrayOf<EndpointDescription> expectedServerEndpoints = default;
                if (!serverEndpoints.IsNull && !discoveryProfileUris.IsEmpty)
                {
                    // Select EndpointDescriptions with a transportProfileUri that matches the
                    // profileUris specified in the original GetEndpoints() request.
                    var expectedServerEndpointsList = new List<EndpointDescription>();
                    foreach (EndpointDescription serverEndpoint in serverEndpoints)
                    {
                        if (discoveryProfileUris.Contains(uri => uri == serverEndpoint.TransportProfileUri))
                        {
                            expectedServerEndpointsList.Add(serverEndpoint);
                        }
                    }
                    expectedServerEndpoints = expectedServerEndpointsList;
                }
                else
                {
                    expectedServerEndpoints = serverEndpoints;
                }
                expectedServerEndpoints = ConfiguredEndpoint.FilterByTransportProfile(
                    expectedServerEndpoints, channelTransportProfileUri);

                if (!HaveEquivalentServerEndpoints(
                        expectedServerEndpoints,
                        discoveryServerEndpoints))
                {
                    m_logger.ServerEndpointsDifferFromDiscovery(
                        expectedServerEndpoints.Count,
                        FormatSecurityOptions(expectedServerEndpoints),
                        discoveryServerEndpoints.Count,
                        FormatSecurityOptions(discoveryServerEndpoints));
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityChecksFailed,
                        "The security options of the ServerEndpoints returned at CreateSession " +
                        "do not match the ones returned by GetEndpoints.");
                }
            }

            // Endpoints can share a URL and differ in their transport profile only, for
            // example https-uabinary and https-uajson: prefer those with the profile of
            // the current SecureChannel (OPC 10000-4 §5.7.2.2).
            ArrayOf<EndpointDescription> channelEndpoints = ConfiguredEndpoint.FilterByTransportProfile(
                serverEndpoints,
                m_endpoint.Description.TransportProfileUri);

            // find the matching description (TBD - check domains against certificate).
            // could be a security risk.
            EndpointDescription authenticatedEndpoint =
                FindMatchingDescription(channelEndpoints, m_endpoint.Description, true) ??
                FindMatchingDescription(channelEndpoints, m_endpoint.Description, false) ??
                FindMatchingDescription(serverEndpoints, m_endpoint.Description, true) ??
                FindMatchingDescription(serverEndpoints, m_endpoint.Description, false) ??
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "Server did not return an EndpointDescription " +
                    "that matched the one used to create the secure channel.");

            if (!string.IsNullOrEmpty(expectedServerApplicationUri) &&
                !string.Equals(
                    authenticatedEndpoint.Server?.ApplicationUri,
                    expectedServerApplicationUri,
                    StringComparison.Ordinal))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "Server returned an EndpointDescription for a different application URI.");
            }

            return authenticatedEndpoint;
        }

        /// <summary>
        /// Compares the security options of the endpoints returned by CreateSession with
        /// those returned by GetEndpoints, as sets. The comparison ignores the EndpointUrl,
        /// so a Server that lists the same option once per host name or network interface
        /// in one response and once in the other is not refused. Every option of each list
        /// must be in the other one: an option that discovery removed, added or altered
        /// (security mode, policy, transport, security level or user token policies) is
        /// still found.
        /// </summary>
        internal static bool HaveEquivalentServerEndpoints(
            ArrayOf<EndpointDescription> serverEndpoints,
            ArrayOf<EndpointDescription> discoveryEndpoints)
        {
            return ContainsAllSecurityOptions(serverEndpoints, discoveryEndpoints) &&
                ContainsAllSecurityOptions(discoveryEndpoints, serverEndpoints);
        }

        /// <summary>
        /// Returns true when every endpoint of <paramref name="endpoints"/> has an
        /// endpoint with equivalent security options in <paramref name="candidates"/>.
        /// </summary>
        private static bool ContainsAllSecurityOptions(
            ArrayOf<EndpointDescription> endpoints,
            ArrayOf<EndpointDescription> candidates)
        {
            foreach (EndpointDescription endpoint in endpoints)
            {
                if (endpoint == null)
                {
                    continue;
                }

                bool found = false;
                foreach (EndpointDescription candidate in candidates)
                {
                    if (candidate != null && AreEquivalentServerEndpoints(endpoint, candidate))
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Describes the security options of the endpoints for diagnostics, without URLs.
        /// </summary>
        internal static string FormatSecurityOptions(ArrayOf<EndpointDescription> endpoints)
        {
            var builder = new StringBuilder();
            foreach (EndpointDescription endpoint in endpoints)
            {
                if (endpoint == null)
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append("; ");
                }

                builder.Append(endpoint.SecurityMode)
                    .Append(' ')
                    .Append(endpoint.SecurityPolicyUri)
                    .Append(" level ")
                    .Append(endpoint.SecurityLevel)
                    .Append(' ')
                    .Append(endpoint.TransportProfileUri)
                    .Append(" tokens [");
                bool first = true;
                foreach (UserTokenPolicy policy in endpoint.UserIdentityTokens)
                {
                    if (policy == null)
                    {
                        continue;
                    }

                    if (!first)
                    {
                        builder.Append(", ");
                    }
                    first = false;
                    builder.Append(policy.TokenType)
                        .Append(':')
                        .Append(policy.PolicyId)
                        .Append(':')
                        .Append(policy.SecurityPolicyUri);
                }
                builder.Append(']');
            }

            return builder.ToString();
        }

        private static bool AreEquivalentServerEndpoints(
            EndpointDescription serverEndpoint,
            EndpointDescription discoveryEndpoint)
        {
            return serverEndpoint.SecurityMode == discoveryEndpoint.SecurityMode &&
                string.Equals(
                    serverEndpoint.SecurityPolicyUri,
                    discoveryEndpoint.SecurityPolicyUri,
                    StringComparison.Ordinal) &&
                string.Equals(
                    serverEndpoint.TransportProfileUri,
                    discoveryEndpoint.TransportProfileUri,
                    StringComparison.Ordinal) &&
                serverEndpoint.SecurityLevel == discoveryEndpoint.SecurityLevel &&
                HaveEquivalentUserIdentityTokens(
                    serverEndpoint.UserIdentityTokens,
                    discoveryEndpoint.UserIdentityTokens);
        }

        private static bool HaveEquivalentUserIdentityTokens(
            ArrayOf<UserTokenPolicy> serverTokens,
            ArrayOf<UserTokenPolicy> discoveryTokens)
        {
            if (serverTokens.Count != discoveryTokens.Count)
            {
                return false;
            }

            var unmatchedDiscoveryTokens = discoveryTokens.ToList();

            foreach (UserTokenPolicy serverToken in serverTokens)
            {
                int matchIndex = unmatchedDiscoveryTokens.FindIndex(
                    discoveryToken => AreEquivalentUserTokenPolicies(serverToken, discoveryToken));

                if (matchIndex < 0)
                {
                    return false;
                }

                unmatchedDiscoveryTokens.RemoveAt(matchIndex);
            }

            return unmatchedDiscoveryTokens.Count == 0;
        }

        private static bool AreEquivalentUserTokenPolicies(UserTokenPolicy first, UserTokenPolicy second)
        {
            return string.Equals(
                    first.PolicyId ?? string.Empty, second.PolicyId ?? string.Empty, StringComparison.Ordinal) &&
                HaveSameUserTokenSecurity(first, second);
        }

        /// <summary>
        /// Finds the policy that differs from <paramref name="selected"/> only in its server-assigned PolicyId.
        /// </summary>
        private static UserTokenPolicy? FindRenumberedUserTokenPolicy(
            ArrayOf<UserTokenPolicy> policies,
            UserTokenPolicy selected)
        {
            foreach (UserTokenPolicy policy in policies)
            {
                if (policy != null && HaveSameUserTokenSecurity(policy, selected))
                {
                    return policy;
                }
            }
            return null;
        }

        private static bool HaveSameUserTokenSecurity(UserTokenPolicy first, UserTokenPolicy second)
        {
            return first.TokenType == second.TokenType &&
                string.Equals(
                    first.SecurityPolicyUri ?? string.Empty,
                    second.SecurityPolicyUri ?? string.Empty,
                    StringComparison.Ordinal) &&
                string.Equals(
                    first.IssuedTokenType ?? string.Empty,
                    second.IssuedTokenType ?? string.Empty,
                    StringComparison.Ordinal) &&
                string.Equals(
                    first.IssuerEndpointUrl ?? string.Empty,
                    second.IssuerEndpointUrl ?? string.Empty,
                    StringComparison.Ordinal);
        }

        /// <summary>
        /// Find and return matching application description
        /// </summary>
        /// <param name="endpointDescriptions">The descriptions to search through</param>
        /// <param name="match">The description to match</param>
        /// <param name="matchPort">Match criteria includes port</param>
        /// <returns>Matching description or null if no description is matching</returns>
        private EndpointDescription? FindMatchingDescription(
            ArrayOf<EndpointDescription> endpointDescriptions,
            EndpointDescription match,
            bool matchPort)
        {
            Uri? expectedUrl = Utils.ParseUri(match.EndpointUrl);
            for (int ii = 0; ii < endpointDescriptions.Count; ii++)
            {
                EndpointDescription serverEndpoint = endpointDescriptions[ii];
                Uri? actualUrl = Utils.ParseUri(serverEndpoint.EndpointUrl);

                if (actualUrl != null &&
                    expectedUrl != null &&
                    actualUrl.Scheme == expectedUrl.Scheme &&
                    (!matchPort || actualUrl.Port == expectedUrl.Port) &&
                    serverEndpoint.SecurityPolicyUri == m_endpoint.Description.SecurityPolicyUri &&
                    serverEndpoint.SecurityMode == m_endpoint.Description.SecurityMode)
                {
                    return serverEndpoint;
                }
            }

            return null;
        }

        /// <summary>
        /// Update the target description from the source description
        /// </summary>
        private static void UpdateDescription(
            EndpointDescription target,
            EndpointDescription source)
        {
            target.Server.ApplicationName = source.Server.ApplicationName;
            target.Server.ApplicationUri = source.Server.ApplicationUri;
            target.Server.ApplicationType = source.Server.ApplicationType;
            target.Server.ProductUri = source.Server.ProductUri;
            target.TransportProfileUri = source.TransportProfileUri;
            target.UserIdentityTokens = source.UserIdentityTokens;
        }

        /// <summary>
        /// Invokes a DeleteSubscriptions call for the specified subscriptionId.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async ValueTask DeleteSubscriptionAsync(
            uint subscriptionId,
            CancellationToken ct = default)
        {
            try
            {
                m_logger.DeletingServerSubscriptionSubscriptionIdSubscriptionId(subscriptionId, SessionId);

                // delete the subscription.
                ArrayOf<uint> subscriptionIds = [subscriptionId];

                DeleteSubscriptionsResponse response = await ControlServices.DeleteSubscriptionsAsync(
                    null,
                    subscriptionIds,
                    ct).ConfigureAwait(false);

                ResponseHeader responseHeader = response.ResponseHeader;
                ArrayOf<StatusCode> results = response.Results;
                ArrayOf<DiagnosticInfo> diagnosticInfos = response.DiagnosticInfos;

                // validate response.
                ValidateResponse(results, subscriptionIds);
                ValidateDiagnosticInfos(diagnosticInfos, subscriptionIds);

                if (StatusCode.IsBad(results[0]))
                {
                    throw new ServiceResultException(
                        GetResult(results[0], 0, diagnosticInfos, responseHeader));
                }
            }
            catch (Exception e)
            {
                m_logger.SessionUnexpectedErrorWhileDeletingSubscription(
                    e,
                    subscriptionId,
                    SessionId);
            }
        }

        /// <summary>
        /// Asynchronously load instance certificate
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private Task LoadInstanceCertificateAsync(
            bool throwIfConfigurationChangedFromLastLoad,
            CancellationToken ct = default)
        {
            return LoadInstanceCertificateAsync(
                m_endpoint,
                ct,
                throwIfConfigurationChangedFromLastLoad);
        }

        /// <summary>
        /// Asynchronously load the instance certificate for the supplied endpoint.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async Task LoadInstanceCertificateAsync(
            ConfiguredEndpoint endpoint,
            CancellationToken ct,
            bool throwIfConfigurationChangedFromLastLoad = false)
        {
            // reject before loading: a None policy given as "" or "None" would otherwise
            // fail with a misleading certificate configuration error.
            MessageSecurityRules.ThrowIfMismatch(
                endpoint.Description.SecurityMode,
                endpoint.Description.SecurityPolicyUri);

            endpoint.Description.SecurityPolicyUri ??= SecurityPolicies.None;
            if (endpoint.Description.SecurityPolicyUri == SecurityPolicies.None)
            {
                return;
            }

            if (m_instanceCertificateEntry != null &&
                m_instanceCertificateEntry.Certificate.HasPrivateKey &&
                !endpoint.Equals(m_effectiveEndpoint))
            {
                if (throwIfConfigurationChangedFromLastLoad)
                {
                    throw ServiceResultException.ConfigurationError(
                        "Configuration was changed for an active session.");
                }
                m_instanceCertificateEntry.Dispose();
                m_instanceCertificateEntry = null;
            }

            if (m_instanceCertificateEntry == null ||
                !m_instanceCertificateEntry.Certificate.HasPrivateKey)
            {
                m_instanceCertificateEntry?.Dispose();
                // Loads the certificate together with its issuer chain in one
                // step so the chain is never resolved separately.
                m_instanceCertificateEntry = await LoadInstanceCertificateEntryAsync(
                    m_configuration,
                    endpoint.Description.SecurityPolicyUri,
                    m_telemetry,
                    useCertificateRegistry: m_channelManager != null,
                    ct).ConfigureAwait(false);
                m_effectiveEndpoint = endpoint;
            }

            if (!m_instanceCertificateEntry.Certificate.HasPrivateKey)
            {
                throw ServiceResultException.ConfigurationError(
                    "Client certificate configured for security policy {0} is missing a private key.",
                    endpoint.Description.SecurityPolicyUri);
            }
        }

        /// <summary>
        /// Builds a single owned <see cref="CertificateEntry"/> from a
        /// certificate and a transport-style chain (<c>[leaf, ...issuers]</c>);
        /// the leaf is dropped from the stored issuer chain. Returns
        /// <see langword="null"/> when no certificate is supplied.
        /// Exposed to test assemblies (via <c>InternalsVisibleTo</c>).
        /// </summary>
        internal static CertificateEntry? BuildInstanceCertificateEntry(
            Certificate? certificate,
            CertificateCollection? chain)
        {
            if (certificate == null)
            {
                return null;
            }

            using var issuers = new CertificateCollection();
            if (chain != null)
            {
                foreach (Certificate cert in chain)
                {
                    // The supplied chain follows the [leaf, ...issuers]
                    // transport convention; CertificateEntry stores issuers only.
                    if (!cert.Equals(certificate))
                    {
                        issuers.Add(cert);
                    }
                }
            }

            return new CertificateEntry(
                certificate,
                issuers,
                CertificateIdentifier.GetCertificateType(certificate));
        }

        /// <summary>
        /// Returns a new owned collection holding the instance certificate
        /// followed by its issuer chain (<c>[leaf, ...issuers]</c>) as required
        /// by the transport, or <see langword="null"/> when there are no
        /// issuers to send. The caller owns and must dispose the result.
        /// </summary>
        private CertificateCollection? CloneInstanceCertificateChain()
        {
            CertificateEntry? entry = m_instanceCertificateEntry;
            return entry == null ? null : BuildTransportChain(entry);
        }

        /// <summary>
        /// Returns a new owned collection holding the entry's certificate
        /// followed by its issuer chain (<c>[leaf, ...issuers]</c>) as required
        /// by the transport, or <see langword="null"/> when there are no issuers
        /// to send. The caller owns and must dispose the result.
        /// </summary>
        internal static CertificateCollection? BuildTransportChain(CertificateEntry entry)
        {
            if (entry.IssuerChain.Count == 0)
            {
                return null;
            }

            var chain = new CertificateCollection { entry.Certificate };
            foreach (Certificate issuer in entry.IssuerChain)
            {
                chain.Add(issuer);
            }
            return chain;
        }

        /// <summary>
        /// Loads the client instance certificate together with its issuer chain
        /// for the supplied security profile, as a single owned
        /// <see cref="CertificateEntry"/> (certificate plus issuers-only chain).
        /// </summary>
        /// <remarks>
        /// Managed callers prefer the active registry. Unmanaged callers retain
        /// configured-store selection, including explicit store replacements.
        /// The returned entry owns independent references.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        internal static Task<CertificateEntry> LoadInstanceCertificateEntryAsync(
            ApplicationConfiguration configuration,
            string securityProfile,
            ITelemetryContext telemetry,
            CancellationToken ct = default)
        {
            return LoadInstanceCertificateEntryAsync(configuration, securityProfile, telemetry, false, ct);
        }

        /// <summary>
        /// Acquires a session-owned certificate and optional issuer chain
        /// from the active registry or configured store.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal static async Task<CertificateEntry> LoadInstanceCertificateEntryAsync(
            ApplicationConfiguration configuration,
            string securityProfile,
            ITelemetryContext telemetry,
            bool useCertificateRegistry,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (useCertificateRegistry && configuration.CertificateManager != null)
            {
                using CertificateEntry? registered = configuration.CertificateManager
                    .AcquireApplicationCertificateBySecurityPolicy(securityProfile);
                if (registered != null)
                {
                    if (!registered.Certificate.HasPrivateKey)
                    {
                        throw ServiceResultException.ConfigurationError(
                            "Active application certificate for security profile {0} is missing a private key.",
                            securityProfile);
                    }
                    using CertificateCollection activeIssuers =
                        configuration.SecurityConfiguration.SendCertificateChain
                        ? registered.IssuerChain.AddRef()
                        : new CertificateCollection();
                    return new CertificateEntry(
                        registered.Certificate,
                        activeIssuers,
                        registered.CertificateType);
                }
            }

            // The configured store decides which certificate is used. The key
            // configuration validation loaded is reused only when that store
            // lookup would load the same certificate from the unchanged store.
            using Certificate certificate = await configuration.SecurityConfiguration
                .FindApplicationCertificateAsync(
                    securityProfile,
                    privateKey: true,
                    telemetry,
                    configuration.CertificateManager as CertificateManager,
                    configuration.ApplicationUri,
                    configuration.CertificateManager as ICertificateStoreResolver,
                    ct).ConfigureAwait(false)
                ?? throw ServiceResultException.ConfigurationError(
                    "ApplicationCertificate for the security profile {0} cannot be found.",
                    securityProfile);

            using var issuerChain = new CertificateCollection();
            // Resolve the issuer chain only when the application is configured
            // to send it; the leaf lives in CertificateEntry.Certificate.
            if (configuration.SecurityConfiguration.SendCertificateChain &&
                configuration.CertificateManager != null)
            {
                var issuers = new List<CertificateIssuerReference>();
                try
                {
                    await configuration.CertificateManager
                        .GetIssuersAsync(certificate, issuers, ct)
                        .ConfigureAwait(false);

                    for (int i = 0; i < issuers.Count; i++)
                    {
                        issuerChain.Add(issuers[i].Certificate);
                    }
                }
                finally
                {
                    // GetIssuersAsync returns caller-owned references; the
                    // chain AddRefs each one above, so we must dispose ours.
                    for (int i = 0; i < issuers.Count; i++)
                    {
                        issuers[i].Certificate?.Dispose();
                    }
                }
            }

            // CertificateEntry AddRefs both the certificate and the chain, so
            // the returned entry is independent of the using-scoped locals.
            return new CertificateEntry(
                certificate,
                issuerChain,
                CertificateIdentifier.GetCertificateType(certificate));
        }

        /// <summary>
        /// Creates and validates the subscription ids for a transfer.
        /// </summary>
        /// <param name="subscriptions">The subscriptions to transfer.</param>
        /// <param name="sessionRecreatedInPlace">Set when this session object
        /// was re-created in place, so the subscriptions still reference it
        /// while belonging to the previous server session.</param>
        /// <returns>The subscription ids for the transfer.</returns>
        /// <exception cref="ServiceResultException">Thrown if a subscription is in invalid state.</exception>
        private ArrayOf<uint> CreateSubscriptionIdsForTransfer(
            SubscriptionCollection subscriptions,
            bool sessionRecreatedInPlace = false)
        {
            var subscriptionIds = new List<uint>();
            lock (m_lock)
            {
                foreach (Subscription subscription in subscriptions)
                {
                    // After an in-place recreate the subscriptions are still
                    // attached to this instance but belong to the previous
                    // (now invalid) server session, so the "already created on
                    // this session" guard below does not apply.
                    if (!sessionRecreatedInPlace &&
                        subscription.Created &&
                        SessionId.Equals(subscription.Session?.SessionId))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadInvalidState,
                            Utils.Format(
                                "The subscriptionId {0} is already created.",
                                subscription.Id));
                    }
                    if (subscription.TransferId == 0)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadInvalidState,
                            Utils.Format(
                                "A subscription can not be transferred due to missing transfer Id."));
                    }
                    subscriptionIds.Add(subscription.TransferId);
                }
            }
            return subscriptionIds.ToArrayOf();
        }

        /// <summary>
        /// Indicates that the session configuration has changed.
        /// </summary>
        private void IndicateSessionConfigurationChanged()
        {
            try
            {
                m_SessionConfigurationChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception e)
            {
                m_logger.UnexpectedErrorCallingSessionConfigurationChangedEventHandler(e);
            }
        }

        /// <summary>
        /// Creates a request header with additional parameters
        /// for the ecc user token security policy, if needed.
        /// </summary>
        private RequestHeader CreateRequestHeaderPerUserTokenPolicy(
            string? identityTokenSecurityPolicyUri)
        {
            var requestHeader = new RequestHeader();
            string userTokenSecurityPolicyUri = identityTokenSecurityPolicyUri ?? string.Empty;
            if (string.IsNullOrEmpty(userTokenSecurityPolicyUri))
            {
                userTokenSecurityPolicyUri = m_endpoint.Description.SecurityPolicyUri ?? SecurityPolicies.None;
            }

            m_userTokenSecurityPolicyUri = userTokenSecurityPolicyUri;

            SecurityPolicyInfo? securityPolicy = m_securityPolicies.GetInfo(userTokenSecurityPolicyUri);

            if (securityPolicy!.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None)
            {
                var parameters = new AdditionalParametersType
                {
                    Parameters =
                    [
                        new KeyValuePair
                        {
                            Key = QualifiedName.From(AdditionalParameterNames.ECDHPolicyUri),
                            Value = userTokenSecurityPolicyUri
                        }
                    ]
                };
                requestHeader.AdditionalHeader = new ExtensionObject(parameters);

                m_logger.RequestEphemeralKeyPolicy(userTokenSecurityPolicyUri);
            }

            return requestHeader;
        }

        private RequestHeader? CreateRequestHeaderForActivateSession(
            string userTokenSecurityPolicyUri)
        {
            if (string.IsNullOrEmpty(userTokenSecurityPolicyUri))
            {
                return null;
            }

            SecurityPolicyInfo? userTokenSecurityPolicy = m_securityPolicies.GetInfo(userTokenSecurityPolicyUri);

            if (userTokenSecurityPolicy!.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.None)
            {
                return null;
            }

            m_logger.RequestingNewEphmeralKeyUsingSecurityPolicyUri(userTokenSecurityPolicyUri);

            var parameters = new AdditionalParametersType
            {
                Parameters =
                [
                    new KeyValuePair
                    {
                        Key = QualifiedName.From(AdditionalParameterNames.ECDHPolicyUri),
                        Value = userTokenSecurityPolicyUri
                    }
                ]
            };

            return new RequestHeader
            {
                AdditionalHeader = new ExtensionObject(parameters)
            };
        }

        /// <summary>
        /// Create a subscription the provided item options
        /// </summary>
        protected virtual Subscription CreateSubscription(SubscriptionOptions? options = null)
        {
            return new Subscription(m_telemetry, options);
        }

        /// <summary>
        /// Process the AdditionalHeader field of a ResponseHeader
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected virtual void ProcessResponseAdditionalHeader(
            ResponseHeader responseHeader,
            Certificate? serverCertificate)
        {
            if (responseHeader != null &&
                responseHeader.AdditionalHeader.TryGetValue(out IEncodeable? e) &&
                e is AdditionalParametersType parameters)
            {
                foreach (KeyValuePair ii in parameters.Parameters)
                {
                    if (ii.Key == AdditionalParameterNames.Padding)
                    {
                        ByteString padding = ii.Value.GetByteString(default);

                        if (ii.Value.TypeInfo != TypeInfo.Scalars.ByteString || padding.IsEmpty)
                        {
                            m_logger.ServerReturnedInvalidMessagePaddingIgnored();
                        }
                        else if (padding.Length > 128)
                        {
                            m_logger.ServerReturnedSizeByteMessagePadding(padding.Length);
                        }
                        else
                        {
                            m_logger.IgnoringPaddingLengthBytes(padding.Length);
                        }

                        continue;
                    }

                    if (ii.Key == AdditionalParameterNames.ECDHKey)
                    {
                        if (ii.Value.TypeInfo == TypeInfo.Scalars.StatusCode)
                        {
                            throw new ServiceResultException(
                                ii.Value.GetStatusCode(StatusCodes.Bad),
                                "Server could not provide an ECDHKey. User authentication not possible.");
                        }

                        if (ExtensionObject.ToEncodeable(ii.Value.GetExtensionObject()) is not EphemeralKeyType key)
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadDecodingError,
                                "Server did not provide a valid ECDHKey. User authentication not possible.");
                        }

                        if (key.PublicKey.IsEmpty || key.Signature.IsEmpty)
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadDecodingError,
                                "Server did not provide a valid ECDHKey. User authentication not possible.");
                        }

                        if (serverCertificate == null || m_userTokenSecurityPolicyUri == null)
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadDecodingError,
                                "Server certificate or security policy URI is not available. " +
                                "User authentication not possible.");
                        }

                        if (!CryptoUtils.Verify(
                                new ArraySegment<byte>(key.PublicKey.ToArray()),
                                key.Signature.ToArray(),
                                serverCertificate!,
                                m_userTokenSecurityPolicyUri!))
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadDecodingError,
                                "Could not verify signature on ECDHKey. User authentication not possible.");
                        }

                        // Each activation hands out a new ephemeral key; the
                        // previous one owns an ECDiffieHellman instance and
                        // leaks unless it is disposed here.
                        m_eccServerEphemeralKey?.Dispose();
                        m_eccServerEphemeralKey = Nonce.CreateNonce(
                            m_securityPolicies.GetInfo(m_userTokenSecurityPolicyUri!)!,
                            key.PublicKey.ToArray());

                        m_logger.UpdatingServerEphemeralKeyKeyBytes(m_eccServerEphemeralKey.Data?.Length ?? 0);
                    }
                }
            }
        }

        /// <summary>
        /// The period for which the server will maintain the session if there is no communication from the client.
        /// </summary>
        protected double m_sessionTimeout;

        /// <summary>
        /// The locales that the server should use when returning localized text.
        /// </summary>
        protected ArrayOf<string> m_preferredLocales;

        /// <summary>
        /// The Application Configuration.
        /// </summary>
        protected ApplicationConfiguration m_configuration;

        /// <summary>
        /// The endpoint configured for the session.
        /// </summary>
        protected ConfiguredEndpoint m_endpoint;

        /// <summary>
        /// The endpoint used while connected to the server.
        /// </summary>
        protected ConfiguredEndpoint m_effectiveEndpoint;

        private string? m_expectedServerApplicationUri;
        private string? m_redundantPeerUri;
        private bool m_openStarted;

        /// <summary>
        /// The instance certificate together with its issuer chain.
        /// </summary>
        // CA2213: disposed in DisposeAsyncCore, the session's single async teardown path.
#pragma warning disable CA2213
        protected CertificateEntry? m_instanceCertificateEntry;
#pragma warning restore CA2213

        /// <summary>
        /// The activity source for service calls, resolved once per telemetry
        /// context: the GetActivitySource extension walks the stack to find the
        /// calling assembly, which is too expensive to repeat for every call.
        /// </summary>
        private ActivitySource CachedActivitySource
        {
            get
            {
                ITelemetryContext telemetry = m_telemetry;
                Tuple<ITelemetryContext, ActivitySource>? cached = m_activitySource;
                if (cached == null || !ReferenceEquals(cached.Item1, telemetry))
                {
                    cached = Tuple.Create(telemetry, telemetry.GetActivitySource());
                    m_activitySource = cached;
                }
                return cached.Item2;
            }
        }

        private Tuple<ITelemetryContext, ActivitySource>? m_activitySource;

        /// <summary>
        /// The session telemetry context
        /// </summary>
        protected ITelemetryContext m_telemetry;

        /// <summary>
        /// Owns the work the session dispatches off its own threads — publish
        /// notifications in particular — so a faulting subscriber is reported and
        /// nothing is still running when the session tears itself down.
        /// </summary>
        internal BackgroundTaskScope BackgroundWork { get; } =
            new(nameof(Session), AmbientMessageContext.Telemetry);

        /// <summary>
        /// Runs <paramref name="work"/> on <see cref="BackgroundWork"/> and marks
        /// the flow as owned by this session's background work, so a handler
        /// that closes or disposes the session from inside it does not wait for
        /// the drain of the very operation it runs in.
        /// </summary>
        internal bool RunBackgroundWork(string operation, Action work)
        {
            return BackgroundWork.Run(operation, _ =>
            {
                var scope = new BackgroundWorkScope(this);
                s_backgroundWorkOwner.Value = scope;
                try
                {
                    work();
                }
                finally
                {
                    // Tasks and continuations the work spawned captured the
                    // scope with the execution context: deactivate it so they
                    // do not pass as this work item once it has returned.
                    scope.Active = false;
                    s_backgroundWorkOwner.Value = null;
                }
                return default;
            });
        }

        /// <summary>
        /// Called by a wrapper (the managed session) that is asked to close or
        /// dispose from a flow that may be one of this session's background
        /// work items, before it hands the close to another flow. A dispose
        /// running on that other flow then does not wait for the drain of the
        /// work item, which is blocked on the wrapper until the close is done.
        /// </summary>
        internal void NoteCloseFromBackgroundWork()
        {
            BackgroundWorkScope? scope = CurrentBackgroundWorkScope;
            if (scope != null)
            {
                Volatile.Write(ref m_closingBackgroundWork, scope);
            }
        }

        private void RecordSuccessfulResponse()
        {
            if (StatusCode.IsGood(m_lastKeepAliveErrorStatusCode))
            {
                // Successful responses defer redundant keep-alive reads only while no error is latched.
                // A latched error still needs an actual keep-alive response to clear it.
                // The same response must also count as proof for the
                // KeepAliveStopped freshness check, otherwise the timestamp goes
                // stale while the keep alive read is perpetually deferred and the
                // first pause in traffic reports a spurious BadNoCommunication on
                // a perfectly healthy session.
                // Only a latched keep alive error suppresses the refresh, not
                // KeepAliveStopped itself: clearing the error stays the
                // responsibility of an actual keep alive response, and
                // OnKeepAlive has to still observe KeepAliveStopped to run its
                // recovery branch. Guarding on KeepAliveStopped instead would
                // also drop the evidence while the timestamp is merely stale and
                // no error has been reported yet - the keep alive read is in
                // flight, the worker is skipping while reconnecting, or its tick
                // is late - which is the very case this refresh exists for.
                UpdateLastKeepAliveTime();
                DeferKeepAlive();
            }
        }

        /// <summary>
        /// The background work item of this session the current flow runs in,
        /// or <c>null</c>.
        /// </summary>
        private BackgroundWorkScope? CurrentBackgroundWorkScope =>
            s_backgroundWorkOwner.Value is { Active: true } scope &&
            ReferenceEquals(scope.Owner, this)
                ? scope
                : null;

        /// <summary>
        /// Whether the dispose must not wait for the background work drain,
        /// because the caller is (or waits for) a work item that is still
        /// running and the drain would wait for it until it times out.
        /// </summary>
        private bool IsDisposeBlockingBackgroundWork =>
            CurrentBackgroundWorkScope != null ||
            Volatile.Read(ref m_closingBackgroundWork) is { Active: true };

        /// <summary>
        /// Marks one work item run by <see cref="RunBackgroundWork"/>.
        /// </summary>
        private sealed class BackgroundWorkScope
        {
            public BackgroundWorkScope(Session owner)
            {
                Owner = owner;
            }

            public Session Owner { get; }

            public volatile bool Active = true;
        }

        /// <summary>
        /// The background work item that runs the current flow.
        /// </summary>
        private static readonly AsyncLocal<BackgroundWorkScope?> s_backgroundWorkOwner = new();

        /// <summary>
        /// A background work item that asked a wrapper to close this session
        /// and waits for it, see <see cref="NoteCloseFromBackgroundWork"/>.
        /// </summary>
        private BackgroundWorkScope? m_closingBackgroundWork;

        /// <summary>
        /// If set to<c>true</c> then the domain in the certificate must match the endpoint used.
        /// </summary>
        protected bool m_checkDomain;

        /// <summary>
        /// The name assigned to the session.
        /// </summary>
        protected string m_sessionName;

        /// <summary>
        /// The user identity currently used for the session.
        /// </summary>
        protected IUserIdentity m_identity;

        /// <summary>
        /// Factor applied to the <see cref="m_keepAliveInterval"/> before <see cref="KeepAliveStopped"/> is set
        /// to true.
        /// </summary>
        protected int m_keepAliveIntervalFactor = 1;

        /// <summary>
        /// Time in milliseconds added to <see cref="m_keepAliveInterval"/> before <see cref="KeepAliveStopped"/>
        /// is set to true.
        /// </summary>
        protected int m_keepAliveGuardBand = 1000;

        private volatile bool m_hadSession;
        private readonly Lock m_lock = new();
        private readonly List<Subscription> m_subscriptions = [];
        private uint m_maxRequestMessageSize;

        /// <summary>Namespace provenance of subscriptions loaded before the session reconnects.</summary>
        private ServiceMessageContext? m_restoredSubscriptionContext;
        private bool m_deferNotificationDecoding = true;
        private bool m_recycleNotificationBodies;
        private bool m_notificationHandlerAttached;
        private readonly SessionSystemContext m_systemContext;
#pragma warning disable CA2213 // Disposed in DisposeAsyncCore/Dispose
        private readonly NodeCache m_nodeCache;
#pragma warning restore CA2213
        private readonly List<IUserIdentity> m_identityHistory = [];
        private byte[]? m_clientNonce;
        private ByteString m_serverNonce;
        private ByteString m_previousServerNonce;
        /// <summary>
        /// OPC 10000-4 §5.7.3.1 forbids reuse of any once-used server nonce, so retain the full
        /// Session history. This state is owned by the Session and released when it is disposed;
        /// bounding or evicting entries would allow non-consecutive nonce reuse to go undetected.
        /// </summary>
        private readonly HashSet<ByteString> m_serverNonceHistory = [];
        private ByteString m_sessionClientCertificate;
#pragma warning disable CA2213 // Disposed in Dispose method (m_serverCertificate?.Dispose() in cleanup path)
        private Certificate? m_serverCertificate;
#pragma warning restore CA2213
        private long m_lastKeepAliveTime;
        private long m_lastKeepAliveTimestamp;
        private long m_keepAliveDeferredFrom;
        private StatusCode m_lastKeepAliveErrorStatusCode;
        private ServerState m_serverState;
        private int m_keepAliveInterval;
#pragma warning disable CA2213 // Disposed in DisposeAsyncCore/Dispose
        private readonly ITimer m_keepAliveTimer;
#pragma warning restore CA2213
        private readonly AsyncAutoResetEvent m_keepAliveEvent = new();
        private Task? m_keepAliveWorker;
        private bool m_inKeepAliveCallback;
#pragma warning disable CA2213 // Disposed in DisposeAsyncCore/Dispose
        private CancellationTokenSource? m_keepAliveCancellation;
        private readonly SemaphoreSlim m_reconnectLock = new(1, 1);
#pragma warning restore CA2213
        private readonly LinkedList<AsyncRequestState> m_outstandingRequests = [];
        private string? m_userTokenSecurityPolicyUri;
#pragma warning disable CA2213 // Disposed in DisposeAsyncCore/Dispose
        private Nonce? m_eccServerEphemeralKey;
#pragma warning restore CA2213
        private bool m_disposeAsyncCalled;
        private readonly ArrayOf<EndpointDescription> m_discoveryServerEndpoints;
        private readonly ArrayOf<string> m_discoveryProfileUris;
        private readonly EndpointDescription? m_discoveryEndpointDescription;
        private new readonly ILogger m_logger;
        private readonly TimeProvider m_timeProvider;
        private readonly ISecurityPolicyRegistry m_securityPolicies;
#pragma warning disable CA2213 // Disposed in DisposeAsyncCore/Dispose
        private readonly ISubscriptionEngine m_engine;
#pragma warning restore CA2213

        /// <summary>
        /// Maximum time to wait for the keep-alive worker task to acknowledge cancellation
        /// before abandoning it. The worker runs on the thread-pool (not a foreground thread),
        /// so abandoning it does not prevent process exit. Five seconds is long enough for a
        /// cancellation-aware transport to notice the token; if the underlying socket
        /// operation ignores cancellation on the current platform the deadline fires and
        /// teardown continues without blocking.
        /// </summary>
        private static readonly TimeSpan s_keepAliveStopTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan s_cancelledOpenCloseTimeout = TimeSpan.FromSeconds(1);

        private sealed class RecoveryDiscoveryClient(ITransportChannel channel, ITelemetryContext telemetry)
            : DiscoveryClient(channel, telemetry)
        {
            protected override void Dispose(bool disposing)
            {
                ReleaseChannel();
                base.Dispose(disposing);
            }
        }

        private sealed class AsyncRequestState : IDisposable
        {
            public uint RequestTypeId { get; init; }
            public uint RequestId { get; init; }
            public long Timestamp { get; init; }
            public required Task Result { get; set; }
            public bool Defunct { get; set; }
            public required Activity? Activity { get; init; }

            public void Dispose()
            {
                Activity?.Dispose();
                Debug.Assert(Result.IsCompleted);
            }
        }

        private event KeepAliveEventHandler? m_KeepAlive;
        private event NotificationEventHandler? m_Publish;
        private event PublishErrorEventHandler? m_PublishError;
        private event EventHandler? m_SubscriptionsChanged;
        private event EventHandler? m_SessionClosing;
        private event EventHandler? m_SessionConfigurationChanged;
    }

    /// <summary>
    /// The event arguments provided when a keep alive response arrives.
    /// </summary>
    public class KeepAliveEventArgs : EventArgs
    {
        /// <summary>
        /// Creates a new instance.
        /// </summary>
        public KeepAliveEventArgs(
            ServiceResult? status,
            ServerState currentState,
            DateTime currentTime)
        {
            Status = status;
            CurrentState = currentState;
            CurrentTime = currentTime;
        }

        /// <summary>
        /// Gets the status associated with the keep alive operation.
        /// </summary>
        public ServiceResult? Status { get; }

        /// <summary>
        /// Gets the current server state.
        /// </summary>
        public ServerState CurrentState { get; }

        /// <summary>
        /// Gets the current server time.
        /// </summary>
        public DateTime CurrentTime { get; }

        /// <summary>
        /// Gets or sets a flag indicating whether the session should send another keep alive.
        /// </summary>
        public bool CancelKeepAlive { get; set; }
    }

    /// <summary>
    /// Represents the event arguments provided when a new notification message arrives.
    /// </summary>
    public class NotificationEventArgs : EventArgs
    {
        /// <summary>
        /// Creates a new instance.
        /// </summary>
        public NotificationEventArgs(
            Subscription subscription,
            NotificationMessage notificationMessage,
            ArrayOf<string> stringTable)
        {
            Subscription = subscription;
            NotificationMessage = notificationMessage;
            StringTable = stringTable;
        }

        /// <summary>
        /// Gets the subscription that the notification applies to.
        /// </summary>
        public Subscription Subscription { get; }

        /// <summary>
        /// Gets the notification message.
        /// </summary>
        public NotificationMessage NotificationMessage { get; }

        /// <summary>
        /// Gets the string table returned with the notification message.
        /// </summary>
        public ArrayOf<string> StringTable { get; }
    }

    /// <summary>
    /// Represents the event arguments provided when a publish error occurs.
    /// </summary>
    public class PublishErrorEventArgs : EventArgs
    {
        /// <summary>
        /// Creates a new instance.
        /// </summary>
        public PublishErrorEventArgs(ServiceResult status)
        {
            Status = status;
        }

        /// <summary>
        /// Creates a new instance.
        /// </summary>
        internal PublishErrorEventArgs(
            ServiceResult status,
            uint subscriptionId,
            uint sequenceNumber)
        {
            Status = status;
            SubscriptionId = subscriptionId;
            SequenceNumber = sequenceNumber;
        }

        /// <summary>
        /// Gets the status associated with the keep alive operation.
        /// </summary>
        public ServiceResult Status { get; }

        /// <summary>
        /// Gets the subscription with the message that could not be republished.
        /// </summary>
        public uint SubscriptionId { get; }

        /// <summary>
        /// Gets the sequence number for the message that could not be republished.
        /// </summary>
        public uint SequenceNumber { get; }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="Session"/>.
    /// </summary>
    internal static partial class SessionLog
    {
        [LoggerMessage(EventId = ClientEventIds.Session + 3, Level = LogLevel.Warning,
            Message = "The server nonce has not the correct length or is not random enough. The error is" +
                " suppressed by user setting or because the channel is encrypted.")]
        public static partial void WarningServerNonceHasNotCorrect(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 4, Level = LogLevel.Warning,
            Message = "The Server nonce is equal with previously returned nonce. The error is suppressed" +
                " by user setting or because the channel is encrypted.")]
        public static partial void WarningServerNonceEqualPreviouslyReturned(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 5, Level = LogLevel.Debug,
            Message = "Error stopping keep alive timer during dispose.")]
        public static partial void ErrorStoppingKeepAliveTimerDuring(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 6, Level = LogLevel.Debug,
            Message = "Error closing session during dispose.")]
        public static partial void ErrorClosingSessionDuringDispose(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 7, Level = LogLevel.Warning,
            Message = "Create session failed with client certificate NULL.")]
        public static partial void CreateSessionFailedClientCertificateNULL(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 8, Level = LogLevel.Information,
            Message = "Revised session timeout value: {SessionTimeout}, SessionId={SessionId}.")]
        public static partial void RevisedSessionTimeoutValueSessionTimeout(
            this ILogger logger,
            double sessionTimeout,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 9, Level = LogLevel.Information,
            Message = "Max response message size value: {MaxMessageSize}. Max request message size:" +
                " {MaxRequestSize}")]
        public static partial void MaxResponseMessageSizeValueMaxMessageSize(
            this ILogger logger,
            uint maxMessageSize,
            uint maxRequestSize);

        [LoggerMessage(EventId = ClientEventIds.Session + 10, Level = LogLevel.Information,
            Message = "ActivateSession result[{Index}] = {Result}, SessionId={SessionId}")]
        public static partial void ActivateSessionResultIndexResult(
            this ILogger logger,
            int index,
            StatusCode result,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 11, Level = LogLevel.Error,
            Message = "Failed to activate session - closing.")]
        public static partial void FailedActivateSessionClosing(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 12, Level = LogLevel.Error,
            Message = "Cleanup: CloseSessionAsync() or CloseChannelAsync() raised exception.")]
        public static partial void CleanupCloseSessionAsyncCloseChannelAsyncRaisedException(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 13, Level = LogLevel.Information,
            Message = "Session {SessionId} switched user-token policy: '{Previous}' -> '{Override}'.")]
        public static partial void SessionSessionIdSwitchedUserTokenPolicy(
            this ILogger logger,
            NodeId? sessionId,
            string previous,
            string @override);

        [LoggerMessage(EventId = ClientEventIds.Session + 14, Level = LogLevel.Information,
            Message = "Server rejected an in-session identity change for {SessionId}.")]
        public static partial void ServerRejectedSessionIdentityChangeSessionId(
            this ILogger logger,
            Exception? exception,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 15, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId} failed to reactivate, SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdFailedReactivate(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 16, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId} failed to resend data, SessionId={SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdFailedResendData(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 17, Level = LogLevel.Error,
            Message = "Failed to call resend data for subscriptions.")]
        public static partial void FailedCallResendDataSubscriptions(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 18, Level = LogLevel.Information,
            Message = "Session REACTIVATE of {Count} subscriptions completed. {FailCount} failed." +
                " SessionId={SessionId}")]
        public static partial void SessionREACTIVATECountSubscriptionsCompletedFailCount(
            this ILogger logger,
            int count,
            int failCount,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 19, Level = LogLevel.Information,
            Message = "No subscriptions. TransferSubscription skipped.")]
        public static partial void NoSubscriptionsTransferSubscriptionSkipped(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 20, Level = LogLevel.Error,
            Message = "TransferSubscription failed: {ServiceResult}, SessionId={SessionId}")]
        public static partial void TransferSubscriptionFailedServiceResult(
            this ILogger logger,
            StatusCode serviceResult,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 21, Level = LogLevel.Information,
            Message = "SubscriptionId {SubscriptionId} could not be moved to session {SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdCouldNotBeMoved(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 22, Level = LogLevel.Information,
            Message = "SubscriptionId {SubscriptionId} is already member of the session {SessionId}.")]
        public static partial void SubscriptionIdSubscriptionIdAlreadyMemberSession(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 23, Level = LogLevel.Error,
            Message = "SubscriptionId {SubscriptionId} failed to transfer, StatusCode={StatusCode}," +
                " SessionId={SessionId}")]
        public static partial void SubscriptionIdSubscriptionIdFailedTransferStatusCodeStatusCode(
            this ILogger logger,
            uint subscriptionId,
            StatusCode statusCode,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 24, Level = LogLevel.Error,
            Message = "Session TRANSFER ASYNC of {Count} subscriptions Failed due to unexpected Exception," +
                " SessionId={SessionId}")]
        public static partial void SessionTRANSFERASYNCCountSubscriptionsFailed(
            this ILogger logger,
            Exception? exception,
            int count,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 25, Level = LogLevel.Information,
            Message = "Session RECREATE-IN-PLACE {SessionId} starting...")]
        public static partial void SessionRECREATEPLACESessionIdStarting(this ILogger logger, NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 26, Level = LogLevel.Information,
            Message = "Session TOKEN-REUSE FAILOVER {SessionId} succeeded.")]
        public static partial void SessionTOKENREUSEFAILOVERSessionIdSucceeded(this ILogger logger, NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 27, Level = LogLevel.Information,
            Message = "Token-reuse failover reactivation failed; falling back to re-authentication.")]
        public static partial void TokenReuseFailoverReactivationFailedFalling(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 28, Level = LogLevel.Information,
            Message = "Session RECREATE-IN-PLACE completed: {OldSessionId} -> {NewSessionId}")]
        public static partial void SessionRECREATEPLACECompletedOldSessionIdNewSessionId(
            this ILogger logger,
            NodeId? oldSessionId,
            NodeId? newSessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 29, Level = LogLevel.Error,
            Message = "Session RECREATE-IN-PLACE {SessionId} failed.")]
        public static partial void SessionRECREATEPLACESessionIdFailed(
            this ILogger logger,
            Exception? exception,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 30, Level = LogLevel.Error,
            Message = "Session: Unexpected error raising SessionClosing event.")]
        public static partial void SessionUnexpectedErrorRaisingSessionClosingEvent(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 31, Level = LogLevel.Debug,
            Message = "Error closing session during Close.")]
        public static partial void ErrorClosingSessionDuringClose(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 32, Level = LogLevel.Debug,
            Message = "Error closing channel during Close")]
        public static partial void ErrorClosingChannelDuringClose(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 33, Level = LogLevel.Warning,
            Message = "Session is already attempting to reconnect.")]
        public static partial void SessionAlreadyAttemptingReconnect(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 34, Level = LogLevel.Information,
            Message = "Session RECONNECT {SessionId} starting...")]
        public static partial void SessionRECONNECTSessionIdStarting(this ILogger logger, NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 35, Level = LogLevel.Error,
            Message = "Reconnect: Endpoint does not support the user identity type provided.")]
        public static partial void ReconnectEndpointDoesNotSupportUser(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 36, Level = LogLevel.Information,
            Message = "Session REPLACING channel for {SessionId}.")]
        public static partial void SessionREPLACINGChannelSessionId(this ILogger logger, NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 37, Level = LogLevel.Information,
            Message = "Session RE-ACTIVATING {SessionId}.")]
        public static partial void SessionREACTIVATINGSessionId(this ILogger logger, NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 38, Level = LogLevel.Information,
            Message = "Session RECONNECT {SessionId} completed successfully.")]
        public static partial void SessionRECONNECTSessionIdCompletedSuccessfully(
            this ILogger logger,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 39, Level = LogLevel.Warning,
            Message = "ACTIVATE SESSION ASYNC timed out. {GoodRequestCount}/{OutstandingRequestCount}," +
                " SessionId={SessionId}")]
        public static partial void ACTIVATESESSIONASYNCTimedOutGoodRequestCount(
            this ILogger logger,
            int goodRequestCount,
            int outstandingRequestCount,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 40, Level = LogLevel.Information,
            Message = "Requesting RepublishAsync for {SubscriptionId}-{SequenceNumber}, SessionId={SessionId}")]
        public static partial void RequestingRepublishAsyncSubscriptionIdSequenceNumber(
            this ILogger logger,
            uint subscriptionId,
            uint sequenceNumber,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 41, Level = LogLevel.Information,
            Message = "Received RepublishAsync for {SubscriptionId}-{SequenceNumber}-{ServiceResult}," +
                " SessionId={SessionId}")]
        public static partial void ReceivedRepublishAsyncSubscriptionIdSequenceNumberServiceResult(
            this ILogger logger,
            uint subscriptionId,
            uint sequenceNumber,
            StatusCode serviceResult,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 42, Level = LogLevel.Error,
            Message = "Transfer subscriptions failed.")]
        public static partial void TransferSubscriptionsFailed(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 43, Level = LogLevel.Error,
            Message = "Unexpected Transfer subscriptions error.")]
        public static partial void UnexpectedTransferSubscriptionsError(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 44, Level = LogLevel.Debug,
            Message = "Keep alive task did not stop cleanly.")]
        public static partial void KeepAliveTaskDidNotStop(this ILogger logger, Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 45, Level = LogLevel.Debug,
            Message = "No outstanding publish requests to cancel.")]
        public static partial void NoOutstandingPublishRequestsCancel(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 46, Level = LogLevel.Information,
            Message = "Waiting for {Count} outstanding publish requests to complete before closing session.")]
        public static partial void WaitingCountOutstandingPublishRequestsComplete(this ILogger logger, int count);

        [LoggerMessage(EventId = ClientEventIds.Session + 47, Level = LogLevel.Debug,
            Message = "All outstanding publish requests completed.")]
        public static partial void AllOutstandingPublishRequestsCompleted(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 48, Level = LogLevel.Warning,
            Message = "Timeout waiting for {Count} publish requests to complete. Cancelling them.")]
        public static partial void TimeoutWaitingCountPublishRequestsComplete(this ILogger logger, int count);

        [LoggerMessage(EventId = ClientEventIds.Session + 49, Level = LogLevel.Warning,
            Message = "Cancellation requested while waiting for publish requests.")]
        public static partial void CancellationRequestedWhileWaitingPublishRequests(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 50, Level = LogLevel.Information,
            Message = "Cancelling {Count} outstanding publish requests.")]
        public static partial void CancellingCountOutstandingPublishRequests(this ILogger logger, int count);

        [LoggerMessage(EventId = ClientEventIds.Session + 51, Level = LogLevel.Debug,
            Message = "Cancelled publish request with handle {Handle}, SessionId={SessionId}.")]
        public static partial void CancelledPublishRequestHandleHandle(
            this ILogger logger,
            uint handle,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 52, Level = LogLevel.Warning,
            Message = "Error cancelling publish request with handle {Handle}, SessionId={SessionId}.")]
        public static partial void ErrorCancellingPublishRequestHandleHandle(
            this ILogger logger,
            Exception? exception,
            uint handle,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 53, Level = LogLevel.Warning,
            Message = "Session {SessionId}: KeepAlive ignored while reconnecting.")]
        public static partial void SessionSessionIdKeepAliveIgnoredWhileReconnecting(
            this ILogger logger,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 54, Level = LogLevel.Error,
            Message = "Keep alive read failed: {ServiceResult}, EndpointUrl={EndpointUrl}," +
                " RequestCount={Good}/{Outstanding}, SessionId={SessionId}")]
        public static partial void KeepAliveReadFailedServiceResultEndpointUrl(
            this ILogger logger,
            ServiceResult serviceResult,
            [NetworkAddress] string? endpointUrl,
            int good,
            int outstanding,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 55, Level = LogLevel.Error,
            Message = "Could not send keep alive request: {RequestType} {Message}, SessionId={SessionId}")]
        public static partial void CouldNotSendKeepAliveRequest(
            this ILogger logger,
            string? requestType,
            [SensitiveText] string message,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 56, Level = LogLevel.Error,
            Message = "Session: Unexpected error invoking KeepAliveCallback.")]
        public static partial void SessionUnexpectedErrorInvokingKeepAliveCallback(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 57, Level = LogLevel.Information,
            Message = "KEEP ALIVE LATE: {Duration}ms, EndpointUrl={EndpointUrl}," +
                " RequestCount={Good}/{Outstanding}, SessionId={SessionId}")]
        public static partial void KEEPALIVELATEDurationMsEndpointUrl(
            this ILogger logger,
            double duration,
            [NetworkAddress] string? endpointUrl,
            int good,
            int outstanding,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 58, Level = LogLevel.Error,
            Message = "Cannot read ServerArray node: {StatusCode} - skipping.")]
        public static partial void CannotReadServerArrayNodeStatusCodeSkipping(
            this ILogger logger,
            StatusCode statusCode);

        [LoggerMessage(EventId = ClientEventIds.Session + 59, Level = LogLevel.Information,
            Message = "Server signature is null or empty.")]
        public static partial void ServerSignatureNullEmpty(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 60, Level = LogLevel.Information,
            Message = "Deleting server subscription for SubscriptionId={SubscriptionId}, SessionId={SessionId}")]
        public static partial void DeletingServerSubscriptionSubscriptionIdSubscriptionId(
            this ILogger logger,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 61, Level = LogLevel.Error,
            Message = "Session: Unexpected error while deleting subscription for" +
                " SubscriptionId={SubscriptionId}, SessionId={SessionId}.")]
        public static partial void SessionUnexpectedErrorWhileDeletingSubscription(
            this ILogger logger,
            Exception? exception,
            uint subscriptionId,
            NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 62, Level = LogLevel.Error,
            Message = "Unexpected error calling SessionConfigurationChanged event handler.")]
        public static partial void UnexpectedErrorCallingSessionConfigurationChangedEventHandler(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 63, Level = LogLevel.Warning,
            Message = "Request EphemeralKey for {Policy}.")]
        public static partial void RequestEphemeralKeyPolicy(this ILogger logger, string policy);

        [LoggerMessage(EventId = ClientEventIds.Session + 64, Level = LogLevel.Information,
            Message = "Requesting new EphmeralKey using {SecurityPolicyUri}.")]
        public static partial void RequestingNewEphmeralKeyUsingSecurityPolicyUri(
            this ILogger logger,
            string securityPolicyUri);

        [LoggerMessage(EventId = ClientEventIds.Session + 65, Level = LogLevel.Warning,
            Message = "Server returned invalid message padding. Ignored.")]
        public static partial void ServerReturnedInvalidMessagePaddingIgnored(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.Session + 66, Level = LogLevel.Warning,
            Message = "Server returned a {Size}byte message padding that is too long. Ignored.")]
        public static partial void ServerReturnedSizeByteMessagePadding(this ILogger logger, int size);

        [LoggerMessage(EventId = ClientEventIds.Session + 67, Level = LogLevel.Warning,
            Message = "Ignoring Padding with {Length} Bytes")]
        public static partial void IgnoringPaddingLengthBytes(this ILogger logger, int length);

        [LoggerMessage(EventId = ClientEventIds.Session + 68, Level = LogLevel.Warning,
            Message = "Updating ServerEphemeralKey: {Key} bytes")]
        public static partial void UpdatingServerEphemeralKeyKeyBytes(this ILogger logger, int key);

        [LoggerMessage(EventId = ClientEventIds.Session + 69, Level = LogLevel.Warning,
            Message = "Keep-alive worker did not stop within {TimeoutSeconds}s after cancellation; " +
                      "abandoning it. The worker task runs on the thread pool and will not " +
                      "prevent process exit.")]
        public static partial void KeepAliveWorkerDidNotStopWithinTimeout(this ILogger logger, int timeoutSeconds);

        [LoggerMessage(EventId = ClientEventIds.Session + 70, Level = LogLevel.Warning,
            Message = "Session recreation discovery is unavailable; validating against the stored endpoint snapshot.")]
        public static partial void RecreationDiscoveryUnavailableUsingStoredSnapshot(
            this ILogger logger,
            Exception exception);

        [LoggerMessage(EventId = ClientEventIds.Session + 72, Level = LogLevel.Information,
            Message = "Closed the replaced session {SessionId} on the Server it was created on.")]
        public static partial void SessionRetiredPreviousSession(this ILogger logger, NodeId? sessionId);

        [LoggerMessage(EventId = ClientEventIds.Session + 73, Level = LogLevel.Warning,
            Message = "Sending a UserName identity token without encryption over a {SecurityMode} channel " +
                "to {EndpointUrl}. The password is transmitted in plain text. The server offers a None " +
                "user token policy on a channel that does not encrypt, which is not compliant with " +
                "OPC 10000-4 v1.05.07 7.40.4. AllowUnencryptedUserNameTokens is enabled for legacy " +
                "interoperability only.")]
        public static partial void SendingUnencryptedUserNameToken(
            this ILogger logger,
            MessageSecurityMode securityMode,
            [NetworkAddress] Uri? endpointUrl);

        [LoggerMessage(EventId = ClientEventIds.Session + 74, Level = LogLevel.Warning,
            Message = "The {ServerCount} ServerEndpoints returned at CreateSession offer other security " +
                "options than the {DiscoveryCount} endpoints returned by GetEndpoints. CreateSession: " +
                "{ServerOptions}. GetEndpoints: {DiscoveryOptions}.")]
        public static partial void ServerEndpointsDifferFromDiscovery(
            this ILogger logger,
            int serverCount,
            string serverOptions,
            int discoveryCount,
            string discoveryOptions);
    }
}
