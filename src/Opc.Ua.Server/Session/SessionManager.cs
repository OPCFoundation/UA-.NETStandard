// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Identity;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

// TODO: RCS1256 — needs polyfill for net48
#pragma warning disable RCS1256 // Invalid argument null check

namespace Opc.Ua.Server
{
    /// <summary>
    /// A generic session manager object for a server.
    /// </summary>
    public class SessionManager : ISessionManager, IServerSessionBindingProvider, IDisposable
    {
        /// <summary>
        /// Initializes the manager with its configuration.
        /// </summary>
        public SessionManager(IServerInternal server, ApplicationConfiguration configuration)
            : this(server, configuration, timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes the manager with its configuration and an explicit
        /// <see cref="TimeProvider"/>.
        /// </summary>
        /// <param name="server">The server instance.</param>
        /// <param name="configuration">The application configuration.</param>
        /// <param name="timeProvider">
        /// Optional <see cref="TimeProvider"/> used for monotonic timeout
        /// calculations and client-lockout windows. When <c>null</c>, the
        /// time provider exposed by the server (via
        /// <see cref="ITimeProviderProvider"/>) is used, falling back to
        /// <see cref="TimeProvider.System"/>.
        /// </param>
        public SessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            TimeProvider? timeProvider)
            : this(server, configuration, timeProvider, sessionMonitorWorkerDecorator: null)
        {
        }

        /// <summary>
        /// Initializes the manager with a decorator for the real session-monitor worker task.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="configuration"/> compares equal to <see langword="null"/>.
        /// </exception>
        internal SessionManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            TimeProvider? timeProvider,
            Func<Task, Task>? sessionMonitorWorkerDecorator)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
            m_logger = server.Telemetry.CreateLogger<SessionManager>();
            m_sessionMonitorWorkerDecorator = sessionMonitorWorkerDecorator;

            m_minSessionTimeout = configuration.ServerConfiguration!.MinSessionTimeout;
            m_maxSessionTimeout = configuration.ServerConfiguration.MaxSessionTimeout;
            m_maxSessionCount = configuration.ServerConfiguration.MaxSessionCount;
            m_sessionNonceLength = GetSessionNonceLength(configuration);
            m_maxFailedAuthenticationAttempts = configuration.ServerConfiguration
                .MaxFailedAuthenticationAttempts;
            m_maxRequestAge = configuration.ServerConfiguration.MaxRequestAge;
            m_httpsMutualTls = configuration.ServerConfiguration.HttpsMutualTls;
            m_maxBrowseContinuationPoints = configuration.ServerConfiguration
                .MaxBrowseContinuationPoints;
            m_maxHistoryContinuationPoints = configuration.ServerConfiguration
                .MaxHistoryContinuationPoints;
            m_maxHistoryContinuationPointValues = configuration.ServerConfiguration
                .MaxHistoryContinuationPointValues;

            // Lockout duration / failure expiration are stored in TimestampFrequency
            // ticks so they can be compared directly against TimeProvider.GetTimestamp().
            long ticksPerSecond = m_timeProvider.TimestampFrequency;
            m_lockoutDurationTicks = ticksPerSecond * 5 * 60;
            m_failureExpirationTicks = ticksPerSecond * 1 * 60;

            m_sessions = new NodeIdDictionary<Session>(m_maxSessionCount);

            // create a event to signal shutdown.
            m_shutdownEvent = new ManualResetEvent(true);
        }

        /// <summary>
        /// Gets or sets the built-in Session-less Service invocation
        /// (OPC 10000-4 §6.3). <see langword="null"/>, the default, disables
        /// it.
        /// </summary>
        /// <remarks>
        /// While set, the Session-less requests of this manager are limited by
        /// <see cref="SessionlessInvocationOptions.MaxConcurrentRequests"/> and
        /// <see cref="SessionlessInvocationOptions.MaxConcurrentRequestsPerChannel"/>.
        /// Setting it starts a new budget.
        /// </remarks>
        public SessionlessInvocationOptions? SessionlessInvocation
        {
            get => Volatile.Read(ref m_sessionlessBudget)?.Options;
            set => Volatile.Write(
                ref m_sessionlessBudget,
                value != null ? new SessionlessRequestBudget(value) : null);
        }

        /// <summary>
        /// Gets the cancellation token owned by the running session monitor.
        /// </summary>
        /// <exception cref="InvalidOperationException">The session monitor is not running.</exception>
        internal CancellationToken SessionMonitorCancellationToken =>
            (m_workerCts ?? throw new InvalidOperationException("The session monitor is not running.")).Token;

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Unsubscribe from RoleManager configuration events before
                // tearing down sessions to avoid late-stage callbacks racing
                // with disposal.
                lock (m_roleSubscriptionLock)
                {
                    m_roleSubscriptionDisposed = true;
                    IRoleManager? subscribed = m_subscribedRoleManager;
                    m_subscribedRoleManager = null;
                    subscribed?.RoleConfigurationChanged -= OnRoleConfigurationChanged;
                }

                CloseAllSessions();

                m_shutdownEvent.Set();
                m_shutdownEvent.Dispose();
                m_semaphoreSlim.Dispose();
                m_workerCts?.Cancel();
                m_workerCts?.Dispose();
                m_workerCts = null;
            }
        }

        /// <summary>
        /// Starts the session manager.
        /// </summary>
        public virtual async ValueTask StartupAsync(CancellationToken cancellationToken = default)
        {
            await m_semaphoreSlim.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                lock (m_bindingsLock)
                {
                    m_stopping = false;
                }

                // start thread to monitor sessions.
                m_shutdownEvent.Reset();

                // Recreated on every startup: a token source cannot be reset once
                // ShutdownAsync has cancelled it, and the manager supports restart.
                m_workerCts?.Dispose();
                m_workerCts = new CancellationTokenSource();

                Task worker = StartSessionMonitor(m_workerCts.Token);
                m_monitorWorkerTask = m_sessionMonitorWorkerDecorator is { } decorate ? decorate(worker) : worker;
            }
            finally
            {
                m_semaphoreSlim.Release();
            }
        }

        /// <summary>
        /// Starts the session monitor loop and returns a task that completes when the
        /// loop has actually exited.
        /// </summary>
        /// <remarks>
        /// The inner <c>AsTask</c> plus <c>Unwrap</c> matter: <see cref="Task.Factory"/>
        /// hands back a task that completes as soon as the loop first yields, so
        /// awaiting the raw <see cref="Task.Factory"/> result would only await the
        /// scheduling of the loop and let shutdown race ahead of it.
        /// </remarks>
        private Task StartSessionMonitor(CancellationToken cancellationToken)
        {
            return Task.Factory.StartNew(
                    static state =>
                    {
                        (SessionManager manager, CancellationToken ct) =
                            ((SessionManager, CancellationToken))state!;
                        return manager
                            .MonitorSessionsAsync(manager.m_minSessionTimeout, ct)
                            .AsTask();
                    },
                    (this, cancellationToken),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
                    TaskScheduler.Default)
                .Unwrap();
        }

        /// <summary>
        /// Stops the session manager and closes all sessions, waiting for the session
        /// monitor loop to exit before returning.
        /// </summary>
        public virtual async ValueTask ShutdownAsync(CancellationToken cancellationToken = default)
        {
            // stop the monitoring loop.
            m_shutdownEvent.Set();

            // Cancel so the monitor's inter-cycle delay is abandoned immediately
            // instead of running to the end of its sleep cycle.
            var failures = new List<Exception>();
            try
            {
                m_workerCts?.Cancel();
            }
            catch (Exception failure) when (failure is not OutOfMemoryException)
            {
                failures.Add(failure);
            }

            Task? monitorWorkerTask = m_monitorWorkerTask;
            if (monitorWorkerTask is not null)
            {
                try
                {
                    await monitorWorkerTask.ConfigureAwait(false);
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    failures.Add(failure);
                }
                m_monitorWorkerTask = null;
            }

            m_workerCts?.Dispose();
            m_workerCts = null;
            if (failures.Count != 0)
            {
                throw new AggregateException("The session-monitor worker failed during shutdown.", failures);
            }

            // Sessions still open at shutdown are closed like any other session: the Closing
            // event is raised, the SessionDiagnostics node is removed and the session count
            // is decremented, rather than the sessions only being disposed.
            foreach (Session session in DetachAllSessions())
            {
                // The monitor has stopped, so no timeout can claim the session any more. A
                // session a client close or a timeout claimed before is audited by that close;
                // every other session is terminated by the server, which is audited once per
                // session (OPC 10000-5 6.4.7) through the same close claim.
                bool terminated = SessionTermination.TryClaimClose(session);
                try
                {
                    RaiseSessionEvent(session, SessionEventReason.Closing);
                    await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    m_logger.FailedToCloseSessionAtShutdown(e, session.Id);
                }
                finally
                {
                    session.Dispose();
                    m_server.UpdateServerDiagnostics(diagnostics => diagnostics.CurrentSessionCount--);
                    if (terminated)
                    {
                        m_server.ReportAuditCloseSessionEvent(null!, session, m_logger, "Session/Terminated");
                    }
                }
            }
        }

        /// <summary>
        /// Disposes every tracked session and empties the session table.
        /// </summary>
        private void CloseAllSessions()
        {
            foreach (Session session in DetachAllSessions())
            {
                session.Dispose();
            }
        }

        /// <summary>
        /// Stops admitting sessions and empties the session table.
        /// </summary>
        /// <returns>The sessions that were tracked.</returns>
        private List<Session> DetachAllSessions()
        {
            var sessions = new List<Session>();
            lock (m_bindingsLock)
            {
                m_stopping = true;
                foreach (KeyValuePair<NodeId, Session> sessionKeyValue in m_sessions)
                {
                    if (sessionKeyValue.Value != null)
                    {
                        sessions.Add(sessionKeyValue.Value);
                    }
                }
                m_sessions.Clear();
                m_channelSessionCounts.Clear();
            }
            return sessions;
        }

        /// <summary>
        /// Creates a new session.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public virtual async ValueTask<CreateSessionResult> CreateSessionAsync(
            OperationContext context,
            Certificate serverCertificate,
            string? sessionName,
            ByteString clientNonce,
            ApplicationDescription? clientDescription,
            string? endpointUrl,
            Certificate? clientCertificate,
            CertificateCollection? clientCertificateChain,
            double requestedSessionTimeout,
            uint maxResponseMessageSize,
            CancellationToken cancellationToken = default)
        {
            NodeId sessionId = default;
            NodeId authenticationToken;
            ByteString serverNonce;
            double revisedSessionTimeout = requestedSessionTimeout;

            Session session;
            Nonce? tempNonce = null;
            Nonce? serverNonceObject = null;
            bool reserved = false;

            // A request that is rejected for a duplicate clientNonce must not close
            // another Session to make room for itself, so the nonce is checked before
            // the cap eviction. The check under the lock below stays authoritative
            // for concurrent creations.
            ThrowIfClientNonceInUse(context, clientNonce);

            // Part 4 5.7.2.1: at the cap, the oldest Session that was never
            // activated is closed to make room, so Sessions that are created
            // and abandoned cannot lock legitimate Clients out.
            await EvictNonActivatedSessionsAtCapAsync(cancellationToken).ConfigureAwait(false);

            await m_semaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // check session count.
                if (m_maxSessionCount > 0 && m_sessions.Count >= m_maxSessionCount)
                {
                    throw new ServiceResultException(StatusCodes.BadTooManySessions);
                }

                // check for same Nonce in another session.
                ThrowIfClientNonceInUse(context, clientNonce);

                // always assign a hard-to-guess id. A secure channel id does not
                // make a sequential token safe: HTTPS (and the HTTPS hosted
                // WebSocket profiles) share one SecureChannelId between every
                // client of a listener, so the token is the only secret that
                // binds a request to its session (Part 6 7.4.1, Part 4 7.35).
                byte[] token = Nonce.CreateRandomNonceData(32);
                authenticationToken = new NodeId(token.ToByteString());

                // CreateSession is reached only after a secure channel is bound.
                SecureChannelContext channelContext = context.ChannelContext!;

                // determine session timeout. Every comparison with NaN is false,
                // so NaN is revised explicitly instead of being returned as the
                // revisedSessionTimeout (Part 4 5.7.2.2).
                if (double.IsNaN(requestedSessionTimeout))
                {
                    revisedSessionTimeout = m_minSessionTimeout;
                }
                else if (requestedSessionTimeout > m_maxSessionTimeout)
                {
                    revisedSessionTimeout = m_maxSessionTimeout;
                }

                if (requestedSessionTimeout < m_minSessionTimeout)
                {
                    revisedSessionTimeout = m_minSessionTimeout;
                }

                // create server nonce.
                tempNonce = Nonce.CreateNonce(m_sessionNonceLength, enforceMinimumLength: false);
                serverNonceObject = tempNonce;

                // assign client name (Part 4 5.7.2.2). The session id is only
                // assigned by InitializeAsync, so a separate counter keeps the
                // names (and the diagnostics BrowseNames) distinct. It is not
                // derived from the authentication token, which must stay secret.
                if (string.IsNullOrEmpty(sessionName))
                {
                    sessionName = Utils.Format(
                        "Session {0}",
                        Utils.IncrementIdentifier(ref m_lastSessionNameId));
                }

                // create instance of session.
                var proposed = new SessionCreationParameters
                {
                    Context = context,
                    ServerCertificate = serverCertificate,
                    AuthenticationToken = authenticationToken,
                    ClientNonce = clientNonce,
                    ServerNonce = serverNonceObject,
                    SessionName = sessionName!,
                    ClientDescription = clientDescription!,
                    EndpointUrl = endpointUrl!,
                    ClientCertificate = clientCertificate,
                    ClientCertificateChain = clientCertificateChain,
                    SessionTimeout = revisedSessionTimeout
                };
                SessionCreationParameters parameters = ConfigureNewSession(proposed);
                EnsureSecurityParametersUnchanged(proposed, parameters);

                // The response reports the timeout the session runs with, also when
                // ConfigureNewSession changed it.
                revisedSessionTimeout = parameters.SessionTimeout;
                session = CreateSession(parameters);
                tempNonce = null; // ownership transferred to session

                // bound the values the history continuation points of the session may buffer.
                session.HistoryContinuationPoints.MaxHistoryValues = m_maxHistoryContinuationPointValues;

                // A client certificate whose validation error was accepted establishes
                // no trusted application identity. Recorded before the session is
                // published, so a concurrent request, role evaluation or a derived
                // manager mirroring the session never reads it as validated.
                if (context.Execution.ClientCertificateErrorAccepted)
                {
                    ClientCertificateProvenance.SetValidated(session, false);
                }

                // Part 5 12.11: MaxResponseMessageSize is a mandatory field of
                // SessionDiagnosticsDataType and reports the CreateSession request
                // value. Set before InitializeAsync publishes the diagnostics node.
                session.UpdateDiagnostics(d => d.MaxResponseMessageSize = maxResponseMessageSize);

                m_sessionActivationStates.Add(
                    session,
                    new SessionActivationState(
                        // empty rather than null for an unsecured channel, as before
                        channelContext.ClientChannelCertificate.IsNull
                            ? ByteString.Empty
                            : channelContext.ClientChannelCertificate,
                        channelContext.EndpointDescription!.SecurityPolicyUri ??
                        SecurityPolicies.None,
                        channelContext.EndpointDescription.SecurityMode));

                // Reserve the session slot while holding the lock so the session
                // count cap and client-nonce uniqueness stay enforced atomically.
                // The expensive asynchronous part (registering the session
                // diagnostics node) runs after the lock is released, so it no
                // longer serializes every concurrent CreateSession/ActivateSession
                // behind the session-manager lock. m_sessions is a concurrent
                // dictionary; the lock is only needed for the check-then-add
                // atomicity above.
                bool stopping;
                lock (m_bindingsLock)
                {
                    stopping = m_stopping;
                    if (!stopping)
                    {
                        if (!m_sessions.TryAdd(authenticationToken, session))
                        {
                            throw new ServiceResultException(StatusCodes.BadTooManySessions);
                        }
                        reserved = true;
                    }
                }
                if (stopping)
                {
                    serverNonceObject.Dispose();
                    session.Dispose();
                    throw new ServiceResultException(StatusCodes.BadServerHalted);
                }
            }
            finally
            {
                tempNonce?.Dispose();
                m_semaphoreSlim.Release();
            }

            // complete the asynchronous part of session creation
            // (registers the session diagnostics node and sets Id) outside the
            // global session-manager lock.
            try
            {
                await session.InitializeAsync(context, cancellationToken)
                    .ConfigureAwait(false);
                if (!m_sessions.TryGetValue(authenticationToken, out Session? current) ||
                    !ReferenceEquals(current, session))
                {
                    throw new ServiceResultException(StatusCodes.BadSessionClosed);
                }
            }
            catch
            {
                if (reserved)
                {
                    lock (m_bindingsLock)
                    {
                        if (m_sessions.TryGetValue(authenticationToken, out Session? current) &&
                            ReferenceEquals(current, session))
                        {
                            m_sessions.TryRemove(authenticationToken, out _);
                            if (m_sessionActivationStates.TryGetValue(session, out SessionActivationState? state))
                            {
                                RemoveSessionBinding(state);
                            }
                        }
                    }
                }
                serverNonceObject.Dispose();
                session.Dispose();
                throw;
            }

            // get the session id.
            sessionId = session.Id;
            serverNonce = serverNonceObject.Data.ToByteString();

            // raise session related event.
            RaiseSessionEvent(session, SessionEventReason.Created);

            // return session.
            return new CreateSessionResult
            {
                Session = session,
                SessionId = sessionId,
                AuthenticationToken = authenticationToken,
                RevisedSessionTimeout = revisedSessionTimeout,
                ServerNonce = serverNonce
            };
        }

        /// <summary>
        /// Rejects a clientNonce that another Session already uses with
        /// Bad_NonceInvalid (Part 4 5.7.2.2). A None channel does not require a
        /// random nonce, so a client reusing one there is not rejected.
        /// </summary>
        private void ThrowIfClientNonceInUse(OperationContext context, ByteString clientNonce)
        {
            if (clientNonce.IsEmpty ||
                context.ChannelContext?.EndpointDescription?.SecurityMode == MessageSecurityMode.None)
            {
                return;
            }

            // iterate over key/value pairs in the dictionary with a thread safe iterator
            foreach (KeyValuePair<NodeId, Session> sessionKeyValueIterator in m_sessions)
            {
                ByteString sessionClientNonce =
                    sessionKeyValueIterator.Value?.ClientNonce ?? default;
                if (sessionClientNonce == clientNonce)
                {
                    throw new ServiceResultException(StatusCodes.BadNonceInvalid);
                }
            }
        }

        /// <summary>
        /// Activates an existing session
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public virtual async ValueTask<(bool IdentityContextChanged, ByteString ServerNonce, ServiceResult ActivationStatus)> ActivateSessionAsync(
            OperationContext context,
            NodeId authenticationToken,
            SignatureData? clientSignature,
            ExtensionObject userIdentityToken,
            SignatureData? userTokenSignature,
            ArrayOf<string> localeIds,
            CancellationToken cancellationToken = default)
        {
            Session? session = null;
            Session? restoredSession = null;
            Session? admittedRestore = null;
            bool activated = false;
            IUserIdentityTokenHandler? newIdentity = null;
            SemaphoreSlim? activationLock = null;
            ByteString serverNonce = default;
            ServiceResult activationStatus = ServiceResult.Good;
            string? clientUserId = null;
            UserTokenType clientUserTokenType = UserTokenType.Anonymous;
            long activationSequence = 0;
            bool contextChanged = false;

            // fast path no lock
            if (!m_sessions.TryGetValue(authenticationToken, out _) && !SupportsSessionRestore)
            {
                throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
            }
            PendingRestore? pendingRestore = null;
            if (!m_sessions.TryGetValue(authenticationToken, out _) && SupportsSessionRestore)
            {
                (pendingRestore, restoredSession) = await JoinRestoreAsync(
                    authenticationToken,
                    context,
                    cancellationToken).ConfigureAwait(false);
            }

            Nonce? serverNonceObject = null;
            try
            {
                bool sessionExpired;
                // The global lock guards the session-manager dictionary and
                // session lifecycle (lookup, lockout, expiry). It is deliberately
                // released before the client-signature verification below:
                // ValidateBeforeActivate only touches this session's own state
                // (guarded by the session's own lock), so running the CPU-bound
                // RSA verify under the global lock would serialize every
                // concurrent ActivateSession and cap connect throughput.
                await m_semaphoreSlim.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // find session.
                    if (!m_sessions.TryGetValue(authenticationToken, out session))
                    {
                        if (restoredSession == null)
                        {
                            throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
                        }

                        // Restore completed outside the global lock. Concurrent
                        // activations of the same token share one restored session
                        // (JoinRestoreAsync); the first to get here admits it.
                        lock (m_bindingsLock)
                        {
                            if (m_stopping)
                            {
                                throw new ServiceResultException(StatusCodes.BadServerHalted);
                            }

                            // A restore that was admitted once and is gone again was
                            // discarded or closed meanwhile and must not come back.
                            if (pendingRestore!.Admitted ||
                                !m_sessions.TryAdd(authenticationToken, restoredSession))
                            {
                                if (!m_sessions.TryGetValue(authenticationToken, out session))
                                {
                                    throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
                                }
                            }
                            else
                            {
                                pendingRestore.Admitted = true;
                                RemovePendingRestoreLocked(authenticationToken, pendingRestore);
                            }
                        }

                        if (session == null)
                        {
                            // This activation admitted the restored session: it is
                            // discarded again if no activation commits it.
                            session = restoredSession;
                            admittedRestore = restoredSession;
                            m_server.UpdateServerDiagnostics(diagnostics => diagnostics.CurrentSessionCount++);
                        }
                    }

                    sessionExpired = session.HasExpired;
                }
                finally
                {
                    m_semaphoreSlim.Release();
                }

                if (sessionExpired)
                {
                    // Close re-enters this manager, so it must run outside the global gate.
                    // The shared close claim also prevents duplicate audit and diagnostic updates.
                    await CloseTimedOutSessionAsync(session).ConfigureAwait(false);
                    throw new ServiceResultException(StatusCodes.BadSessionClosed);
                }

                if (!m_sessionActivationStates.TryGetValue(
                        session,
                        out SessionActivationState? activationState))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSecurityChecksFailed,
                        "The Session transfer security state is unavailable.");
                }
                await activationState.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
                activationLock = activationState.Lock;

                try
                {
                    // Admit the activation under the lock the cap eviction claims its
                    // victim under: either the eviction sees this activation in flight
                    // and skips the session, or the activation sees the claim and fails.
                    lock (m_bindingsLock)
                    {
                        if (activationState.CapEvictionClaimed)
                        {
                            throw new ServiceResultException(StatusCodes.BadSessionClosed);
                        }
                        activationState.ActivationInFlight = true;
                    }

                    if (!m_sessions.TryGetValue(authenticationToken, out Session? currentSession) ||
                        !ReferenceEquals(currentSession, session) ||
                        SessionTermination.IsClosingOrClaimed(session))
                    {
                        // A timeout or server termination may already be tearing the
                        // session down; it then waits for this lock only to remove it.
                        throw new ServiceResultException(StatusCodes.BadSessionClosed);
                    }

                    SecureChannelContext channelContext = context.ChannelContext!;
                    bool isNewChannel = activationState.RequiresNewChannelChecks ||
                        (session.Activated &&
                            !session.IsSecureChannelValid(channelContext.SecureChannelId));

                    EndpointDescription currentEndpoint =
                        channelContext.EndpointDescription!;
                    if (!string.Equals(
                            activationState.SecurityPolicyUri,
                            currentEndpoint.SecurityPolicyUri,
                            StringComparison.Ordinal) ||
                        activationState.SecurityMode != currentEndpoint.SecurityMode)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadSecurityPolicyRejected);
                    }
                    if (isNewChannel &&
                        MonitoredReadAuthorization.IsConfidential(MonitoredReadAuthorization.GetEndpoint(session)) &&
                        !MonitoredReadAuthorization.IsConfidential(currentEndpoint))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadSecurityPolicyRejected,
                            "The new SecureChannel does not preserve the Session's transport confidentiality.");
                    }
                    if (!session.Activated && !session.IsSecureChannelValid(channelContext.SecureChannelId))
                    {
                        throw new ServiceResultException(StatusCodes.BadSecureChannelIdInvalid);
                    }

                    bool requiresClientCertificate =
                        currentEndpoint.SecurityMode != MessageSecurityMode.None ||
                        !string.Equals(
                            currentEndpoint.SecurityPolicyUri,
                            SecurityPolicies.None,
                            StringComparison.Ordinal);
                    if (isNewChannel &&
                        ((requiresClientCertificate &&
                            activationState.OriginalClientChannelCertificate.IsEmpty) ||
                            activationState.OriginalClientChannelCertificate !=
                                channelContext.ClientChannelCertificate))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadSecurityChecksFailed,
                            "The SecureChannel client certificate does not match the original channel.");
                    }

                    AuthenticationLockoutKey? applicationKey = m_maxFailedAuthenticationAttempts > 0 &&
                        requiresClientCertificate
                        ? new AuthenticationLockoutKey(GetClientLockoutKey(session, channelContext), null, null)
                        : null;
                    AuthenticationLockoutKey? validationKey = m_maxFailedAuthenticationAttempts > 0
                        ? new AuthenticationLockoutKey(
                            GetClientLockoutKey(session, channelContext), null, null, IsTokenValidation: true)
                        : null;
                    ThrowIfAuthenticationLockedOut(applicationKey);
                    ThrowIfAuthenticationLockedOut(validationKey);

                    UserTokenPolicy? userTokenPolicy;
                    try
                    {
                        // Session nonces are application nonces, independent of
                        // SecureChannel policy nonce or ephemeral-key sizes.
                        serverNonceObject = Nonce.CreateNonce(m_sessionNonceLength, enforceMinimumLength: false);
                        (newIdentity, userTokenPolicy) = await session
                            .ValidateBeforeActivateAsync(
                                context,
                                clientSignature!,
                                userIdentityToken,
                                userTokenSignature!,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (ServiceResultException e) when (
                        applicationKey.HasValue && e.StatusCode == StatusCodes.BadApplicationSignatureInvalid)
                    {
                        ThrowIfAuthenticationLockedOut(applicationKey);
                        RecordFailedAuthentication(applicationKey.Value);
                        throw;
                    }
                    catch (ServiceResultException e) when (
                        validationKey.HasValue &&
                        (e.StatusCode == StatusCodes.BadUserSignatureInvalid ||
                            e.StatusCode == StatusCodes.BadIdentityTokenInvalid))
                    {
                        ThrowIfAuthenticationLockedOut(validationKey);
                        RecordFailedAuthentication(validationKey.Value);
                        throw;
                    }

                    if (isNewChannel &&
                        currentEndpoint.SecurityMode == MessageSecurityMode.Sign &&
                        newIdentity is AnonymousIdentityTokenHandler)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadIdentityChangeNotSupported,
                            "Anonymous sessions cannot move to a Sign-only SecureChannel.");
                    }

                    serverNonce = serverNonceObject.Data.ToByteString();
                    // Derive the key only after channel and token validation. A malformed
                    // request, in particular one without proof of certificate ownership,
                    // must not charge the account named by that request.
                    AuthenticationLockoutKey? lockoutKey = m_maxFailedAuthenticationAttempts > 0
                        ? GetAuthenticationLockoutKey(session, channelContext, newIdentity, userTokenPolicy)
                        : null;
                    ThrowIfAuthenticationLockedOut(lockoutKey);

                    IUserIdentity? identity = null;
                    IUserIdentity? effectiveIdentity = null;
                    ServiceResult? error = null;
                    UserIdentity? tempIdentity = null;

                    try
                    {
                        (
                            identity,
                            effectiveIdentity,
                            error) = await AuthenticateUserIdentityAsync(
                                session,
                                newIdentity!,
                                userTokenPolicy,
                                currentEndpoint,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (ServiceResultException e)
                    {
                        if (lockoutKey is { } failedKey &&
                            (e.StatusCode == StatusCodes.BadUserAccessDenied ||
                                e.StatusCode == StatusCodes.BadIdentityTokenRejected ||
                                e.StatusCode == StatusCodes.BadIdentityTokenInvalid))
                        {
                            RecordFailedAuthentication(failedKey);
                        }
                        throw;
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadIdentityTokenInvalid,
                            e,
                            "Could not validate user identity token: {0}",
                            newIdentity!);
                    }

                    bool rejected = ServiceResult.IsBad(error);
                    if (rejected ||
                        (identity == null && newIdentity?.TokenType != UserTokenType.Anonymous))
                    {
                        if (lockoutKey is { } failedKey)
                        {
                            RecordFailedAuthentication(failedKey);
                        }
                        throw rejected
                            ? new ServiceResultException(error!)
                            : new ServiceResultException(StatusCodes.BadIdentityTokenRejected);
                    }

                    if (identity == null)
                    {
                        tempIdentity = new UserIdentity(newIdentity!);
                        identity = tempIdentity;
                    }
                    effectiveIdentity ??= identity;

                    // Compare the continuity key rather than the diagnostic
                    // ClientUserId so neither a different issuer/subject split nor
                    // a different token type carrying the same identifier can be
                    // mistaken for the original owner (OPC 10000-4 5.7.3.1).
                    clientUserId = ClientUserIdResolver.ResolveContinuityKey(
                        newIdentity!,
                        identity);
                    clientUserTokenType = newIdentity!.TokenType;
                    if (isNewChannel &&
                        (!activationState.HasClientUserId ||
                            !string.Equals(
                                activationState.ClientUserId,
                                clientUserId,
                                StringComparison.Ordinal)))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadIdentityChangeNotSupported,
                            "The user identity does not match the identity associated with the Session.");
                    }

                    // Remember what the identity was mapped to, so live role re-evaluation
                    // rebuilds from the same starting point as this activation. It is only
                    // recorded once the activation is about to commit, so a failed attempt
                    // leaves the mapping of the still-active identity in place.
                    var impersonated = new ImpersonatedIdentity(identity, effectiveIdentity);

                    // Add mandatory roles based on session/channel security context (e.g., TrustedApplication).
                    EnsureRoleManagerSubscription();
                    long roleGeneration = session.CaptureIdentityRefreshSnapshot().Generation;
                    effectiveIdentity = AddMandatoryRoles(session, context, effectiveIdentity);

                    // Per Part 18 §5.2.8: when the authenticated user has the
                    // MustChangePassword bit set on UserManagement, the activation
                    // response shall carry Good_PasswordChangeRequired so the
                    // client knows to prompt for a new password. The role
                    // restriction is enforced separately by AddMandatoryRoles.
                    activationStatus = ComputeActivationStatus(effectiveIdentity);

                    // Re-check after the (possibly slow) authentication: a close that started
                    // meanwhile has already abandoned the session's subscriptions, so
                    // reporting a successful activation would hand the client a session that
                    // is removed as soon as this lock is released (OPC 10000-4 5.7.2.1).
                    if (SessionTermination.IsClosingOrClaimed(session))
                    {
                        throw new ServiceResultException(StatusCodes.BadSessionClosed);
                    }

                    lock (m_bindingsLock)
                    {
                        activationState.IsCommitting = true;
                    }

                    bool admitted = false;
                    try
                    {
                        admitted = await AdmitActivationAsync(
                            authenticationToken,
                            session,
                            context,
                            activationState.RestorePending,
                            serverNonce,
                            clientUserTokenType,
                            clientUserId,
                            userTokenPolicy,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!admitted)
                        {
                            lock (m_bindingsLock)
                            {
                                activationState.IsCommitting = false;
                            }
                        }
                    }
                    if (!admitted)
                    {
                        throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
                    }

                    // Set before Activate: a re-evaluation racing with it then works on the
                    // previous generation, which Activate supersedes.
                    ImpersonatedIdentity? previousImpersonated = activationState.Impersonated;
                    activationState.Impersonated = impersonated;
                    try
                    {
                        contextChanged = session.ActivateWithRoleGeneration(
                            context, newIdentity!, identity, effectiveIdentity, localeIds,
                            serverNonceObject, roleGeneration);
                    }
                    catch
                    {
                        activationState.Impersonated = previousImpersonated;
                        lock (m_bindingsLock)
                        {
                            activationState.IsCommitting = false;
                        }
                        throw;
                    }
                    serverNonceObject = null; // ownership transferred to session
                    tempIdentity = null; // ownership transferred to session

                    activationState.RestorePending = false;

                    activationState.ClientUserId = clientUserId;
                    activationState.ClientUserTokenType = clientUserTokenType;
                    activationState.HasClientUserId = true;
                    activationState.RequiresNewChannelChecks = false;

                    // Stamp the activation while the gate is still held so a
                    // listener that persists activation state can discard a write
                    // that a newer concurrent activation has already superseded.
                    activationSequence = ++activationState.ActivationSequence;
                    CommitSessionBinding(authenticationToken, session, activationState);
                    activated = true;
                    if (clientUserTokenType != UserTokenType.Anonymous)
                    {
                        if (applicationKey is { } successfulApplicationKey)
                        {
                            ClearFailedAuthentication(successfulApplicationKey);
                        }
                        if (validationKey is { } successfulValidationKey)
                        {
                            ClearFailedAuthentication(successfulValidationKey);
                        }
                        if (lockoutKey is { } successfulKey)
                        {
                            ClearFailedAuthentication(successfulKey);
                        }
                    }
                }
                finally
                {
                    lock (m_bindingsLock)
                    {
                        activationState.ActivationInFlight = false;
                    }
                    activationLock.Release();
                    activationLock = null;
                }

                // The session already holds serverNonce and is bound to this channel;
                // a fault now would hide the nonce from the client and desync it
                // (Part 4 5.7.3.1), so a failing callback is only logged. The work
                // can no longer change the outcome, so the request token (TimeoutHint,
                // Cancel) does not apply: a cancelled mirror write would leave a
                // persisted activation state older than the one the client now uses.
                try
                {
                    await OnSessionActivatedAsync(
                        authenticationToken,
                        session,
                        serverNonce,
                        clientUserTokenType,
                        clientUserId,
                        activationSequence,
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    m_logger.SessionActivatedCallbackFailed(e, session.Id);
                }

                // External callbacks run after the activation transaction has
                // committed and released its per-Session gate.
                if (contextChanged)
                {
                    RaiseSessionEvent(session, SessionEventReason.Activated);
                }

                return (contextChanged, serverNonce, activationStatus);
            }
            finally
            {
                serverNonceObject?.Dispose();
                activationLock?.Release();

                // A restored session that no activation admitted already registered
                // its diagnostics node, which must not outlive it; the last activation
                // sharing the restore releases it.
                if (pendingRestore != null &&
                    LeaveRestore(authenticationToken, pendingRestore) &&
                    restoredSession != null)
                {
                    await CloseUnadmittedRestoredSessionAsync(restoredSession).ConfigureAwait(false);
                }

                // A restored session no activation committed is removed again, so it
                // neither holds a session slot nor times out into a close that a
                // distributed manager would treat as the end of the mirrored session.
                if (admittedRestore != null && !activated)
                {
                    await DiscardRestoredSessionAsync(authenticationToken, admittedRestore).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Restores a session for an unknown token, sharing the restore with every
        /// concurrent activation of the same token. The replica materializes one copy of
        /// the session, so a retry racing the first attempt neither competes with it for
        /// the identity of the session (for example its SessionId) nor fails because the
        /// first attempt consumed the restore.
        /// </summary>
        private async ValueTask<(PendingRestore Pending, Session? Session)> JoinRestoreAsync(
            NodeId authenticationToken,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            PendingRestore? pending;
            bool start = false;
            lock (m_bindingsLock)
            {
                if (!m_pendingRestores.TryGetValue(authenticationToken, out pending))
                {
                    pending = new PendingRestore();
                    m_pendingRestores.Add(authenticationToken, pending);
                    start = true;
                }
                pending.Users++;
            }

            if (start)
            {
                try
                {
                    Session? restored = await RestoreSessionAsync(
                        authenticationToken,
                        context,
                        cancellationToken).ConfigureAwait(false);
                    if (restored != null && restored.Id.IsNull)
                    {
                        // The manager completes the session an override built with
                        // CreateSession, which a derived class outside this assembly
                        // cannot do: InitializeAsync is internal.
                        try
                        {
                            await restored.InitializeAsync(context, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            restored.Dispose();
                            throw;
                        }
                    }
                    pending.Completion.TrySetResult(restored);
                }
                catch (Exception e)
                {
                    pending.Completion.TrySetException(e);
                }
            }

            try
            {
                return (pending, await pending.Completion.Task.ConfigureAwait(false));
            }
            catch
            {
                LeaveRestore(authenticationToken, pending);
                throw;
            }
        }

        /// <summary>
        /// Leaves a shared restore.
        /// </summary>
        /// <returns>
        /// <c>true</c> when this was the last activation sharing it and no activation
        /// admitted the restored session, which the caller then releases.
        /// </returns>
        private bool LeaveRestore(NodeId authenticationToken, PendingRestore pending)
        {
            lock (m_bindingsLock)
            {
                pending.Users--;
                if (pending.Users > 0)
                {
                    return false;
                }
                RemovePendingRestoreLocked(authenticationToken, pending);
                return !pending.Admitted;
            }
        }

        private void RemovePendingRestoreLocked(NodeId authenticationToken, PendingRestore pending)
        {
            if (m_pendingRestores.TryGetValue(authenticationToken, out PendingRestore? current) &&
                ReferenceEquals(current, pending))
            {
                m_pendingRestores.Remove(authenticationToken);
            }
        }

        /// <summary>
        /// A restore shared by the concurrent activations of one authentication token;
        /// guarded by the bindings lock.
        /// </summary>
        private sealed class PendingRestore
        {
            public TaskCompletionSource<Session?> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int Users { get; set; }

            public bool Admitted { get; set; }
        }

        /// <summary>
        /// Releases a restored Session that was never admitted to the session table.
        /// </summary>
        private async ValueTask CloseUnadmittedRestoredSessionAsync(Session session)
        {
            try
            {
                if (!session.Id.IsNull)
                {
                    await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                m_logger.FailedToDiscardRestoredSession(e, session.Id);
            }
            finally
            {
                session.Dispose();
            }
        }

        /// <summary>
        /// Closes the specified session.
        /// </summary>
        /// <remarks>
        /// This method should not throw an exception if the session no longer exists.
        /// </remarks>
        public virtual async ValueTask CloseSessionAsync(NodeId sessionId, CancellationToken cancellationToken = default)
        {
            Session? session = null;
            NodeId authenticationToken = NodeId.Null;

            // thread safe search for the session.
            foreach (KeyValuePair<NodeId, Session> current in m_sessions)
            {
                if (current.Value.Id == sessionId)
                {
                    authenticationToken = current.Key;
                    session = current.Value;
                    break;
                }
            }

            // close the session if found.
            if (session != null)
            {
                SemaphoreSlim activationLock = m_sessionActivationStates.GetValue(
                    session,
                    _ => new SessionActivationState(
                        default,
                        SecurityPolicies.None,
                        MessageSecurityMode.None)).Lock;
                await activationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                bool removed = false;
                try
                {
                    if (!m_sessions.TryGetValue(authenticationToken, out Session? foundSession) ||
                        !ReferenceEquals(foundSession, session))
                    {
                        return;
                    }

                    ExceptionDispatchInfo? closeFailure = null;
                    try
                    {
                        await OnSessionClosingAsync(authenticationToken, session, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        closeFailure = ExceptionDispatchInfo.Capture(ex);
                    }

                    await m_semaphoreSlim.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        lock (m_bindingsLock)
                        {
                            if (!m_sessions.TryGetValue(
                                    authenticationToken,
                                    out Session? currentSession) ||
                                !ReferenceEquals(currentSession, session) ||
                                !m_sessions.TryRemove(authenticationToken, out _))
                            {
                                closeFailure?.Throw();
                                return;
                            }
                            removed = true;
                            if (m_sessionActivationStates.TryGetValue(session, out SessionActivationState? state))
                            {
                                RemoveSessionBinding(state);
                            }
                        }
                    }
                    finally
                    {
                        m_semaphoreSlim.Release();
                    }

                    // raise session related event.
                    RaiseSessionEvent(session, SessionEventReason.Closing);

                    // close the session. The session is already removed, so the teardown
                    // must finish: a cancelled close would leave its SessionDiagnostics
                    // node and array entry behind for a session that no longer exists.
                    await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                    closeFailure?.Throw();
                }
                finally
                {
                    try
                    {
                        if (removed)
                        {
                            session.Dispose();

                            // update diagnostics.
                            m_server.UpdateServerDiagnostics(diagnostics => diagnostics.CurrentSessionCount--);
                        }
                    }
                    finally
                    {
                        activationLock.Release();
                    }
                }
            }
        }

        /// <inheritdoc/>
        public bool HasSession(string secureChannelId)
        {
            if (secureChannelId == null)
            {
                throw new ArgumentNullException(nameof(secureChannelId));
            }
            lock (m_bindingsLock)
            {
                return m_channelSessionCounts.ContainsKey(secureChannelId);
            }
        }

        /// <inheritdoc/>
        public bool TryGetSessionContext(
            NodeId authenticationToken,
            SecureChannelContext channelContext,
            [NotNullWhen(true)] out SessionBindingContext? context)
        {
            if (channelContext == null)
            {
                throw new ArgumentNullException(nameof(channelContext));
            }
            context = null;
            Session session;
            SessionActivationState state;
            SessionBindingContext binding;
            ByteString originalClientChannelCertificate;

            // Runs at admission and again at dispatch of every request, so it takes no
            // server-wide lock. The session index and the activation-state table are
            // concurrent collections and DispatchBinding is published by every writer of
            // the binding, so the candidate snapshot is lock free; the re-check at the end
            // confirms that it is still the committed binding before it is returned.
            if (authenticationToken.IsNull ||
                !m_sessions.TryGetValue(authenticationToken, out Session? currentSession) ||
                !m_sessionActivationStates.TryGetValue(currentSession, out SessionActivationState? currentState) ||
                currentState.DispatchBinding is not SessionBindingContext currentBinding)
            {
                return false;
            }
            session = currentSession;
            state = currentState;
            binding = currentBinding;
            originalClientChannelCertificate = state.OriginalClientChannelCertificate;

            // Session diagnostics callbacks can query membership while holding a Session lock.
            // Probe Session state without the index lock, then check that the snapshot is still current.
            if (!session.Activated ||
                SessionTermination.IsClosingOrClaimed(session) ||
                session.HasExpired ||
                !string.Equals(binding.SecureChannelId, channelContext.SecureChannelId, StringComparison.Ordinal) ||
                !session.IsSecureChannelValid(channelContext.SecureChannelId) ||
                channelContext.EndpointDescription is not EndpointDescription endpoint ||
                binding.SecurityMode != endpoint.SecurityMode ||
                !string.Equals(binding.SecurityPolicyUri, endpoint.SecurityPolicyUri, StringComparison.Ordinal) ||
                (binding.SecurityPolicyUri != SecurityPolicies.None &&
                    originalClientChannelCertificate != channelContext.ClientChannelCertificate))
            {
                return false;
            }

            // The same binding instance with no activation committing means no commit,
            // removal or commit in progress replaced it (a commit always creates a new
            // instance). The token is mapped to a session object at most once and never
            // again after it was removed, so finding it still mapped afterwards means it
            // was mapped when the binding was read: both held at that instant, as under
            // the lock the writers take.
            if (!ReferenceEquals(state.DispatchBinding, binding) ||
                !m_sessions.TryGetValue(authenticationToken, out Session? committedSession) ||
                !ReferenceEquals(committedSession, session))
            {
                return false;
            }
            context = binding;
            return true;
        }

        private void CommitSessionBinding(
            NodeId authenticationToken,
            Session session,
            SessionActivationState state)
        {
            lock (m_bindingsLock)
            {
                // Shutdown can remove the session while authentication is awaiting a provider,
                // and a timeout or termination can start closing it.
                if (!m_sessions.TryGetValue(authenticationToken, out Session? current) ||
                    !ReferenceEquals(current, session) ||
                    SessionTermination.IsClosingOrClaimed(session))
                {
                    state.IsCommitting = false;
                    throw new ServiceResultException(StatusCodes.BadSessionClosed);
                }

                var binding = new SessionBindingContext(
                    session.Id,
                    session.SecureChannelId,
                    state.ActivationSequence,
                    state.ClientUserTokenType,
                    state.ClientUserId,
                    state.SecurityPolicyUri,
                    state.SecurityMode);
                binding.Liveness = new BindingLiveness(this, session, state, binding);
                if (state.BindingContext?.SecureChannelId != binding.SecureChannelId)
                {
                    RemoveSessionBinding(state);
                    m_channelSessionCounts.TryGetValue(binding.SecureChannelId, out int count);
                    m_channelSessionCounts[binding.SecureChannelId] = count + 1;
                }
                state.BindingContext = binding;
                // Cleared only after the new binding is installed: clearing it first would
                // republish the previous binding to lock-free lookups (DispatchBinding)
                // while Session.Activate has already changed the session.
                state.IsCommitting = false;
            }
        }

        private void RemoveSessionBinding(SessionActivationState state)
        {
            if (state.BindingContext is not SessionBindingContext binding)
            {
                return;
            }
            if (m_channelSessionCounts.TryGetValue(binding.SecureChannelId, out int count))
            {
                if (count == 1)
                {
                    m_channelSessionCounts.Remove(binding.SecureChannelId);
                }
                else
                {
                    m_channelSessionCounts[binding.SecureChannelId] = count - 1;
                }
            }
            state.BindingContext = null;
        }

        /// <summary>
        /// Supplies the original transfer security state for a Session restored
        /// by <see cref="RestoreSessionAsync"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="session"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        protected void SetRestoredSessionTransferSecurityState(
            ISession session,
            ByteString originalClientChannelCertificate,
            string securityPolicyUri,
            MessageSecurityMode securityMode,
            UserTokenType clientUserTokenType,
            string? clientUserId)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            if (string.IsNullOrEmpty(securityPolicyUri))
            {
                throw new ArgumentException(
                    "A security policy URI is required.",
                    nameof(securityPolicyUri));
            }
            if (clientUserTokenType is < UserTokenType.Anonymous or
                > UserTokenType.IssuedToken)
            {
                throw new ArgumentOutOfRangeException(nameof(clientUserTokenType));
            }
            if (clientUserTokenType == UserTokenType.Anonymous !=
                (clientUserId == null))
            {
                throw new ArgumentException(
                    "Anonymous ClientUserIds must be null and non-anonymous ClientUserIds must be non-null.",
                    nameof(clientUserId));
            }

            SessionActivationState state = m_sessionActivationStates.GetValue(
                session,
                _ => new SessionActivationState(
                    originalClientChannelCertificate,
                    securityPolicyUri,
                    securityMode));
            state.OriginalClientChannelCertificate = originalClientChannelCertificate;
            state.SecurityPolicyUri = securityPolicyUri;
            state.SecurityMode = securityMode;
            state.ClientUserTokenType = clientUserTokenType;
            state.ClientUserId = clientUserId;
            state.HasClientUserId = true;
            state.RequiresNewChannelChecks = true;
            state.RestorePending = true;
        }

        /// <summary>
        /// Called once for a Session materialized by <see cref="RestoreSessionAsync"/>,
        /// after its first <c>ActivateSession</c> passed the client signature, user
        /// identity and continuity checks, before activation is committed locally.
        /// </summary>
        /// <remarks>
        /// A distributed manager consumes its single-use restore state here (for example
        /// the mirrored server nonce), so an activation that fails validation leaves that
        /// state intact for another attempt or another replica. Returning <c>false</c>
        /// rejects the activation with <see cref="StatusCodes.BadSessionIdInvalid"/>. When
        /// the first activation of a restored Session fails for any reason, the Session is
        /// discarded from this manager without going through
        /// <see cref="CloseSessionAsync"/>, so mirrored state is not deleted. Only the binding,
        /// which fails only for a session that is being closed, commits after this call returns
        /// <c>true</c>, so the request's cancellation is not passed. Work that must only
        /// happen after the local activation belongs in <see cref="OnSessionActivatedAsync"/>.
        /// </remarks>
        /// <param name="authenticationToken">The Session authentication token.</param>
        /// <param name="session">The restored Session.</param>
        /// <param name="context">The operation context of the activation.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><c>true</c> to commit the activation; <c>false</c> to reject it.</returns>
        protected virtual ValueTask<bool> AdmitRestoredSessionAsync(
            NodeId authenticationToken,
            ISession session,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            return new ValueTask<bool>(true);
        }

        /// <summary>
        /// Performs admission that must succeed before a Session is changed or its channel binding commits.
        /// </summary>
        /// <param name="authenticationToken">The session authentication token.</param>
        /// <param name="session">The authenticated Session.</param>
        /// <param name="context">The operation context of the activation.</param>
        /// <param name="isRestoredSession">Whether the Session was restored from a replica.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><c>true</c> to proceed with activation; <c>false</c> to reject it.</returns>
        protected virtual ValueTask<bool> AdmitActivationAsync(
            NodeId authenticationToken,
            ISession session,
            OperationContext context,
            bool isRestoredSession,
            CancellationToken cancellationToken)
        {
            return isRestoredSession
                ? AdmitRestoredSessionAsync(
                    authenticationToken,
                    session,
                    context,
                    cancellationToken)
                : new ValueTask<bool>(true);
        }

        /// <summary>
        /// Admits the validated activation under the per-Session activation gate, with
        /// the new state available to implementations that commit it in a shared store.
        /// </summary>
        /// <param name="authenticationToken">The session authentication token.</param>
        /// <param name="session">The session with its previous activation state.</param>
        /// <param name="context">The operation context of the activation.</param>
        /// <param name="isRestoredSession">Whether this is the first activation of a restored session.</param>
        /// <param name="serverNonce">The nonce to issue on success.</param>
        /// <param name="clientUserTokenType">The validated user token type.</param>
        /// <param name="clientUserId">The validated identity continuity key.</param>
        /// <param name="userTokenPolicy">The policy used to validate the user token.</param>
        /// <param name="cancellationToken">The cancellation token for the commit.</param>
        /// <returns><c>true</c> to proceed with activation; <c>false</c> to reject it.</returns>
        protected virtual ValueTask<bool> AdmitActivationAsync(
            NodeId authenticationToken,
            ISession session,
            OperationContext context,
            bool isRestoredSession,
            ByteString serverNonce,
            UserTokenType clientUserTokenType,
            string? clientUserId,
            UserTokenPolicy? userTokenPolicy,
            CancellationToken cancellationToken)
        {
            return AdmitActivationAsync(authenticationToken, session, context, isRestoredSession, cancellationToken);
        }

        /// <summary>
        /// Runs under the per-Session activation gate before an explicit or timed-out close
        /// removes the session. Local teardown still runs if this callback fails.
        /// </summary>
        /// <param name="authenticationToken">The session authentication token.</param>
        /// <param name="session">The session being closed.</param>
        /// <param name="cancellationToken">The cancellation token for the close.</param>
        protected virtual ValueTask OnSessionClosingAsync(
            NodeId authenticationToken,
            ISession session,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// Removes a restored Session whose first activation failed, without the
        /// virtual <see cref="CloseSessionAsync"/> and therefore without deleting any
        /// mirrored state. Its diagnostics node is removed and the session disposed.
        /// </summary>
        private async ValueTask DiscardRestoredSessionAsync(NodeId authenticationToken, Session session)
        {
            // Under the activation gate, so a concurrent activation of the same restored
            // session either committed it already or fails once it is removed.
            if (!m_sessionActivationStates.TryGetValue(session, out SessionActivationState? state))
            {
                return;
            }
            await state.Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (m_bindingsLock)
                {
                    // A restored session that an activation committed is bound; one whose
                    // activation failed after Session.Activate (or after its admission) is not.
                    if (state.BindingContext != null ||
                        !m_sessions.TryGetValue(authenticationToken, out Session? current) ||
                        !ReferenceEquals(current, session) ||
                        !SessionTermination.TryClaimClose(session) ||
                        !m_sessions.TryRemove(authenticationToken, out _))
                    {
                        return;
                    }
                    RemoveSessionBinding(state);
                }
            }
            finally
            {
                state.Lock.Release();
            }

            try
            {
                await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                m_logger.FailedToDiscardRestoredSession(e, session.Id);
            }
            finally
            {
                session.Dispose();
                m_server.UpdateServerDiagnostics(diagnostics => diagnostics.CurrentSessionCount--);
            }
        }

        /// <summary>
        /// Called after activation state has committed and the per-Session
        /// activation gate has been released.
        /// </summary>
        /// <param name="authenticationToken">The Session authentication token.</param>
        /// <param name="session">The activated Session.</param>
        /// <param name="serverNonce">The nonce issued by this activation.</param>
        /// <param name="clientUserTokenType">The activated user token type.</param>
        /// <param name="clientUserId">
        /// The identity continuity key of the activated owner, or <c>null</c> when
        /// the Session is anonymous.
        /// </param>
        /// <param name="activationSequence">
        /// A per-Session sequence number that increases with every successful
        /// activation. Implementations that persist activation state outside the
        /// activation gate use it to discard writes that a newer concurrent
        /// activation has already superseded.
        /// </param>
        /// <param name="cancellationToken">
        /// The cancellation token. The activation has already committed and the
        /// callback cannot fail it (a failure is only logged), so the request's
        /// cancellation is not passed; implementations bound their own work.
        /// </param>
        protected virtual ValueTask OnSessionActivatedAsync(
            NodeId authenticationToken,
            ISession session,
            ByteString serverNonce,
            UserTokenType clientUserTokenType,
            string? clientUserId,
            long activationSequence,
            CancellationToken cancellationToken)
        {
            return default;
        }

        /// <summary>
        /// Validates request header and returns a request context.
        /// </summary>
        /// <remarks>
        /// This method verifies that the session id is valid and that it uses secure channel id
        /// associated with current thread. It also verifies that the timestamp is not too
        /// and that the sequence number is not out of order (update requests only).
        /// </remarks>
        /// <param name="requestHeader">The untrusted request header to validate.</param>
        /// <param name="secureChannelContext">The channel carrying the request.</param>
        /// <param name="requestType">The requested service.</param>
        /// <param name="requestLifetime">The cancellation and lifetime of the request.</param>
        /// <exception cref="ArgumentNullException"><paramref name="requestHeader"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        public virtual async ValueTask<OperationContext> ValidateRequestAsync(
            RequestHeader? requestHeader,
            SecureChannelContext secureChannelContext,
            RequestType requestType,
            RequestLifetime requestLifetime)
        {
            if (requestHeader == null)
            {
                throw new ArgumentNullException(nameof(requestHeader));
            }

            requestHeader.ReturnDiagnostics &= ~(uint)DiagnosticsMasks.UserPermissionAdditionalInfo;
            Session? session = null;

            try
            {
                EnsureRoleManagerSubscription();
                // check for create session request.
                if (requestType is RequestType.CreateSession or RequestType.ActivateSession)
                {
                    return new OperationContext(requestHeader, secureChannelContext, requestType, requestLifetime);
                }

                if (secureChannelContext is { SessionlessInvokeUrisVersion: not null })
                {
                    // Sent in a SessionlessInvoke envelope: never run as a Session, even
                    // if the token names one.
                    if (!IsSessionlessService(requestType))
                    {
                        throw new ServiceResultException(StatusCodes.BadServiceUnsupported);
                    }

                    return await CreateSessionlessContextAsync(
                            requestHeader,
                            secureChannelContext,
                            requestType,
                            requestLifetime)
                        .ConfigureAwait(false);
                }

                // find session.
                if (!m_sessions.TryGetValue(requestHeader.AuthenticationToken, out session))
                {
                    // Session-less invocation (OPC 10000-4 §6.3) is limited to
                    // the View (without RegisterNodes/UnregisterNodes),
                    // Attribute, Method, NodeManagement and Query Service Sets;
                    // everything else needs a Session.
                    if (!IsSessionlessService(requestType))
                    {
                        throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
                    }

                    return await CreateSessionlessContextAsync(
                            requestHeader,
                            secureChannelContext,
                            requestType,
                            requestLifetime)
                        .ConfigureAwait(false);
                }

                NodeId authenticationToken = requestHeader.AuthenticationToken;
                bool requiresAdmission = RequiresSessionRequestAdmission(session);
                SessionActivationState? admissionState = null;
                SessionBindingContext? admissionBinding = null;
                if (requiresAdmission && m_sessionActivationStates.TryGetValue(session, out admissionState))
                {
                    admissionBinding = admissionState.DispatchBinding;
                }

                // validate request header.
                session!.ValidateRequest(requestHeader, secureChannelContext, requestType);

                // A Session rejects requests itself once it is closing; a custom ISession
                // whose close was only claimed by the server cannot, so it is checked here.
                if (SessionTermination.IsClosingOrClaimed(session))
                {
                    throw new ServiceResultException(StatusCodes.BadSessionClosed);
                }

                if (requiresAdmission)
                {
                    try
                    {
                        EnsureSessionRequestBinding(authenticationToken, session, admissionState, admissionBinding);
                        await ValidateSessionRequestAdmissionAsync(
                            authenticationToken, session, requestLifetime.CancellationToken).ConfigureAwait(false);
                    }
                    catch (ServiceResultException error)
                    {
                        session.UpdateRejectedRequestCounters(requestType, error.StatusCode);
                        throw;
                    }
                }

                // Part 18 §4.4.1 — if a Role configuration change marked the
                // session's identity stale, re-evaluate the mandatory roles
                // (Anonymous/AuthenticatedUser/TrustedApplication + live
                // RoleManager identity-mapping rules) before the request runs
                // so that downstream access checks see the current grants.
                ReevaluateIdentityIfStale(session, secureChannelContext);
                if (session.IsIdentityStale)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadUserAccessDenied,
                        "The current role grants could not be established.");
                }

                // validate user has permissions for additional info. Decided after the
                // re-evaluation so the privilege reflects the roles the request runs with.
                session.ValidateDiagnosticInfo(requestHeader);

                var context = new OperationContext(
                    requestHeader, secureChannelContext, requestType, requestLifetime, session);
                if (requiresAdmission)
                {
                    try
                    {
                        // The ownership read admits this activation, not any replacement
                        // binding or identity installed while the read was outstanding.
                        EnsureSessionRequestBinding(authenticationToken, session, admissionState, admissionBinding);
                    }
                    catch (ServiceResultException error)
                    {
                        context.Dispose();
                        session.UpdateRejectedRequestCounters(requestType, error.StatusCode);
                        throw;
                    }
                }
                return context;
            }
            catch (ServiceResultException sre)
            {
                if ((sre.StatusCode == StatusCodes.BadSessionClosed ||

                    sre.StatusCode == StatusCodes.BadSessionNotActivated) &&
                    session != null &&
                    !SessionTermination.IsClosingOrClaimed(session) &&
                    session.HasExpired)
                {
                    // The request found the session timed out before the session monitor
                    // did: terminate it now (OPC 10000-4 5.7.2.1), as ActivateSession does.
                    // A never-activated session that has also expired is a timeout too.
                    // The shared close claim keeps the count and audit single-shot.
                    await CloseTimedOutSessionAsync(session).ConfigureAwait(false);
                }
                else if (sre.StatusCode == StatusCodes.BadSessionNotActivated && session != null)
                {
                    // The server terminates the session because of the client's error, so
                    // it goes through the regular close path and is counted and audited as
                    // an abort. Not cancellable by the rejected request: a close cut short
                    // by the request's timeout or transport cancellation must not leave the
                    // session half torn down.
                    await m_server.TerminateSessionAsync(
                        session.Id,
                        deleteSubscriptions: false,
                        m_logger,
                        CancellationToken.None).ConfigureAwait(false);
                }
                throw;
            }
            catch (OperationCanceledException)
            {
                // The request was cancelled or timed out, for example while a
                // Session-less Access Token was validated: the endpoint maps it
                // to the status of the request lifetime.
                throw;
            }
            catch (Exception e)
            {
                throw ServiceResultException.Unexpected(e, e.Message);
            }
        }

        /// <summary>
        /// Whether session service requests need an authoritative admission check in addition
        /// to validation of the local channel and session state.
        /// </summary>
        /// <param name="session">The local session named by the request.</param>
        /// <returns><c>true</c> to validate admission before dispatch.</returns>
        protected virtual bool RequiresSessionRequestAdmission(ISession session)
        {
            return false;
        }

        /// <summary>
        /// Validates whether an otherwise valid local session may still admit a service request.
        /// </summary>
        /// <param name="authenticationToken">The session token.</param>
        /// <param name="session">The local session named by the request.</param>
        /// <param name="cancellationToken">The request's lifetime token.</param>
        /// <exception cref="ServiceResultException">The session may not admit the request.</exception>
        protected virtual ValueTask ValidateSessionRequestAdmissionAsync(
            NodeId authenticationToken,
            ISession session,
            CancellationToken cancellationToken)
        {
            return default;
        }

        private void EnsureSessionRequestBinding(
            NodeId authenticationToken,
            Session session,
            SessionActivationState? state,
            SessionBindingContext? binding)
        {
            // An unactivated session has no committed binding but can be closed.
            if (state == null ||
                (binding == null && (state.IsCommitting || session.Activated)) ||
                !ReferenceEquals(state.DispatchBinding, binding) ||
                !ReferenceEquals(GetSession(authenticationToken), session) ||
                SessionTermination.IsClosingOrClaimed(session))
            {
                throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
            }
        }

        /// <summary>
        /// Creates the context of a request that names no Session: it runs
        /// within the Session-less request budget, as the identity the
        /// <see cref="SessionlessInvocation"/> options decide.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The request carries no acceptable identity, or the options refuse it.
        /// </exception>
        /// <exception cref="ServerBusyException">
        /// The Session-less request budget has no place for the request.
        /// </exception>
        private async ValueTask<OperationContext> CreateSessionlessContextAsync(
            RequestHeader requestHeader,
            SecureChannelContext secureChannelContext,
            RequestType requestType,
            RequestLifetime requestLifetime)
        {
            SessionlessRequestBudget? budget = Volatile.Read(ref m_sessionlessBudget);
            SessionlessInvocationOptions? sessionless = budget?.Options;

            if (budget == null || sessionless == null)
            {
                // No authenticationToken at all is a Session-less call; a
                // Server without support answers Bad_ServiceUnsupported
                // (§6.3.1). A token that names no Session stays
                // Bad_SessionIdInvalid, which is what a Client whose
                // Session expired needs to see.
                if (requestHeader.AuthenticationToken.IsNull ||
                    secureChannelContext is { SessionlessInvokeUrisVersion: not null })
                {
                    throw SessionlessInvocationNotEnabled();
                }
                throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
            }

            // The request has no Session to be accounted for: take its place in
            // the Session-less budget before any identity is checked, which
            // bounds the validations that run at the same time as well. The
            // context returns the lease when the request is done, and every
            // other way out of here does.
            SessionlessLimit limit = budget.TryAcquire(secureChannelContext, out IDisposable? lease);
            if (limit != SessionlessLimit.None)
            {
                m_logger.SessionlessRequestRefused(limit, requestType);
                throw new ServerBusyException(
                    new ServiceResult(
                        StatusCodes.BadServerTooBusy,
                        new LocalizedText(limit == SessionlessLimit.Server
                            ? "The Server runs the maximum number of Session-less requests."
                            : "The channel runs the maximum number of Session-less requests.")),
                    retryAfter: null);
            }

            try
            {
                // a user name and password only count for a request without an Access Token
                UserNameIdentityTokenHandler? credentials =
                    requestHeader.AuthenticationToken.IsNull &&
                    secureChannelContext is { BasicCredentials: { } basicCredentials }
                        ? basicCredentials
                        : null;
                IUserIdentity? identity;
                try
                {
                    identity = await ValidateSessionlessRequestAsync(
                            requestHeader.AuthenticationToken,
                            secureChannelContext,
                            sessionless,
                            requestLifetime.CancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception e) when (credentials != null)
                {
                    m_server.ReportAuditSessionlessAuthenticationEvent(
                        m_logger, requestHeader.AuditEntryId, secureChannelContext, credentials.UserName, e);
                    throw;
                }
                if (credentials != null)
                {
                    m_server.ReportAuditSessionlessAuthenticationEvent(
                        m_logger, requestHeader.AuditEntryId, secureChannelContext, credentials.UserName);
                }

                ArrayOf<string?> localeIds = secureChannelContext.LocaleIds;
                string[] preferredLocales = localeIds.Count == 0 ? [] : Session.GetPreferredLocales(localeIds);

                var context = new OperationContext(
                    requestHeader,
                    secureChannelContext,
                    requestType,
                    requestLifetime,
                    MapSessionlessRoles(identity, secureChannelContext))
                {
                    PreferredLocales = preferredLocales
                };

                if (lease != null)
                {
                    context.Execution.AttachSessionlessLease(lease);
                    lease = null;
                }
                return context;
            }
            finally
            {
                lease?.Dispose();
            }
        }

        /// <summary>
        /// Checks that a SessionlessInvoke envelope (OPC 10000-4 §6.3.1) is accepted from a
        /// channel: Session-less invocation has to be enabled, and the channel has to encrypt,
        /// with or without an Access Token.
        /// </summary>
        /// <param name="secureChannelContext">The channel the envelope arrived on.</param>
        /// <exception cref="ServiceResultException">The envelope is not accepted.</exception>
        internal void ValidateSessionlessInvoke(SecureChannelContext secureChannelContext)
        {
            if (SessionlessInvocation == null)
            {
                throw SessionlessInvocationNotEnabled();
            }
            if (!IsConfidential(secureChannelContext))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityModeInsufficient,
                    "The SessionlessInvoke Service requires an encrypted SecureChannel.");
            }
        }

        private static ServiceResultException SessionlessInvocationNotEnabled()
        {
            return ServiceResultException.Create(
                StatusCodes.BadServiceUnsupported,
                "Session-less Service invocation is not enabled on this Server.");
        }

        /// <summary>
        /// Maps the roles of the identity of a Session-less request the way
        /// ActivateSession maps those of a Session, so that role-mapped Nodes
        /// are accessed under the same rules. Without a Session there is no
        /// client application certificate, so no TrustedApplication role and
        /// no application-based role mapping.
        /// </summary>
        private IUserIdentity MapSessionlessRoles(
            IUserIdentity? identity,
            SecureChannelContext secureChannelContext)
        {
            if (identity == null)
            {
                return null!;
            }
            return ResolveRoles(identity, null, secureChannelContext.EndpointDescription);
        }

        /// <summary>
        /// Returns whether a Service may be invoked without a Session
        /// (OPC 10000-4 §6.3.1): the View (without RegisterNodes and
        /// UnregisterNodes), Attribute, Method, NodeManagement and Query
        /// Service Sets.
        /// </summary>
        /// <param name="requestType">The Service.</param>
        /// <returns>
        /// <see langword="true"/> if the Service may be invoked without a
        /// Session; otherwise <see langword="false"/>.
        /// </returns>
        public static bool IsSessionlessService(RequestType requestType)
        {
            return requestType is
                RequestType.Browse or
                RequestType.BrowseNext or
                RequestType.TranslateBrowsePathsToNodeIds or
                RequestType.Read or
                RequestType.HistoryRead or
                RequestType.Write or
                RequestType.HistoryUpdate or
                RequestType.Call or
                RequestType.AddNodes or
                RequestType.AddReferences or
                RequestType.DeleteNodes or
                RequestType.DeleteReferences or
                RequestType.QueryFirst or
                RequestType.QueryNext;
        }

        /// <summary>
        /// Determines the identity a Session-less request runs as, per
        /// <paramref name="options"/>.
        /// </summary>
        /// <param name="authenticationToken">
        /// The <c>authenticationToken</c> of the request header.
        /// </param>
        /// <param name="secureChannelContext">The channel the request arrived on.</param>
        /// <param name="options">The Session-less invocation options.</param>
        /// <param name="cancellationToken">Cancels the validation.</param>
        /// <returns>The identity the request runs as.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="secureChannelContext"/> or <paramref name="options"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="ServiceResultException">
        /// The request carries no acceptable identity.
        /// </exception>
        protected virtual async ValueTask<IUserIdentity> ValidateSessionlessRequestAsync(
            NodeId authenticationToken,
            SecureChannelContext secureChannelContext,
            SessionlessInvocationOptions options,
            CancellationToken cancellationToken)
        {
            if (secureChannelContext == null)
            {
                throw new ArgumentNullException(nameof(secureChannelContext));
            }
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            EndpointDescription? endpoint = secureChannelContext.EndpointDescription;

            if (!authenticationToken.IsNull)
            {
                // An Access Token (§6.3.1). Session tokens are UInt32 or
                // ByteString NodeIds; a String NodeId carries the token itself.
                if (!options.AcceptAccessTokens ||
                    !TryGetAccessToken(authenticationToken, out string accessToken))
                {
                    throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
                }

                // "The SecureChannel shall have encryption enabled to prevent
                // eavesdroppers from seeing the Access Token." HTTPS and
                // the WebSocket transports use TLS.
                if (endpoint == null || !IsConfidential(secureChannelContext))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityModeInsufficient,
                        "An Access Token requires an encrypted SecureChannel.");
                }

                IdentityResolution resolution = await ResolveAccessTokenAsync(
                        accessToken,
                        endpoint,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (resolution.Outcome == AuthenticationOutcome.Accepted && resolution.Identity != null)
                {
                    return resolution.Identity;
                }

                m_logger.SessionlessAccessTokenRejected(resolution.Outcome);
                throw new ServiceResultException(
                    resolution.Error ?? new ServiceResult(StatusCodes.BadIdentityTokenRejected));
            }

            // Part 6 §7.4.2: the Authorization header of HTTPS names the user.
            if (secureChannelContext.BasicCredentials is { } credentials)
            {
                return await AuthenticateBasicCredentialsAsync(
                        credentials,
                        endpoint,
                        secureChannelContext,
                        options,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            // Part 6, Table 81: the authenticated WSS offer is the default, never a
            // replacement for an explicit request token or a generic upstream principal.
            if (secureChannelContext.WssBearerIdentity is { } bearerIdentity)
            {
                if (!options.AcceptAccessTokens)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadIdentityTokenRejected,
                        "Session-less access tokens are not enabled on this Server.");
                }
                long expiry = Session.GetCredentialsExpiryUtcTicks(bearerIdentity);
                if (expiry != long.MaxValue && m_timeProvider.GetUtcNow().UtcDateTime.Ticks >= expiry)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadIdentityTokenInvalid,
                        "The WebSocket user identity has expired.");
                }
                return bearerIdentity;
            }

            if (options.AllowAnonymous)
            {
                ValidateSessionlessChannel(endpoint, secureChannelContext, UserTokenType.Anonymous);
                return new UserIdentity();
            }

            throw ServiceResultException.Create(
                StatusCodes.BadIdentityTokenInvalid,
                "The Session-less request carries no Access Token.");
        }

        /// <summary>
        /// Asks the identity registry about a Session-less Access Token, a JWT
        /// (OPC 10000-6 §7.6.5.2.3), through <see cref="ResolveIdentityAsync"/>.
        /// </summary>
        private ValueTask<IdentityResolution> ResolveAccessTokenAsync(
            string accessToken,
            EndpointDescription endpoint,
            CancellationToken cancellationToken)
        {
            var tokenHandler = new IssuedIdentityTokenHandler(
                Profiles.JwtUserToken,
                System.Text.Encoding.UTF8.GetBytes(accessToken));
            var policy = new UserTokenPolicy
            {
                TokenType = UserTokenType.IssuedToken,
                IssuedTokenType = Profiles.JwtUserToken
            };
            return ResolveIdentityAsync(
                new AuthenticationContext(tokenHandler, policy, endpoint, m_server.MessageContext),
                cancellationToken);
        }

        /// <summary>
        /// Authenticates the user name and password a Session-less request carries in the
        /// Authorization header of HTTPS (OPC 10000-6 §7.4.2), under the rules of
        /// ActivateSession: the endpoint has to offer user names, and failed attempts count
        /// towards the same lockout of the account.
        /// </summary>
        /// <exception cref="ServiceResultException">The user is not accepted.</exception>
        private async ValueTask<IUserIdentity> AuthenticateBasicCredentialsAsync(
            UserNameIdentityTokenHandler credentials,
            EndpointDescription? endpoint,
            SecureChannelContext secureChannelContext,
            SessionlessInvocationOptions options,
            CancellationToken cancellationToken)
        {
            if (!options.AcceptBasicAuthentication)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadIdentityTokenRejected,
                    "Session-less Basic authentication is not enabled on this Server.");
            }
            if (endpoint == null || !IsConfidential(secureChannelContext))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityModeInsufficient,
                    "A password requires an encrypted SecureChannel.");
            }
            UserTokenPolicy policy = ValidateSessionlessChannel(
                endpoint, secureChannelContext, UserTokenType.UserName);
            if (string.IsNullOrEmpty(credentials.UserName))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadIdentityTokenInvalid,
                    "The Basic credentials of the request are malformed.");
            }

            AuthenticationLockoutKey? lockoutKey = m_maxFailedAuthenticationAttempts > 0
                ? new AuthenticationLockoutKey(
                    GetClientLockoutKey(null, secureChannelContext),
                    UserTokenType.UserName,
                    HashForLockoutKey(Encoding.UTF8.GetBytes(credentials.UserName)))
                : null;
            ThrowIfAuthenticationLockedOut(lockoutKey);

            credentials.UpdatePolicy(policy);
            using Certificate? channelCertificate = secureChannelContext.ClientChannelCertificate.Length > 0
                ? Certificate.FromRawData(secureChannelContext.ClientChannelCertificate)
                : null;
            IdentityResolution resolution;
            try
            {
                resolution = await ResolveIdentityAsync(
                        new AuthenticationContext(
                            credentials,
                            policy,
                            endpoint,
                            m_server.MessageContext,
                            channelCertificate),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException e) when (
                lockoutKey.HasValue &&
                (e.StatusCode == StatusCodes.BadUserAccessDenied ||
                    e.StatusCode == StatusCodes.BadIdentityTokenRejected ||
                    e.StatusCode == StatusCodes.BadIdentityTokenInvalid))
            {
                RecordFailedAuthentication(lockoutKey.Value);
                throw;
            }

            if (resolution.Outcome == AuthenticationOutcome.Accepted && resolution.Identity != null)
            {
                if (lockoutKey is { } successfulKey)
                {
                    ClearFailedAuthentication(successfulKey);
                }
                return resolution.Identity;
            }

            if (lockoutKey is { } failedKey)
            {
                RecordFailedAuthentication(failedKey);
            }
            m_logger.SessionlessBasicCredentialsRejected(resolution.Outcome);
            throw new ServiceResultException(
                resolution.Error ?? new ServiceResult(StatusCodes.BadIdentityTokenRejected));
        }

        /// <summary>
        /// Returns whether <paramref name="authenticationToken"/> carries an
        /// Access Token: a non-empty String NodeId. Session tokens are UInt32
        /// or ByteString NodeIds.
        /// </summary>
        private static bool TryGetAccessToken(NodeId authenticationToken, out string accessToken)
        {
            if (!authenticationToken.IsNull &&
                authenticationToken.TryGetValue(out string value) &&
                !string.IsNullOrEmpty(value))
            {
                accessToken = value;
                return true;
            }

            accessToken = string.Empty;
            return false;
        }

        /// <summary>
        /// Checks that a Session-less request without an Access Token may run
        /// on the channel it arrived on, as an anonymous user or as one with a password.
        /// </summary>
        /// <remarks>
        /// "If application authentication through the SecureChannel is
        /// sufficient, Servers may not require the Access Token and assume an
        /// anonymous user" (OPC 10000-4 §6.3.1). The request therefore has to
        /// meet what the endpoint demands of CreateSession and ActivateSession:
        /// the client application certificate of the channel where the
        /// endpoint uses security, or HTTPS with mutual TLS, and a policy for the
        /// user token.
        /// </remarks>
        /// <returns>The policy of the endpoint for the user token.</returns>
        /// <exception cref="ServiceResultException">
        /// The channel does not authenticate the application, or the endpoint
        /// offers no such user token policy.
        /// </exception>
        private UserTokenPolicy ValidateSessionlessChannel(
            EndpointDescription? endpoint,
            SecureChannelContext secureChannelContext,
            UserTokenType tokenType)
        {
            if (endpoint == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityModeInsufficient,
                    "The endpoint of the Session-less request is not known.");
            }

            // An application certificate is required as ActivateSession requires it
            // for a new channel; HTTPS with mutual TLS asks for it on every request.
            bool requiresClientCertificate =
                endpoint.SecurityMode != MessageSecurityMode.None ||
                !string.Equals(endpoint.SecurityPolicyUri, SecurityPolicies.None, StringComparison.Ordinal) ||
                (m_httpsMutualTls &&
                    endpoint.EndpointUrl != null &&
                    Utils.IsUriHttpsScheme(endpoint.EndpointUrl));
            if (requiresClientCertificate &&
                secureChannelContext.ClientChannelCertificate.Length == 0)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "The Session-less request carries no Access Token and its channel has no client certificate.");
            }

            // Only where a Session of such a user would be possible: the check of
            // ActivateSession for the user identity token. An empty list accepts no
            // token type (Part 4 7.14), anonymous included.
            for (int ii = 0; ii < endpoint.UserIdentityTokens.Count; ii++)
            {
                if (endpoint.UserIdentityTokens[ii].TokenType == tokenType)
                {
                    return endpoint.UserIdentityTokens[ii];
                }
            }
            throw ServiceResultException.Create(
                StatusCodes.BadIdentityTokenRejected,
                "{0} user token policy not supported.",
                tokenType);
        }

        /// <summary>
        /// Returns whether a channel keeps an Access Token confidential:
        /// SignAndEncrypt, or an HTTPS or WebSocket endpoint, whose transport
        /// encrypts with TLS.
        /// </summary>
        private static bool IsConfidential(SecureChannelContext secureChannelContext)
        {
            return secureChannelContext.EndpointDescription is { } endpoint &&
                (secureChannelContext.WssBearerIdentity != null ||
                    MonitoredReadAuthorization.IsConfidential(endpoint) ||
                    (endpoint.EndpointUrl != null && Utils.IsUriHttpsScheme(endpoint.EndpointUrl)));
        }

        /// <summary>
        /// Validates an inbound user token through the identity registry.
        /// </summary>
        /// <remarks>
        /// Return a bad result for a token rejection. Do not report provider faults as token rejections.
        /// </remarks>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="session"/>, <paramref name="newIdentity"/>, or
        /// <paramref name="endpointDescription"/> is <c>null</c>.
        /// </exception>
        protected virtual async ValueTask<(
            IUserIdentity? Identity,
            IUserIdentity? EffectiveIdentity,
            ServiceResult? Error)> AuthenticateUserIdentityAsync(
                ISession session,
                IUserIdentityTokenHandler newIdentity,
                UserTokenPolicy? userTokenPolicy,
                EndpointDescription endpointDescription,
                CancellationToken cancellationToken)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            if (newIdentity == null)
            {
                throw new ArgumentNullException(nameof(newIdentity));
            }
            if (endpointDescription == null)
            {
                throw new ArgumentNullException(nameof(endpointDescription));
            }

            UserTokenPolicy policy = userTokenPolicy ??
                new UserTokenPolicy
                {
                    TokenType = newIdentity.TokenType
                };

            Certificate? channelCert = null;
            try
            {
                string? channelAppUri = null;
                try
                {
                    Certificate? rawCert = session.ClientCertificate;
                    if (rawCert != null)
                    {
                        channelCert = Certificate.FromRawData(rawCert.RawData);
                    }
                    channelAppUri = session.ClientApplicationUri;
                }
                catch (Exception ex)
                {
                    m_logger.FailedToPopulateChannelContextForAuthentication(ex);
                }

                var authCtx = new AuthenticationContext(
                    newIdentity,
                    policy,
                    endpointDescription,
                    m_server.MessageContext,
                    channelCert,
                    channelAppUri);

                IdentityResolution resolution = await ResolveIdentityAsync(authCtx, cancellationToken)
                    .ConfigureAwait(false);

                return (resolution.Identity, resolution.EffectiveIdentity, resolution.Error);
            }
            finally
            {
                channelCert?.Dispose();
            }
        }

        /// <summary>
        /// Resolves the identity of a user token the way both ActivateSession
        /// and a Session-less request do: the identity registry
        /// (<see cref="IUserTokenAuthenticator"/>s) decides. A rejection by the
        /// registry is final.
        /// </summary>
        /// <param name="context">The token to authenticate.</param>
        /// <param name="cancellationToken">Cancels the authentication.</param>
        private async ValueTask<IdentityResolution> ResolveIdentityAsync(
            AuthenticationContext context,
            CancellationToken cancellationToken)
        {
            AuthenticationResult result = await m_server.IdentityRegistry
                .AuthenticateAsync(context, cancellationToken)
                .ConfigureAwait(false);

            switch (result.Outcome)
            {
                case AuthenticationOutcome.Accepted:
                    return IdentityResolution.Accept(result.Identity, result.Identity);
                case AuthenticationOutcome.Rejected:
                    return IdentityResolution.Reject(
                        ReportRejectedUserCertificate(context.TokenHandler, result.Error) ??

                        new ServiceResult(StatusCodes.BadIdentityTokenRejected));
                default:
                    return IdentityResolution.NotHandled;
            }
        }

        /// <summary>
        /// What <see cref="ResolveIdentityAsync"/> decided.
        /// </summary>
        private readonly struct IdentityResolution
        {
            private IdentityResolution(
                AuthenticationOutcome outcome,
                IUserIdentity? identity,
                IUserIdentity? effectiveIdentity,
                ServiceResult? error)
            {
                Outcome = outcome;
                Identity = identity;
                EffectiveIdentity = effectiveIdentity;
                Error = error;
            }

            public static IdentityResolution NotHandled => default;

            public AuthenticationOutcome Outcome { get; }

            public IUserIdentity? Identity { get; }

            public IUserIdentity? EffectiveIdentity { get; }

            public ServiceResult? Error { get; }

            public static IdentityResolution Accept(IUserIdentity? identity, IUserIdentity? effectiveIdentity)
            {
                return new IdentityResolution(AuthenticationOutcome.Accepted, identity, effectiveIdentity, null);
            }

            public static IdentityResolution Reject(ServiceResult error)
            {
                return new IdentityResolution(AuthenticationOutcome.Rejected, null, null, error);
            }
        }

        /// <summary>
        /// Raises the AuditCertificate event for a rejected X.509 user certificate
        /// (Part 4 §6.5.6) and returns the rejection without the certificate validation
        /// detail, which is only meant for the audit trail.
        /// </summary>
        private ServiceResult? ReportRejectedUserCertificate(
            IUserIdentityTokenHandler token,
            ServiceResult? error)
        {
            if (error?.InnerResult is not ServiceResult validationError ||
                token.Token is not X509IdentityToken x509Token ||
                x509Token.CertificateData.IsEmpty)
            {
                return error;
            }

            // the authenticator already parsed this certificate to validate it.
            using var userCertificate = Certificate.FromRawData(x509Token.CertificateData);
            if (userCertificate != null)
            {
                m_server.ReportAuditCertificateEvent(
                    userCertificate,
                    new ServiceResultException(validationError),
                    m_logger);
            }

            return new ServiceResult(
                error.NamespaceUri,
                error.StatusCode,
                error.LocalizedText,
                error.AdditionalInfo,
                (ServiceResult?)null);
        }

        /// <summary>
        /// Assigns mandatory roles to the effective identity based on the session's security context.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Per OPC UA Part 3 §4.9, the <see cref="Role.TrustedApplication"/> role is always
        /// assigned when a Session has been authenticated with a trusted ApplicationInstance
        /// Certificate and uses at least a signed communication channel.
        /// </para>
        /// <para>
        /// Per OPC UA Part 18 §4.4 the live <see cref="IRoleManager"/> identity-mapping rules
        /// are evaluated and any matching roles are layered on top of the identity supplied
        /// by the identity authenticator.
        /// </para>
        /// <para>
        /// Per OPC UA Part 18 §5.2.8, when the session authenticates via a USERNAME token and
        /// the user has the <see cref="UserConfigurationMask.MustChangePassword"/> bit set,
        /// the session is restricted to the <see cref="Role.Anonymous"/> role only — the
        /// session can only call <c>ChangePassword</c> until the password is changed.
        /// </para>
        /// </remarks>
        protected virtual IUserIdentity AddMandatoryRoles(
            ISession session,
            OperationContext context,
            IUserIdentity effectiveIdentity)
        {
            // Only a client certificate that passed validation identifies the
            // application. One whose validation error an OnApplicationCertificateError
            // override accepted still signs the session but grants neither
            // TrustedApplication nor application-based role mappings.
            Certificate? applicationCertificate =
                ClientCertificateProvenance.IsValidated(session)
                    ? session.ClientCertificate
                    : null;

            return ResolveRoles(
                effectiveIdentity,
                applicationCertificate,
                context.ChannelContext?.EndpointDescription);
        }

        /// <summary>
        /// Maps the roles of an identity: the restriction of a user that must change
        /// the password, the TrustedApplication role and the live
        /// <see cref="IRoleManager"/> identity-mapping rules. A Session receives them
        /// through <see cref="AddMandatoryRoles"/>, a Session-less request through
        /// <see cref="CreateSessionlessContextAsync"/>, so both resolve the roles alike.
        /// </summary>
        /// <param name="effectiveIdentity">The identity to map the roles of.</param>
        /// <param name="applicationCertificate">
        /// The validated application certificate of the client, or <see langword="null"/>
        /// if the client has none or its certificate did not pass validation.
        /// </param>
        /// <param name="endpoint">The endpoint the request arrived on.</param>
        private IUserIdentity ResolveRoles(
            IUserIdentity effectiveIdentity,
            Certificate? applicationCertificate,
            EndpointDescription? endpoint)
        {
            // Part 18 5.2.8 - the Session "shall have only the Role Anonymous" if
            // the user has MustChangePassword set, so every other role and any
            // role-derived privilege of the impersonated identity is discarded
            // rather than merged. The ChangePassword method is callable by
            // USERNAME sessions regardless of role; once the password is changed
            // the next ActivateSession will see MustChangePassword == false and
            // grant the full role set.
            if (effectiveIdentity.TokenType == UserTokenType.UserName &&
                !string.IsNullOrEmpty(effectiveIdentity.DisplayName) &&
                m_server.UserManagement?.MustChangePassword(effectiveIdentity.DisplayName) == true)
            {
                return RoleBasedIdentity.CreateRestricted(
                    effectiveIdentity,
                    [Role.Anonymous],
                    m_server.NamespaceUris);
            }

            // Assign TrustedApplication role per OPC UA Part 3 §4.9.
            if (applicationCertificate != null &&
                endpoint?.SecurityMode >= MessageSecurityMode.Sign)
            {
                if (effectiveIdentity is RoleBasedIdentity rbi)
                {
                    effectiveIdentity = rbi.WithAdditionalRoles([Role.TrustedApplication], m_server.NamespaceUris);
                }
                else
                {
                    effectiveIdentity = new RoleBasedIdentity(
                        effectiveIdentity,
                        [Role.TrustedApplication],
                        m_server.NamespaceUris);
                }
            }

            // Layer in roles from the live IRoleManager identity-mapping rules
            // (Part 18 §4.4.4). Roles already granted by the identity
            // authenticator are preserved.
            IRoleManager roleManager = m_server.RoleManager;
            if (roleManager != null)
            {
                IList<NodeId> dynamicRoleIds = roleManager.ResolveGrantedRoles(
                    effectiveIdentity,
                    applicationCertificate,
                    endpoint);

                if (dynamicRoleIds.Count > 0)
                {
                    var dynamicRoles = new List<Role>(dynamicRoleIds.Count);
                    foreach (NodeId roleId in dynamicRoleIds)
                    {
                        dynamicRoles.Add(new Role(roleId, roleId.ToString()));
                    }

                    if (effectiveIdentity is RoleBasedIdentity rbi2)
                    {
                        effectiveIdentity = rbi2.WithAdditionalRoles(dynamicRoles, m_server.NamespaceUris);
                    }
                    else
                    {
                        effectiveIdentity = new RoleBasedIdentity(
                            effectiveIdentity,
                            dynamicRoles,
                            m_server.NamespaceUris);
                    }
                }
            }

            return effectiveIdentity;
        }

        /// <summary>
        /// Computes the <see cref="ServiceResult"/> that the ActivateSession
        /// response shall carry.
        /// </summary>
        /// <remarks>
        /// Per OPC UA Part 18 §5.2.8, when the session authenticates via a
        /// USERNAME token and the user has the
        /// <see cref="UserConfigurationMask.MustChangePassword"/> bit set, the
        /// activation must return <c>Good_PasswordChangeRequired</c>. All other
        /// activations return <c>Good</c>.
        /// </remarks>
        /// <param name="effectiveIdentity">
        /// The identity after impersonation and role resolution. Must not be
        /// <see langword="null"/>.
        /// </param>
        protected virtual ServiceResult ComputeActivationStatus(IUserIdentity effectiveIdentity)
        {
            if (effectiveIdentity != null &&
                effectiveIdentity.TokenType == UserTokenType.UserName &&
                !string.IsNullOrEmpty(effectiveIdentity.DisplayName) &&
                m_server.UserManagement?.MustChangePassword(effectiveIdentity.DisplayName) == true)
            {
                return new ServiceResult(StatusCodes.GoodPasswordChangeRequired);
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Refreshes a background producer's grants before it retries an authorized read.
        /// </summary>
        internal bool TryRefreshEffectiveIdentity(ISession session, SecureChannelContext? secureChannelContext)
        {
            if (secureChannelContext == null)
            {
                return false;
            }
            EnsureRoleManagerSubscription();
            ReevaluateIdentityIfStale(session, secureChannelContext);
            return !session.HasStaleIdentity();
        }

        /// <summary>
        /// Re-evaluates the session's effective identity if it has been
        /// marked stale by a Role configuration change.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Implements OPC UA Part 18 §4.4.1 "live re-evaluation": when an
        /// <see cref="IRoleManager"/> identity-mapping rule changes, sessions
        /// receive the new role grants on the next request without needing
        /// the client to re-activate. The re-evaluation re-runs
        /// <see cref="AddMandatoryRoles"/> from the effective identity the
        /// last activation mapped <see cref="ISession.Identity"/> to (falling
        /// back to <see cref="ISession.Identity"/> itself), so the outcome is
        /// deterministic and idempotent.
        /// </para>
        /// <para>
        /// The identity and generation are captured before the role computation
        /// and committed conditionally, so a concurrent activation or role
        /// change cannot be overwritten by an older refresh.
        /// </para>
        /// </remarks>
        protected virtual void ReevaluateIdentityIfStale(
            ISession session,
            SecureChannelContext secureChannelContext)
        {
            // A session that this manager did not create has no identity to refresh.
            if (Session.Resolve(session) is not { IsIdentityStale: true } runtime)
            {
                return;
            }

            try
            {
                IdentityRefreshSnapshot snapshot = runtime.CaptureIdentityRefreshSnapshot();
                if (!runtime.IsIdentityStale)
                {
                    return;
                }

                // Build a minimal OperationContext to satisfy the
                // AddMandatoryRoles signature; only ChannelContext is
                // consulted (for the endpoint).
                using var refreshContext = new OperationContext(
                    new RequestHeader(),
                    secureChannelContext,
                    RequestType.Unknown,
                    RequestLifetime.None,
                    snapshot.Identity);

                // Start from the effective identity the activation mapped this identity to
                // (e.g. by an identity authenticator), not from the raw client identity.
                IUserIdentity baseIdentity = snapshot.Identity;
                if (m_sessionActivationStates.TryGetValue(runtime, out SessionActivationState? state) &&
                    state.Impersonated is ImpersonatedIdentity impersonated &&
                    ReferenceEquals(impersonated.Identity, snapshot.Identity))
                {
                    baseIdentity = impersonated.EffectiveIdentity;
                }

                IUserIdentity refreshed = AddMandatoryRoles(
                    runtime,
                    refreshContext,
                    baseIdentity);

                _ = runtime.TryRefreshEffectiveIdentity(
                    snapshot.Identity,
                    snapshot.Generation,
                    refreshed);
            }
            catch (Exception ex)
            {
                m_logger.FailedToReEvaluateSessionSessionIdIdentity(ex, runtime.Id);
            }
        }

        /// <summary>
        /// Marks every active session's effective identity stale in response
        /// to a Role configuration change (Part 18 §4.4.1).
        /// </summary>
        /// <remarks>
        /// The actual re-evaluation happens lazily on the next request via
        /// <see cref="ReevaluateIdentityIfStale"/> so that the event handler
        /// stays cheap and contention-free.
        /// </remarks>
        protected virtual void OnRoleConfigurationChanged(object? sender, RoleConfigurationChangedEventArgs e)
        {
            try
            {
                // GetSessions() is virtual to allow tests to inject sentinel
                // sessions; production walks the SessionManager's own table.
                foreach (ISession session in GetSessions())
                {
                    Session.Resolve(session)?.MarkIdentityStale();
                }
            }
            catch (Exception ex)
            {
                m_logger.FailedToMarkSessionsStaleAfterRole(ex);
            }
        }

        /// <summary>
        /// Ensures the SessionManager is subscribed to the current
        /// <see cref="IRoleManager"/>'s <see cref="IRoleManager.RoleConfigurationChanged"/>
        /// event.
        /// </summary>
        /// <remarks>
        /// The RoleManager is bound during server startup, which can happen after
        /// SessionManager construction. The subscription is reconciled lazily on each
        /// request so the wiring works regardless of binding order.
        /// </remarks>
        private void EnsureRoleManagerSubscription()
        {
            lock (m_roleSubscriptionLock)
            {
                if (m_roleSubscriptionDisposed)
                {
                    throw new ObjectDisposedException(nameof(SessionManager));
                }
                IRoleManager? current = m_server.RoleManager;
                IRoleManager? previous = m_subscribedRoleManager;
                if (current == previous)
                {
                    return;
                }

                previous?.RoleConfigurationChanged -= OnRoleConfigurationChanged;
                current?.RoleConfigurationChanged += OnRoleConfigurationChanged;
                m_subscribedRoleManager = current;
                foreach (ISession session in GetSessions())
                {
                    Session.Resolve(session)?.MarkIdentityStale();
                }
            }
        }

        /// <summary>
        /// Gets a value indicating whether this manager can restore sessions
        /// that are not present in the local session table (e.g. a mirrored
        /// session after a failover). When <c>false</c> (the default), an
        /// <c>ActivateSession</c> for an unknown token fails fast with
        /// <see cref="StatusCodes.BadSessionIdInvalid"/> exactly as before.
        /// </summary>
        protected virtual bool SupportsSessionRestore => false;

        /// <summary>
        /// Restores a session that is not present in the local session table.
        /// </summary>
        /// <remarks>
        /// Called by <see cref="ActivateSessionAsync"/> when the supplied
        /// <paramref name="authenticationToken"/> is unknown locally. The
        /// default returns <c>null</c> so the activation is rejected. A
        /// distributed manager overrides this to reconstruct a mirrored session
        /// (e.g. from a shared store), after which the normal activation path
        /// performs the full client-certificate signature validation — the
        /// token is never an authenticator on its own. Build the session with
        /// <see cref="CreateSession"/> and return it as it is: the manager then
        /// initializes it (registers its diagnostics node, which assigns its
        /// SessionId from <see cref="SessionCreationParameters.RequestedId"/>
        /// when that id is free) before it admits the session. If that
        /// initialization fails, the manager disposes the session.
        /// </remarks>
        /// <param name="authenticationToken">The unknown authentication token.</param>
        /// <param name="context">The operation context of the activation.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>
        /// The restored session to admit to the local table, or <c>null</c> to
        /// reject the activation.
        /// </returns>
        protected virtual ValueTask<Session?> RestoreSessionAsync(
            NodeId authenticationToken,
            OperationContext context,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<Session?>((Session?)null);
        }

        /// <summary>
        /// Adjusts the parameters of a session that a CreateSession request creates, before the
        /// session is created.
        /// </summary>
        /// <remarks>
        /// The default returns <paramref name="parameters"/> unchanged. A derived manager returns a
        /// copy with its changes, for example
        /// <c>parameters with { RequestedId = ... }</c> for a SessionId that is unique across
        /// the replicas of a redundant server set. A changed
        /// <see cref="SessionCreationParameters.SessionTimeout"/> is the timeout the session runs
        /// with and the one the response reports. The context, the authentication token, the
        /// nonces and the certificates must stay as they are: the manager registers, validates
        /// and returns them itself, so CreateSession fails with <c>BadInternalError</c> when an
        /// override replaces one of them. Ownership of the nonce and the certificates
        /// stays with the parameters: do not dispose them.
        /// </remarks>
        /// <param name="parameters">The parameters the manager built for the request.</param>
        /// <returns>The parameters to create the session with.</returns>
        protected virtual SessionCreationParameters ConfigureNewSession(SessionCreationParameters parameters)
        {
            return parameters;
        }

        /// <summary>
        /// Refuses parameters from <see cref="ConfigureNewSession"/> that replace a value the
        /// manager registers, validates or returns on its own: the operation context, the
        /// authentication token, the nonces and the certificates.
        /// </summary>
        /// <exception cref="ServiceResultException">A security parameter was replaced.</exception>
        private static void EnsureSecurityParametersUnchanged(
            SessionCreationParameters proposed,
            SessionCreationParameters configured)
        {
            if (configured == null ||
                !ReferenceEquals(configured.Context, proposed.Context) ||
                !ReferenceEquals(configured.ServerCertificate, proposed.ServerCertificate) ||
                !configured.AuthenticationToken.Equals(proposed.AuthenticationToken) ||
                !configured.ClientNonce.Equals(proposed.ClientNonce) ||
                !ReferenceEquals(configured.ServerNonce, proposed.ServerNonce) ||
                !ReferenceEquals(configured.ClientCertificate, proposed.ClientCertificate) ||
                !ReferenceEquals(configured.ClientCertificateChain, proposed.ClientCertificateChain))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInternalError,
                    "ConfigureNewSession must not replace the context, the authentication token, the nonces or the certificates of a session.");
            }
        }

        /// <summary>
        /// Creates a session owned by this manager, for a CreateSession request or for a
        /// <see cref="RestoreSessionAsync"/> override.
        /// </summary>
        /// <param name="parameters">The parameters to create the session with.</param>
        /// <returns>The session, not yet initialized or registered.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="parameters"/> is <c>null</c>.</exception>
        protected Session CreateSession(SessionCreationParameters parameters)
        {
            if (parameters == null)
            {
                throw new ArgumentNullException(nameof(parameters));
            }
            var session = new Session(
                parameters.Context,
                m_server,
                parameters.ServerCertificate,
                parameters.AuthenticationToken,
                parameters.ClientNonce,
                parameters.ServerNonce,
                parameters.SessionName,
                parameters.ClientDescription,
                parameters.EndpointUrl,
                parameters.ClientCertificate!,
                parameters.ClientCertificateChain!,
                parameters.SessionTimeout,
                m_maxBrowseContinuationPoints,
                m_maxHistoryContinuationPoints,
                m_timeProvider)
            {
                RequestedId = parameters.RequestedId,
                OriginalServerCertificate = parameters.OriginalServerCertificate
            };
            try
            {
                ISessionContinuationPoints builtIn = session.HistoryContinuationPoints;
                ISessionContinuationPoints view = WrapContinuationPoints(session, builtIn);
                if (!ReferenceEquals(view, builtIn))
                {
                    session.UseContinuationPoints(view);
                }
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Wraps the continuation point store of a new session, for example to observe or log the
        /// continuation points that node managers save.
        /// </summary>
        /// <remarks>
        /// The default returns <paramref name="continuationPoints"/>. A wrapper implements
        /// <see cref="IDelegatingSessionContinuationPoints"/> with
        /// <see cref="IDelegatingSessionContinuationPoints.InnerContinuationPoints"/> leading to
        /// <paramref name="continuationPoints"/>, and keeps every history point in that store, so the
        /// server pins points to their HistoryRead request and reserves the slot of a resumed read
        /// (OPC 10000-4 7.9). Any other store is refused and the session is not created.
        /// </remarks>
        /// <param name="session">The new session, not yet initialized.</param>
        /// <param name="continuationPoints">The built-in store of the session.</param>
        /// <returns>The store that <see cref="ISession.ContinuationPoints"/> returns.</returns>
        protected virtual ISessionContinuationPoints WrapContinuationPoints(
            ISession session,
            ISessionContinuationPoints continuationPoints)
        {
            return continuationPoints;
        }

        /// <inheritdoc />
        public virtual void RaiseSessionDiagnosticsChangedEvent(ISession session)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }

            RaiseSessionEvent(session, SessionEventReason.DiagnosticsChanged);
        }

        /// <summary>
        /// Raises an event related to a session.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected virtual void RaiseSessionEvent(ISession session, SessionEventReason reason)
        {
            // Diagnostics changes are raised for every request; without a subscriber they
            // must not take the server-wide event lock. Subscriptions are added under the
            // lock, so a subscriber racing with this check misses at most this one event.
            if (reason == SessionEventReason.DiagnosticsChanged &&
                Volatile.Read(ref m_SessionDiagnosticsChanged) == null)
            {
                return;
            }

            lock (m_eventLock)
            {
                SessionEventHandler? handler = null;

                switch (reason)
                {
                    case SessionEventReason.Created:
                        handler = m_SessionCreated;
                        break;
                    case SessionEventReason.Activated:
                        handler = m_SessionActivated;
                        break;
                    case SessionEventReason.Closing:
                        handler = m_SessionClosing;
                        break;
                    case SessionEventReason.DiagnosticsChanged:
                        handler = m_SessionDiagnosticsChanged;
                        break;
                    case SessionEventReason.ChannelKeepAlive:
                        handler = m_SessionChannelKeepAlive;
                        break;
                    case SessionEventReason.Impersonating:
                        break;
                    default:
                        throw ServiceResultException.Unexpected(
                            $"Unexpected SessionEventReason {reason}");
                }

                if (handler != null)
                {
                    try
                    {
                        handler(session, reason);
                    }
                    catch (Exception e)
                    {
                        m_logger.SessionEventHandlerRaisedAnException(e);
                    }
                }
            }
        }

        /// <summary>
        /// Closes, counts and audits a session whose timeout has elapsed. Only the caller
        /// that claims the close does so; ActivateSession, request validation and the
        /// session monitor can all observe the same expiry, and a client close, a
        /// termination or a cap eviction may already be closing the session.
        /// </summary>
        private async ValueTask CloseTimedOutSessionAsync(Session session)
        {
            if (session.IsClosing || !SessionTermination.TryClaimClose(session))
            {
                return;
            }

            try
            {
                // Deliberately not cancellable: a close already under way must finish so the
                // session is torn down cleanly even when shutdown has cancelled the monitor loop.
                await m_server.CloseClaimedSessionAsync(session, false, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                // update diagnostics; the session is removed even when a part of its
                // teardown fails.
                m_server.UpdateServerDiagnostics(diagnostics => diagnostics.SessionTimeoutCount++);

                // raise audit event for session closed because of timeout
                m_server.ReportAuditCloseSessionEvent(null!, session, m_logger, "Session/Timeout");
            }
        }

        /// <summary>
        /// Closes the oldest Sessions that were never activated while the Session
        /// table is at its cap (Part 4 5.7.2.1). A cap filled with activated
        /// Sessions is left alone and CreateSession fails with Bad_TooManySessions.
        /// </summary>
        /// <remarks>
        /// Runs before the session-manager lock is taken, because closing a Session
        /// takes its activation lock first. A Session whose ActivateSession is in
        /// flight is not a victim: it may be about to become activated, and closing it
        /// would wait for its activation (and authentication) to finish. Each victim is
        /// claimed under the bindings lock, so an activation that has not committed yet
        /// fails in CommitSessionBinding and concurrent creators never close the same
        /// Session twice; the check is repeated a bounded number of times.
        /// </remarks>
        private async ValueTask EvictNonActivatedSessionsAtCapAsync(CancellationToken cancellationToken)
        {
            for (int attempt = 0;
                attempt < kMaxCapEvictionAttempts &&

                m_maxSessionCount > 0 &&
                m_sessions.Count >= m_maxSessionCount;
                attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Session? victim = null;
                DateTimeUtc victimConnectionTime = DateTimeUtc.MaxValue;
                long victimSequence = long.MaxValue;
                foreach (KeyValuePair<NodeId, Session> entry in m_sessions)
                {
                    Session candidate = entry.Value;
                    if (candidate == null ||
                        candidate.Id.IsNull ||
                        !IsCapEvictionCandidate(candidate) ||
                        !m_sessionActivationStates.TryGetValue(candidate, out SessionActivationState? candidateState))
                    {
                        continue;
                    }

                    // The oldest by connection time; sessions created within one clock tick
                    // are ordered by creation, not by the table's enumeration order.
                    DateTimeUtc connectionTime = candidate.ReadDiagnostics(d => d.ClientConnectionTime);
                    if (victim == null ||
                        connectionTime < victimConnectionTime ||
                        (connectionTime == victimConnectionTime &&
                            candidateState.CreationSequence < victimSequence))
                    {
                        victim = candidate;
                        victimConnectionTime = connectionTime;
                        victimSequence = candidateState.CreationSequence;
                    }
                }

                if (victim == null)
                {
                    return;
                }

                // Re-checked and claimed under the lock CommitSessionBinding re-checks
                // IsClosing under, without taking a Session lock while it is held.
                // An activation registers itself in flight under the same lock after
                // it acquired its gate, and fails once the eviction claim is recorded.
                lock (m_bindingsLock)
                {
                    if (!IsCapEvictionCandidate(victim) ||
                        !m_sessionActivationStates.TryGetValue(victim, out SessionActivationState? victimState) ||
                        !SessionTermination.TryClaimClose(victim))
                    {
                        continue;
                    }
                    victimState.CapEvictionClaimed = true;
                }

                m_logger.ClosingNonActivatedSessionAtCap(victim.Id, m_maxSessionCount);

                // Not cancellable for the same reason as a timed-out close: a close
                // that started must finish so the slot is really released. Counted and
                // audited once, as a termination by the server.
                await m_server.TerminateClaimedSessionAsync(
                    victim,
                    deleteSubscriptions: true,
                    m_logger,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Whether the session may be closed to make room at the session cap: it was never
        /// activated, is not closing and has no ActivateSession in flight. Takes no Session
        /// lock, so it can be called under the bindings lock; the in-flight flag is only
        /// authoritative there.
        /// </summary>
        private bool IsCapEvictionCandidate(Session session)
        {
            return !session.Activated &&
                !SessionTermination.IsClosingOrClaimed(session) &&
                m_sessionActivationStates.TryGetValue(session, out SessionActivationState? state) &&
                !state.IsCommitting &&
                !state.ActivationInFlight &&
                !state.CapEvictionClaimed &&
                state.Lock.CurrentCount != 0;
        }

        /// <summary>
        /// Periodically checks if the sessions have timed out.
        /// </summary>
        private async ValueTask MonitorSessionsAsync(
            int sleepCycle,
            CancellationToken cancellationToken = default)
        {
            try
            {
                m_logger.ServerSessionMonitorThreadStarted();

                while (true)
                {
                    PruneExpiredAuthenticationLockouts();

                    // enumerator is thread safe
                    foreach (KeyValuePair<NodeId, Session> sessionKeyValue in m_sessions)
                    {
                        Session session = sessionKeyValue.Value;
                        try
                        {
                            if (session.HasExpired)
                            {
                                await CloseTimedOutSessionAsync(session).ConfigureAwait(false);
                            }
                            // if a session had no activity for the last m_minSessionTimeout milliseconds, send a keep alive event.
                            else if (m_timeProvider.GetTimestampMilliseconds() - session.LastContactTickCount > m_minSessionTimeout)
                            {
                                // signal the channel that the session is still active.
                                RaiseSessionEvent(session, SessionEventReason.ChannelKeepAlive);
                            }
                        }
                        catch (Exception e) when (e is not OperationCanceledException ||
                            !cancellationToken.IsCancellationRequested)
                        {
                            // one failing session must not stop the monitor: every other
                            // session still has to time out.
                            m_logger.FailedToCloseTimedOutSession(e, session.Id);
                        }
                    }

                    if (m_shutdownEvent.WaitOne(0))
                    {
                        m_logger.ServerSessionMonitorThreadExitedNormally();
                        break;
                    }

                    // Asynchronous so the sleep does not park a thread-pool thread for
                    // the whole cycle, and so shutdown can abandon it immediately.
                    await m_timeProvider
                        .Delay(TimeSpan.FromMilliseconds(sleepCycle), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (ObjectDisposedException)
            {
                m_logger.ServerSessionMonitorThreadExitedNormally();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                m_logger.ServerSessionMonitorThreadExitedNormally();
            }
            catch (Exception e)
            {
                m_logger.ServerSessionMonitorThreadExitedUnexpectedly(e);
            }
        }

        private readonly SemaphoreSlim m_semaphoreSlim = new(1, 1);
        private readonly IServerInternal m_server;
        private readonly TimeProvider m_timeProvider;

        /// <summary>Decorates the real session-monitor worker task at startup.</summary>
        private readonly Func<Task, Task>? m_sessionMonitorWorkerDecorator;

        private readonly ILogger m_logger;
        private readonly NodeIdDictionary<Session> m_sessions;
        private readonly Lock m_bindingsLock = new();
        private readonly Dictionary<NodeId, PendingRestore> m_pendingRestores = [];
        private readonly Dictionary<string, int> m_channelSessionCounts = new(StringComparer.Ordinal);
        private bool m_stopping;

        private readonly ConditionalWeakTable<ISession, SessionActivationState>
            m_sessionActivationStates =
#if NET8_0_OR_GREATER
                [];
#else
                new();
#endif

        private uint m_lastSessionNameId;
        private readonly ManualResetEvent m_shutdownEvent;
        private Task? m_monitorWorkerTask;
        private CancellationTokenSource? m_workerCts;

        private readonly int m_minSessionTimeout;
        private readonly int m_maxSessionTimeout;
        private readonly int m_maxSessionCount;
        private readonly bool m_httpsMutualTls;
        private readonly int m_maxRequestAge;

        private readonly int m_maxBrowseContinuationPoints;
        private readonly int m_maxHistoryContinuationPoints;
        private readonly int m_maxHistoryContinuationPointValues;

        private const int MaxAuthenticationLockoutEntries = 16384;
        private const int MaxAuthenticationLockoutEntriesPerOrigin = 256;
        private readonly Lock m_authenticationLockoutLock = new();
        private readonly AuthenticationLockoutTable m_accountLockouts = new();
        private readonly AuthenticationLockoutTable m_applicationLockouts = new();
        private readonly AuthenticationLockoutTable m_validationLockouts = new();
        private readonly Dictionary<string, AccountLockoutOrigin> m_accountLockoutOrigins = new(StringComparer.Ordinal);
        private long m_lastAuthenticationLockoutSweep;
        private readonly int m_maxFailedAuthenticationAttempts;
        private readonly long m_lockoutDurationTicks;
        private readonly long m_failureExpirationTicks;

        private readonly Lock m_eventLock = new();
        private event SessionEventHandler? m_SessionCreated;
        private event SessionEventHandler? m_SessionActivated;
        private event SessionEventHandler? m_SessionClosing;
        private event SessionEventHandler? m_SessionDiagnosticsChanged;
        private event SessionEventHandler? m_SessionChannelKeepAlive;
        private SessionlessRequestBudget? m_sessionlessBudget;

        /// <summary>
        /// Last <see cref="IRoleManager"/> we wired
        /// <see cref="OnRoleConfigurationChanged"/> onto. Reconciled in
        /// <see cref="EnsureRoleManagerSubscription"/>.
        /// </summary>
        private IRoleManager? m_subscribedRoleManager;

        /// <summary>Serializes role listener replacement and initial identity invalidation.</summary>
        private readonly Lock m_roleSubscriptionLock = new();

        /// <summary>Prevents a late request from attaching a listener after disposal.</summary>
        private bool m_roleSubscriptionDisposed;

        /// <summary>
        /// The length of the Session nonces this Server issues in the
        /// CreateSession and ActivateSession responses.
        /// </summary>
        /// <remarks>
        /// OPC 10000-4 5.7.2.2 (Table 15) requires this nonce to be between 32 and
        /// 128 bytes for every SecurityPolicy, so it is deliberately independent of
        /// the SecureChannel policy nonce length. Deriving it from the policy would
        /// emit a 16 byte nonce for the legacy Basic128Rsa15 policy, which is below
        /// the range a conformant Client accepts, and would needlessly generate an
        /// ephemeral key pair for the ECC policies. The ECC ephemeral key is a
        /// separate value carried in the AdditionalParameters ECDHKey entry.
        /// </remarks>
        private const int kMinSessionNonceLength = 32;
        private const int kMaxSessionNonceLength = 128;
        private readonly int m_sessionNonceLength;
        private const int kMaxCapEvictionAttempts = 3;

        /// <summary>
        /// Gets the length of the Session nonces this Server issues: its own
        /// <see cref="SecurityConfiguration.NonceLength"/>, kept within the 32 to
        /// 128 bytes OPC 10000-4 5.7.2.2 (Table 15) allows.
        /// </summary>
        /// <remarks>
        /// The length used to come from the process wide minimum the server set
        /// with <c>Nonce.SetMinNonceValue</c>, so a second server in the process
        /// changed the nonce length of the first.
        /// </remarks>
        private static int GetSessionNonceLength(ApplicationConfiguration configuration)
        {
            int configured = configuration.SecurityConfiguration?.NonceLength ?? kMinSessionNonceLength;
            return Math.Min(Math.Max(configured, kMinSessionNonceLength), kMaxSessionNonceLength);
        }

        /// <summary>
        /// Pairs an activated identity with the effective identity it was mapped to.
        /// </summary>
        private sealed record ImpersonatedIdentity(IUserIdentity Identity, IUserIdentity EffectiveIdentity);

        /// <summary>
        /// Confirms a committed binding for a request that was classified with it. Runs the
        /// checks of <see cref="TryGetSessionContext"/> whose outcome can change while the
        /// binding and the request's channel context stay the same, without looking up the
        /// token and the session again.
        /// </summary>
        /// <remarks>
        /// Removing the session or committing another activation replaces the dispatch binding
        /// (a commit always creates a new instance), and only a shutdown empties the token
        /// index without that. A change of the session's client channel certificate, which
        /// requests are validated against, does not replace the binding: it is detected
        /// through <see cref="SessionActivationState.CertificateVersion"/>.
        /// </remarks>
        private sealed class BindingLiveness : ISessionBindingLiveness
        {
            public BindingLiveness(
                SessionManager manager,
                Session session,
                SessionActivationState state,
                SessionBindingContext binding)
            {
                m_manager = manager;
                m_session = session;
                m_state = state;
                m_binding = binding;
                m_certificateVersion = state.CertificateVersion;
            }

            /// <inheritdoc/>
            public bool IsCurrent(SecureChannelContext channelContext)
            {
                Session? session = Volatile.Read(ref m_session);
                return session != null &&
                    ReferenceEquals(m_state.DispatchBinding, m_binding) &&
                    m_state.CertificateVersion == m_certificateVersion &&
                    !Volatile.Read(ref m_manager.m_stopping) &&
                    session.Activated &&
                    !SessionTermination.IsClosingOrClaimed(session) &&
                    !session.HasExpired &&
                    session.IsSecureChannelValid(channelContext.SecureChannelId);
            }

            /// <summary>
            /// Drops the session once the binding was replaced, so the owners that still
            /// reference the binding do not keep a closed session alive.
            /// </summary>
            public void Release()
            {
                Volatile.Write(ref m_session, null);
            }

            private readonly SessionManager m_manager;
            private readonly SessionActivationState m_state;
            private readonly SessionBindingContext m_binding;
            private readonly int m_certificateVersion;
            private Session? m_session;
        }

        private sealed class SessionActivationState
        {
            public SessionActivationState(
                ByteString originalClientChannelCertificate,
                string securityPolicyUri,
                MessageSecurityMode securityMode)
            {
                OriginalClientChannelCertificate = originalClientChannelCertificate;
                SecurityPolicyUri = securityPolicyUri;
                SecurityMode = securityMode;
            }

            public SemaphoreSlim Lock { get; } = new(1, 1);

            /// <summary>
            /// Orders sessions by creation where ClientConnectionTime cannot: on a coarse
            /// clock (about 15 ms on .NET Framework) sessions created back to back share it.
            /// </summary>
            public long CreationSequence { get; } = Interlocked.Increment(ref s_lastCreationSequence);

            public ByteString OriginalClientChannelCertificate
            {
                get => m_originalClientChannelCertificate;
                set
                {
                    m_originalClientChannelCertificate = value;
                    Interlocked.Increment(ref m_certificateVersion);
                }
            }

            /// <summary>
            /// Incremented whenever <see cref="OriginalClientChannelCertificate"/> is set. A
            /// binding liveness check detects through it that the certificate requests are
            /// validated against changed after the binding was committed.
            /// </summary>
            public int CertificateVersion => Volatile.Read(ref m_certificateVersion);

            private ByteString m_originalClientChannelCertificate;
            private int m_certificateVersion;

            public string SecurityPolicyUri { get; set; }

            public MessageSecurityMode SecurityMode { get; set; }

            public UserTokenType ClientUserTokenType { get; set; }

            public string? ClientUserId { get; set; }

            public bool HasClientUserId { get; set; }

            public bool RequiresNewChannelChecks { get; set; }

            /// <summary>
            /// The session was materialized by <see cref="RestoreSessionAsync"/> and no
            /// activation has committed it yet; read and cleared under the activation gate.
            /// </summary>
            public bool RestorePending { get; set; }

            public long ActivationSequence { get; set; }

            /// <summary>
            /// The committed binding; written under the bindings lock.
            /// </summary>
            public SessionBindingContext? BindingContext
            {
                get => m_bindingContext;
                set
                {
                    SessionBindingContext? previous = m_bindingContext;
                    m_bindingContext = value;
                    PublishDispatchBinding();
                    // A replaced binding is never dispatched again: let it release the session.
                    if (!ReferenceEquals(previous, value))
                    {
                        (previous?.Liveness as BindingLiveness)?.Release();
                    }
                }
            }

            /// <summary>
            /// An activation is between Session.Activate and the binding commit; written
            /// under the bindings lock.
            /// </summary>
            public bool IsCommitting
            {
                get => Volatile.Read(ref m_isCommitting);
                set
                {
                    Volatile.Write(ref m_isCommitting, value);
                    PublishDispatchBinding();
                }
            }

            /// <summary>
            /// The binding requests may be dispatched under: <see cref="BindingContext"/>
            /// while no activation is committing, otherwise <c>null</c>. Republished by
            /// every writer of the two, so a single read gives a consistent pair without
            /// the bindings lock. A commit always creates a new binding instance, so an
            /// unchanged reference means the binding was not replaced.
            /// </summary>
            public SessionBindingContext? DispatchBinding => Volatile.Read(ref m_dispatchBinding);

            private void PublishDispatchBinding()
            {
                Volatile.Write(ref m_dispatchBinding, m_isCommitting ? null : m_bindingContext);
            }

            private SessionBindingContext? m_bindingContext;
            private bool m_isCommitting;
            private SessionBindingContext? m_dispatchBinding;

            /// <summary>
            /// An ActivateSession holds the activation gate and was admitted; set and read
            /// under the bindings lock.
            /// </summary>
            public bool ActivationInFlight { get; set; }

            /// <summary>
            /// The session was claimed as a cap eviction victim; set and read under the
            /// bindings lock. An activation that acquires the gate afterwards fails.
            /// </summary>
            public bool CapEvictionClaimed { get; set; }

            /// <summary>
            /// The effective identity the authenticator returned
            /// for the activated identity, before the mandatory roles were added. Live role
            /// re-evaluation starts from it so roles granted only to the effective identity
            /// survive a role configuration change.
            /// </summary>
            public ImpersonatedIdentity? Impersonated
            {
                get => Volatile.Read(ref m_impersonated);
                set => Volatile.Write(ref m_impersonated, value);
            }

            private ImpersonatedIdentity? m_impersonated;
            private static long s_lastCreationSequence;
        }

        /// <inheritdoc/>
        public event SessionEventHandler SessionCreated
        {
            add
            {
                lock (m_eventLock)
                {
                    m_SessionCreated += value;
                }
            }
            remove
            {
                lock (m_eventLock)
                {
                    m_SessionCreated -= value;
                }
            }
        }

        /// <inheritdoc/>
        public event SessionEventHandler SessionActivated
        {
            add
            {
                lock (m_eventLock)
                {
                    m_SessionActivated += value;
                }
            }
            remove
            {
                lock (m_eventLock)
                {
                    m_SessionActivated -= value;
                }
            }
        }

        /// <inheritdoc/>
        public event SessionEventHandler SessionDiagnosticsChanged
        {
            add
            {
                lock (m_eventLock)
                {
                    m_SessionDiagnosticsChanged += value;
                }
            }
            remove
            {
                lock (m_eventLock)
                {
                    m_SessionDiagnosticsChanged -= value;
                }
            }
        }

        /// <inheritdoc/>
        public event SessionEventHandler SessionClosing
        {
            add
            {
                lock (m_eventLock)
                {
                    m_SessionClosing += value;
                }
            }
            remove
            {
                lock (m_eventLock)
                {
                    m_SessionClosing -= value;
                }
            }
        }

        /// <inheritdoc/>
        public event SessionEventHandler SessionChannelKeepAlive
        {
            add
            {
                lock (m_eventLock)
                {
                    m_SessionChannelKeepAlive += value;
                }
            }
            remove
            {
                lock (m_eventLock)
                {
                    m_SessionChannelKeepAlive -= value;
                }
            }
        }

        /// <inheritdoc/>
        public virtual IList<ISession> GetSessions()
        {
            return [.. m_sessions.Values];
        }

        /// <inheritdoc/>
        public ISession? GetSession(NodeId authenticationToken)
        {
            // find session.
            if (m_sessions.TryGetValue(authenticationToken, out Session? session))
            {
                return session;
            }
            return null;
        }

        /// <summary>
        /// Checks whether this exact session object is still registered after a NodeManager callback.
        /// </summary>
        internal static bool ContainsRegisteredSession(ISessionManager manager, ISession session)
        {
            if (TryGetRegistration(manager, session, out bool registered))
            {
                return registered;
            }

            // A session manager view that is not a SessionManager answers through its session list.
            foreach (ISession current in manager.GetSessions())
            {
                if (ReferenceEquals(current, session))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The session manager that a session manager view belongs to.
        /// </summary>
        /// <param name="manager">The session manager view.</param>
        /// <returns>
        /// The session manager, or <c>null</c> for no manager or an <see cref="ISessionManager"/> that does
        /// not derive from <see cref="SessionManager"/>. The server never runs with such a manager; callers
        /// treat it as one that holds no sessions.
        /// </returns>
        internal static SessionManager? Resolve(ISessionManager? manager)
        {
            return manager as SessionManager;
        }

        /// <summary>
        /// The session manager that runs the session services for a session manager view.
        /// </summary>
        /// <param name="manager">The session manager view the server is bound to.</param>
        /// <returns>The session manager.</returns>
        /// <exception cref="ServiceResultException">
        /// <see cref="StatusCodes.BadInternalError"/> when the view does not derive from
        /// <see cref="SessionManager"/>. Server startup refuses such a manager, so only a server
        /// bound by hand can reach this.
        /// </exception>
        internal static SessionManager Require(ISessionManager manager)
        {

            return manager as SessionManager ??
                throw ServiceResultException.Create(
                    StatusCodes.BadInternalError,
                    "The session manager {0} does not derive from SessionManager.",
                    manager?.GetType().Name ?? "null");
        }

        /// <summary>
        /// Checks the exact registration of a session in a session manager by token lookup, without listing
        /// the sessions.
        /// </summary>
        /// <param name="manager">The session manager.</param>
        /// <param name="session">The session object to check.</param>
        /// <param name="registered">
        /// Whether the session object is registered; <c>false</c> for an <see cref="ISession"/> that no
        /// <see cref="SessionManager"/> created.
        /// </param>
        /// <returns>
        /// <c>false</c> when <paramref name="manager"/> is only a session manager view (a test double), whose
        /// registration only its session list can answer.
        /// </returns>
        internal static bool TryGetRegistration(ISessionManager manager, ISession session, out bool registered)
        {
            if (Resolve(manager) is { } owner)
            {
                registered = Session.Resolve(session) is { } runtime && runtime.IsRegisteredWith(owner);
                return true;
            }
            registered = false;
            return false;
        }

        /// <summary>
        /// Gets the lockout key for a client without using client-controlled session metadata.
        /// A client has the same key with and without a Session, so it cannot try more
        /// passwords by using both.
        /// </summary>
        /// <param name="session">The Session, or <c>null</c> for a Session-less request.</param>
        /// <param name="channelContext">The channel of the request.</param>
        private string GetClientLockoutKey(
            ISession? session,
            SecureChannelContext? channelContext)
        {
            // Mutual TLS: the handshake has validated the certificate, and every request has
            // it, while a Session has none with SecurityPolicy None. A binary WebSocket
            // connection has the certificate of its SecureChannel instead.
            if (m_httpsMutualTls &&
                channelContext is { ClientChannelCertificate.Length: > 0 } &&
                channelContext.EndpointDescription?.EndpointUrl is { } endpointUrl &&
                (Utils.IsUriHttpsScheme(endpointUrl) ||
                    (Utils.IsUriWssScheme(endpointUrl) && channelContext.MessageEncoding == RequestEncoding.Json)))
            {
                return HashForLockoutKey(channelContext.ClientChannelCertificate.ToArray());
            }

            if (session?.ClientCertificate != null)
            {
                return HashForLockoutKey(session.ClientCertificate.RawData);
            }

            if (channelContext?.PeerAddress != null)
            {
                return "peer:" + channelContext.PeerAddress;
            }

            // HTTP bindings may share a channel id across the entire listener.
            // Without an observed peer, isolate the fallback to this server-created session.
            return session != null
                ? "session:" + session.Id
                : "channel:" + channelContext?.SecureChannelId;
        }

        private static string HashForLockoutKey(byte[] identity)
        {
            return CoreUtils.ToHexString(SHA256.HashData(identity));
        }

        /// <summary>
        /// Separates accounts and token types without retaining user-controlled key material.
        /// </summary>
        private AuthenticationLockoutKey? GetAuthenticationLockoutKey(
            ISession session,
            SecureChannelContext channelContext,
            IUserIdentityTokenHandler identity,
            UserTokenPolicy? policy)
        {
            byte[]? account = null;
            switch (identity.Token)
            {
                case UserNameIdentityToken { UserName: { Length: > 0 } userName }:
                    account = Encoding.UTF8.GetBytes(userName);
                    break;
                case X509IdentityToken token:
                    if (!token.CertificateData.IsEmpty && RequiresUserCertificateSignature(session, policy))
                    {
                        using var certificate = Certificate.FromRawData(token.CertificateData);
                        account = certificate.RawData;
                    }
                    break;
                case IssuedIdentityToken:
                    // The authenticator, not the raw issued token, establishes the account.
                    break;
                default:
                    return null;
            }

            return new AuthenticationLockoutKey(
                GetClientLockoutKey(session, channelContext),
                identity.TokenType,
                account == null ? null : HashForLockoutKey(account));
        }

        private bool RequiresUserCertificateSignature(ISession session, UserTokenPolicy? policy)
        {
            EndpointDescription endpoint = session.EndpointDescription;
            string? securityPolicyUri = string.IsNullOrEmpty(policy?.SecurityPolicyUri)
                ? endpoint.SecurityPolicyUri
                : policy.SecurityPolicyUri;

            if (securityPolicyUri == null ||
                securityPolicyUri == SecurityPolicies.None ||
                !ServerBase.RequireEncryption(endpoint))
            {
                return false;
            }

            ISecurityPolicyRegistry policies =
                (m_server as ISecurityPolicyRegistryProvider)?.SecurityPolicyRegistry ?? SecurityPolicies.Default;
            return policies.GetInfo(securityPolicyUri) is
            { AsymmetricSignatureAlgorithm: not AsymmetricSignatureAlgorithm.None };
        }

        private AuthenticationLockoutTable GetAuthenticationLockoutTable(AuthenticationLockoutKey key)
        {
            if (key.TokenType.HasValue)
            {
                return m_accountLockouts;
            }
            return key.IsTokenValidation ? m_validationLockouts : m_applicationLockouts;
        }

        /// <summary>
        /// Rejects activation if the origin or account is locked out, or its table has no room for a new key.
        /// </summary>
        private void ThrowIfAuthenticationLockedOut(AuthenticationLockoutKey? lockoutKey)
        {
            if (lockoutKey is not { } key)
            {
                return;
            }

            long remainingSeconds;
            lock (m_authenticationLockoutLock)
            {
                long now = m_timeProvider.GetTimestamp();
                AuthenticationLockoutTable table = GetAuthenticationLockoutTable(key);
                if (!table.Entries.TryGetValue(key, out ClientLockoutInfo? lockoutInfo))
                {
                    AccountLockoutOrigin origin = GetAccountLockoutOriginLocked(key);
                    if (table.OverflowEndTicks > now || origin.OverflowEndTicks > now)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadUserAccessDenied,
                            "Authentication lockout tracking is temporarily at capacity.");
                    }

                    if (origin.Count >= MaxAuthenticationLockoutEntriesPerOrigin ||
                        IsGlobalAuthenticationLockoutCapacityExhaustedLocked(table, key))
                    {
                        if (now - m_lastAuthenticationLockoutSweep >= m_timeProvider.TimestampFrequency)
                        {
                            m_lastAuthenticationLockoutSweep = now;
                            PruneExpiredAuthenticationLockoutsLocked(now);
                        }
                        if (GetAccountLockoutOriginLocked(key).Count >= MaxAuthenticationLockoutEntriesPerOrigin ||
                            IsGlobalAuthenticationLockoutCapacityExhaustedLocked(table, key))
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadUserAccessDenied,
                                "Authentication lockout tracking is temporarily at capacity.");
                        }
                    }
                    return;
                }
                if (!lockoutInfo.IsLockedOut(now))
                {
                    return;
                }
                remainingSeconds = (lockoutInfo.LockoutEndTicks - now) / m_timeProvider.TimestampFrequency;
            }

            m_logger.ClientClientKeyIsLockedOutRemainingLockout(key.Origin, remainingSeconds);
            throw new ServiceResultException(
                StatusCodes.BadUserAccessDenied,
                $"Too many failed authentication attempts. Try again in {remainingSeconds} seconds.");
        }

        private void PruneExpiredAuthenticationLockouts()
        {
            if (m_maxFailedAuthenticationAttempts <= 0)
            {
                return;
            }

            lock (m_authenticationLockoutLock)
            {
                long now = m_timeProvider.GetTimestamp();
                if (now - m_lastAuthenticationLockoutSweep < m_failureExpirationTicks)
                {
                    return;
                }
                m_lastAuthenticationLockoutSweep = now;

                PruneExpiredAuthenticationLockoutsLocked(now);
            }
        }

        private void PruneExpiredAuthenticationLockoutsLocked(long now)
        {
            PruneExpiredAuthenticationLockoutsLocked(m_accountLockouts, now);
            PruneExpiredAuthenticationLockoutsLocked(m_applicationLockouts, now);
            PruneExpiredAuthenticationLockoutsLocked(m_validationLockouts, now);

            List<string>? expired = null;
            foreach ((string origin, AccountLockoutOrigin state) in m_accountLockoutOrigins)
            {
                if (state.Count == 0 && state.OverflowEndTicks <= now)
                {
                    (expired ??= []).Add(origin);
                }
            }
            if (expired != null)
            {
                foreach (string origin in expired)
                {
                    m_accountLockoutOrigins.Remove(origin);
                }
            }
        }

        private void PruneExpiredAuthenticationLockoutsLocked(AuthenticationLockoutTable table, long now)
        {
            List<AuthenticationLockoutKey>? expired = null;
            foreach (KeyValuePair<AuthenticationLockoutKey, ClientLockoutInfo> entry in table.Entries)
            {
                if (entry.Value.IsExpired(now, m_failureExpirationTicks))
                {
                    (expired ??= []).Add(entry.Key);
                }
            }
            if (expired != null)
            {
                foreach (AuthenticationLockoutKey key in expired)
                {
                    RemoveAuthenticationLockoutLocked(table, key, now);
                }
            }
        }

        private void RemoveAuthenticationLockoutLocked(
            AuthenticationLockoutTable table,
            AuthenticationLockoutKey key,
            long now)
        {
            table.Entries.Remove(key);
            if (!key.TokenType.HasValue)
            {
                return;
            }
            AccountLockoutOrigin origin = m_accountLockoutOrigins[key.Origin];
            int count = origin.Count - 1;
            if (count == 0 && origin.OverflowEndTicks <= now)
            {
                m_accountLockoutOrigins.Remove(key.Origin);
            }
            else
            {
                m_accountLockoutOrigins[key.Origin] = origin with { Count = count };
            }
        }

        private AccountLockoutOrigin GetAccountLockoutOriginLocked(AuthenticationLockoutKey key)
        {
            return key.TokenType.HasValue && m_accountLockoutOrigins.TryGetValue(key.Origin, out AccountLockoutOrigin state)
                ? state
                : default;
        }

        private bool IsGlobalAuthenticationLockoutCapacityExhaustedLocked(
            AuthenticationLockoutTable table,
            AuthenticationLockoutKey key)
        {
            // An origin can retain its overflow timer after its last account entry is removed.
            return table.Entries.Count >= MaxAuthenticationLockoutEntries ||
                (key.TokenType.HasValue &&
                    m_accountLockoutOrigins.Count >= MaxAuthenticationLockoutEntries &&
                    !m_accountLockoutOrigins.ContainsKey(key.Origin));
        }

        /// <summary>
        /// Records a failed authentication attempt for a client.
        /// </summary>
        private void RecordFailedAuthentication(AuthenticationLockoutKey key)
        {
            ClientLockoutInfo lockoutInfo;
            long currentTicks;
            lock (m_authenticationLockoutLock)
            {
                currentTicks = m_timeProvider.GetTimestamp();
                AuthenticationLockoutTable table = GetAuthenticationLockoutTable(key);
                if (table.Entries.TryGetValue(key, out ClientLockoutInfo? existing))
                {
                    if (existing.IsLockedOut(currentTicks))
                    {
                        return;
                    }
                    lockoutInfo = existing.IncrementFailures(
                        currentTicks, m_lockoutDurationTicks, m_failureExpirationTicks,
                        m_maxFailedAuthenticationAttempts);
                }
                else
                {
                    AccountLockoutOrigin origin = GetAccountLockoutOriginLocked(key);
                    if (origin.Count >= MaxAuthenticationLockoutEntriesPerOrigin)
                    {
                        m_accountLockoutOrigins[key.Origin] =
                            origin with { OverflowEndTicks = currentTicks + m_lockoutDurationTicks };
                        return;
                    }
                    if (IsGlobalAuthenticationLockoutCapacityExhaustedLocked(table, key))
                    {
                        // Another authentication may have consumed the last slot while this one was in flight.
                        table.OverflowEndTicks = currentTicks + m_lockoutDurationTicks;
                        return;
                    }
                    lockoutInfo = new ClientLockoutInfo(
                        1, currentTicks, m_lockoutDurationTicks, m_maxFailedAuthenticationAttempts);
                    if (key.TokenType.HasValue)
                    {
                        m_accountLockoutOrigins[key.Origin] = origin with { Count = origin.Count + 1 };
                    }
                }
                table.Entries[key] = lockoutInfo;
            }

            if (lockoutInfo.IsLockedOut(currentTicks))
            {
                long remainingSeconds = (lockoutInfo.LockoutEndTicks - currentTicks) / m_timeProvider.TimestampFrequency;
                m_logger.ClientClientKeyHasBeenLockedOutAfter(key.Origin, lockoutInfo.FailedAttempts, remainingSeconds);
            }
        }

        /// <summary>
        /// Clears the failed authentication attempts for a client after successful authentication.
        /// </summary>
        private void ClearFailedAuthentication(AuthenticationLockoutKey key)
        {
            lock (m_authenticationLockoutLock)
            {
                AuthenticationLockoutTable table = GetAuthenticationLockoutTable(key);
                long now = m_timeProvider.GetTimestamp();
                if (table.Entries.TryGetValue(key, out ClientLockoutInfo? entry) &&
                    !entry.IsLockedOut(now))
                {
                    RemoveAuthenticationLockoutLocked(table, key, now);
                }
            }
        }

        /// <summary>
        /// Clears all tracked failed authentication attempts and lockouts.
        /// Intended for diagnostic and test scenarios.
        /// </summary>
        public void ClearAuthenticationLockouts()
        {
            lock (m_authenticationLockoutLock)
            {
                m_accountLockouts.Clear();
                m_applicationLockouts.Clear();
                m_validationLockouts.Clear();
                m_accountLockoutOrigins.Clear();
            }
        }

        private readonly record struct AuthenticationLockoutKey(
            string Origin,
            UserTokenType? TokenType,
            string? Account,
            bool IsTokenValidation = false);

        private readonly record struct AccountLockoutOrigin(int Count, long OverflowEndTicks);

        /// <summary>
        /// Holds failure entries and the capacity backstop for a single type of lockout.
        /// </summary>
        private sealed class AuthenticationLockoutTable
        {
            public Dictionary<AuthenticationLockoutKey, ClientLockoutInfo> Entries { get; } = [];
            public long OverflowEndTicks { get; set; }

            public void Clear()
            {
                Entries.Clear();
                OverflowEndTicks = 0;
            }
        }

        /// <summary>
        /// Tracks failed authentication attempts and lockout state for a client.
        /// </summary>
        private sealed class ClientLockoutInfo
        {
            public ClientLockoutInfo(
                int failedAttempts,
                long lastFailureTicks,
                long lockoutDurationTicks,
                int maxAttempts)
            {
                FailedAttempts = failedAttempts;
                LastFailureTicks = lastFailureTicks;
                LockoutEndTicks = failedAttempts >= maxAttempts
                    ? lastFailureTicks + lockoutDurationTicks
                    : 0;
            }

            public int FailedAttempts { get; }
            public long LastFailureTicks { get; }
            public long LockoutEndTicks { get; }

            public bool IsLockedOut(long currentTicks)
            {
                return LockoutEndTicks > currentTicks;
            }

            public bool IsExpired(long currentTicks, long expirationTicks)
            {
                return !IsLockedOut(currentTicks) && (currentTicks - LastFailureTicks) > expirationTicks;
            }

            public ClientLockoutInfo IncrementFailures(
                long currentTicks,
                long lockoutDurationTicks,
                long expirationTicks,
                int maxAttempts)
            {
                if (IsExpired(currentTicks, expirationTicks))
                {
                    return new ClientLockoutInfo(1, currentTicks, lockoutDurationTicks, maxAttempts);
                }

                return new ClientLockoutInfo(
                    FailedAttempts + 1,
                    currentTicks,
                    lockoutDurationTicks,
                    maxAttempts);
            }
        }
    }

    /// <summary>
    /// Source-generated log messages for SessionManager.
    /// </summary>
    internal static partial class SessionManagerLog
    {
        [LoggerMessage(EventId = ServerEventIds.SessionManager + 0, Level = LogLevel.Warning,
            Message = "Client {ClientKey} is locked out. Remaining lockout time: {RemainingSeconds} seconds.")]
        public static partial void ClientClientKeyIsLockedOutRemainingLockout(
            this ILogger logger,
            [SensitiveText] string? clientKey,
            long remainingSeconds);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 1, Level = LogLevel.Debug,
            Message = "Failed to populate channel context for authentication.")]
        public static partial void FailedToPopulateChannelContextForAuthentication(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 2, Level = LogLevel.Warning,
            Message = "Failed to re-evaluate session {SessionId} identity after Role configuration change.")]
        public static partial void FailedToReEvaluateSessionSessionIdIdentity(
            this ILogger logger,
            Exception ex,
            NodeId sessionId);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 3, Level = LogLevel.Warning,
            Message = "Failed to mark sessions stale after Role configuration change.")]
        public static partial void FailedToMarkSessionsStaleAfterRole(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 4, Level = LogLevel.Trace,
            Message = "Session event handler raised an exception.")]
        public static partial void SessionEventHandlerRaisedAnException(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 5, Level = LogLevel.Information,
            Message = "Server - Session Monitor Thread Started.")]
        public static partial void ServerSessionMonitorThreadStarted(this ILogger logger);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 6, Level = LogLevel.Trace,
            Message = "Server - Session Monitor Thread Exited Normally.")]
        public static partial void ServerSessionMonitorThreadExitedNormally(this ILogger logger);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 7, Level = LogLevel.Error,
            Message = "Server - Session Monitor Thread Exited Unexpectedly")]
        public static partial void ServerSessionMonitorThreadExitedUnexpectedly(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 8, Level = LogLevel.Warning,
            Message = "Client {ClientKey} has been locked out after {FailedAttempts} failed authentication " +
                "attempts. Lockout expires in {RemainingSeconds} seconds.")]
        public static partial void ClientClientKeyHasBeenLockedOutAfter(
            this ILogger logger,
            [SensitiveText] string? clientKey,
            int failedAttempts,
            long remainingSeconds);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 9, Level = LogLevel.Error,
            Message = "Server - Session Monitor failed to process session {SessionId}.")]
        public static partial void FailedToCloseTimedOutSession(
            this ILogger logger,
            Exception ex,
            NodeId sessionId);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 17, Level = LogLevel.Warning,
            Message = "Server - Session activated callback failed for session {SessionId}; the activation stands.")]
        public static partial void SessionActivatedCallbackFailed(
            this ILogger logger,
            Exception ex,
            NodeId sessionId);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 11, Level = LogLevel.Information,
            Message = "Server - Closing non-activated session {SessionId}: the session limit of " +
                "{MaxSessionCount} is reached.")]
        public static partial void ClosingNonActivatedSessionAtCap(
            this ILogger logger,
            NodeId sessionId,
            int maxSessionCount);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 10, Level = LogLevel.Warning,
            Message = "Server - Failed to close session {SessionId} at shutdown.")]
        public static partial void FailedToCloseSessionAtShutdown(
            this ILogger logger,
            Exception ex,
            NodeId sessionId);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 18, Level = LogLevel.Warning,
            Message = "Server - Rejected the access token of a session-less request ({Outcome}).")]
        public static partial void SessionlessAccessTokenRejected(
            this ILogger logger,
            AuthenticationOutcome outcome);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 13, Level = LogLevel.Warning,
            Message = "Server - Rejected the Basic credentials of a session-less request ({Outcome}).")]
        public static partial void SessionlessBasicCredentialsRejected(
            this ILogger logger,
            AuthenticationOutcome outcome);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 19, Level = LogLevel.Debug,
            Message = "Server - Refused a session-less {RequestType} request, the {Limit} limit is reached.")]
        public static partial void SessionlessRequestRefused(
            this ILogger logger,
            SessionlessLimit limit,
            RequestType requestType);

        [LoggerMessage(EventId = ServerEventIds.SessionManager + 12, Level = LogLevel.Warning,
            Message = "Server - Failed to discard restored session {SessionId} after its activation failed.")]
        public static partial void FailedToDiscardRestoredSession(
            this ILogger logger,
            Exception ex,
            NodeId sessionId);
    }
}
