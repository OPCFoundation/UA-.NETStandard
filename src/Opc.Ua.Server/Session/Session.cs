// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Identity;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A session of the server.
    /// </summary>
    /// <remarks>
    /// Only <see cref="SessionManager"/> creates sessions; the server runs every request,
    /// subscription and continuation point of a session through this type. Code that only
    /// reads a session uses <see cref="ISession"/>. An <see cref="ISession"/> that a
    /// <see cref="SessionManager"/> did not create is treated as an unknown session.
    /// </remarks>
    public sealed class Session : ISession, IDisposable
    {
        /// <summary>
        /// The session that a session view belongs to.
        /// </summary>
        /// <param name="session">The session view.</param>
        /// <returns>
        /// The session, or <c>null</c> for no session or an <see cref="ISession"/> that no
        /// <see cref="SessionManager"/> created, which callers treat as an unknown session.
        /// </returns>
        internal static Session? Resolve(ISession? session)
        {
            return session as Session;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="Session"/> class.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="server">The Server object.</param>
        /// <param name="serverCertificate">The server certificate.</param>
        /// <param name="authenticationToken">The unique private identifier assigned to the Session.</param>
        /// <param name="clientNonce">The client nonce.</param>
        /// <param name="serverNonce">The server nonce.</param>
        /// <param name="sessionName">The name assigned to the Session.</param>
        /// <param name="clientDescription">Application description for the client application.</param>
        /// <param name="endpointUrl">The endpoint URL.</param>
        /// <param name="clientCertificate">The client certificate.</param>
        /// <param name="clientCertificateChain">The client certifiate chain</param>
        /// <param name="sessionTimeout">The session timeout.</param>
        /// <param name="maxBrowseContinuationPoints">The maximum number of browse continuation points.</param>
        /// <param name="maxHistoryContinuationPoints">The maximum number of history continuation points.</param>
        internal Session(
            OperationContext context,
            IServerInternal server,
            Certificate serverCertificate,
            NodeId authenticationToken,
            ByteString clientNonce,
            Nonce serverNonce,
            string sessionName,
            ApplicationDescription clientDescription,
            string endpointUrl,
            Certificate clientCertificate,
            CertificateCollection clientCertificateChain,
            double sessionTimeout,
            int maxBrowseContinuationPoints,
            int maxHistoryContinuationPoints)
            : this(
                context,
                server,
                serverCertificate,
                authenticationToken,
                clientNonce,
                serverNonce,
                sessionName,
                clientDescription,
                endpointUrl,
                clientCertificate,
                clientCertificateChain,
                sessionTimeout,
                maxBrowseContinuationPoints,
                maxHistoryContinuationPoints,
                timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="Session"/> class with an
        /// explicit <see cref="TimeProvider"/>.
        /// </summary>
        /// <param name="context">The context.</param>
        /// <param name="server">The Server object.</param>
        /// <param name="serverCertificate">The server certificate.</param>
        /// <param name="authenticationToken">The unique private identifier assigned to the Session.</param>
        /// <param name="clientNonce">The client nonce.</param>
        /// <param name="serverNonce">The server nonce.</param>
        /// <param name="sessionName">The name assigned to the Session.</param>
        /// <param name="clientDescription">Application description for the client application.</param>
        /// <param name="endpointUrl">The endpoint URL.</param>
        /// <param name="clientCertificate">The client certificate.</param>
        /// <param name="clientCertificateChain">The client certifiate chain</param>
        /// <param name="sessionTimeout">The session timeout.</param>
        /// <param name="maxBrowseContinuationPoints">The maximum number of browse continuation points.</param>
        /// <param name="maxHistoryContinuationPoints">The maximum number of history continuation points.</param>
        /// <param name="timeProvider">
        /// Optional <see cref="TimeProvider"/> used for monotonic timeout
        /// calculations and last-contact diagnostics. When <c>null</c>, the
        /// time provider exposed by the server (via
        /// <see cref="ITimeProviderProvider"/>) is used, falling back to
        /// <see cref="TimeProvider.System"/>.
        /// </param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="context"/> compares equal to <see langword="null"/>.
        /// </exception>
        internal Session(
            OperationContext context,
            IServerInternal server,
            Certificate serverCertificate,
            NodeId authenticationToken,
            ByteString clientNonce,
            Nonce serverNonce,
            string sessionName,
            ApplicationDescription clientDescription,
            string endpointUrl,
            Certificate clientCertificate,
            CertificateCollection clientCertificateChain,
            double sessionTimeout,
            int maxBrowseContinuationPoints,
            int maxHistoryContinuationPoints,
            TimeProvider? timeProvider)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            // verify that a secure channel was specified.
            if (context.ChannelContext == null)
            {
                throw new ServiceResultException(StatusCodes.BadSecureChannelIdInvalid);
            }

            m_server = server ?? throw new ArgumentNullException(nameof(server));
            m_authenticationToken = authenticationToken;
            m_timeProvider = timeProvider
                ?? (server as ITimeProviderProvider)?.TimeProvider
                ?? TimeProvider.System;
            m_securityPolicies =
                (server as ISecurityPolicyRegistryProvider)?.SecurityPolicyRegistry
                ?? SecurityPolicies.Default;
            m_eventLogger = server.Telemetry.CreateLogger(
                ServerCompatibilityEventIds.CategoryName);
            ClientNonce = clientNonce;
            m_serverNonce = serverNonce;
            SessionName = sessionName;
            // The session owns an independent ref-counted handle on the server
            // certificate so it stays valid for the whole session lifetime even
            // if the certificate registry is updated. Only test sessions have none.
            m_serverCertificate = serverCertificate?.AddRef()!;
            ClientCertificate = clientCertificate;

            m_clientIssuerCertificates = clientCertificateChain;

            SecureChannelId = context.ChannelContext.SecureChannelId;
            m_continuationPoints = new SessionContinuationPoints(
                () => Id,
                maxBrowseContinuationPoints,
                maxHistoryContinuationPoints,
                server.TryGetSubscriptionStore() as IContinuationPointStore,
                (server as IHistoryContinuationPointStoreProvider)?
                    .HistoryContinuationPointStore,
                new Historian.HistorianContinuationPointCodec(server),
                server.NamespaceUris);
            EndpointDescription = context.ChannelContext.EndpointDescription!;

            // use anonymous the default identity.
            Identity = new UserIdentity();
            m_identityState = new IdentityState(Identity, 0, 0);

            // initialize diagnostics.
            DateTime now = m_timeProvider.GetUtcNow().UtcDateTime;
            m_lastContactTickCount = m_timeProvider.GetTimestampMilliseconds();
            m_lastContactUtcTicks = now.Ticks;
            m_sessionTimeoutMs = (long)sessionTimeout;
            m_foldedContactUtcTicks = now.Ticks;
            SessionDiagnostics = new SessionDiagnosticsDataType
            {
                SessionId = default,
                SessionName = sessionName,
                ClientDescription = clientDescription,
                ServerUri = null,
                EndpointUrl = endpointUrl,
                ActualSessionTimeout = sessionTimeout,
                ClientConnectionTime = now,
                ClientLastContactTime = now
            };

            // initialize security diagnostics. The Session has no authenticated
            // user until it is activated, so ClientUserIdHistory stays empty until
            // ActivateSession records the first ClientUserId (OPC 10000-5).
            m_securityDiagnostics = new SessionSecurityDiagnosticsDataType
            {
                SessionId = Id,
                ClientUserIdOfSession = null,
                AuthenticationMechanism = Identity.TokenType.ToString(),
                Encoding = GetEncodingName(context.ChannelContext.MessageEncoding)
            };

            EndpointDescription? description = context.ChannelContext.EndpointDescription;

            if (description != null)
            {
                m_securityDiagnostics.TransportProtocol = new Uri(description.EndpointUrl!).Scheme;
                m_securityDiagnostics.SecurityMode = EndpointDescription.SecurityMode;
                m_securityDiagnostics.SecurityPolicyUri = EndpointDescription.SecurityPolicyUri;
            }

            if (clientCertificate != null)
            {
                m_securityDiagnostics.ClientCertificate = clientCertificate.RawData.ToByteString();
            }
        }

        /// <summary>
        /// Completes session creation by registering the session diagnostics
        /// node in the address space. This is the asynchronous part of session
        /// creation and must be awaited after construction (the
        /// <see cref="SessionManager"/> does this); it sets <see cref="Id"/>.
        /// </summary>
        /// <param name="context">The operation context of the create request.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <exception cref="InvalidOperationException"></exception>
        internal async ValueTask InitializeAsync(
            OperationContext context,
            CancellationToken cancellationToken = default)
        {
            // One-shot: session creation completes exactly once. Guard against a
            // second invocation re-registering the diagnostics node and
            // overwriting Id.
            if (!Id.IsNull)
            {
                throw new InvalidOperationException("The session has already been initialized.");
            }

            ServerSystemContext systemContext = m_server.DefaultSystemContext.Copy(context);

            // A requested id travels in the diagnostics; the server diagnostics
            // uses it when it is still free and assigns its own otherwise.
            SessionDiagnostics.SessionId = RequestedId;
            m_securityDiagnostics.SessionId = RequestedId;

            // create diagnostics object.
            Id = await m_server.Diagnostics.CreateSessionDiagnosticsAsync(
                systemContext,
                SessionDiagnostics,
                OnUpdateDiagnostics,
                m_securityDiagnostics,
                OnUpdateSecurityDiagnostics,
                cancellationToken).ConfigureAwait(false);

            TraceState("CREATED");
        }

        /// <summary>
        /// Returns the SessionSecurityDiagnostics encoding name for a message encoding.
        /// Part 5 12.12 requires the strings "UA Binary", "XML" or "JSON".
        /// </summary>
        internal static string GetEncodingName(RequestEncoding encoding)
        {
            return encoding switch
            {
                RequestEncoding.Binary => "UA Binary",
                RequestEncoding.Xml => "XML",
                RequestEncoding.Json => "JSON",
                _ => encoding.ToString()
            };
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the resources of the session.
        /// </summary>
        /// <exception cref="AggregateException">
        /// Managed-resource disposal was requested and more than one session resource cleanup fails.
        /// </exception>
        private void Dispose(bool disposing)
        {
            if (disposing)
            {
                Volatile.Write(ref m_disposed, 1);
                Nonce? retired;
                Nonce? prepared;
                lock (m_lock)
                {
                    m_userTokenNonceStopped = true;
                    m_userTokenSecurityPolicyUri = null;
                    retired = ReplaceUserTokenNonce(null);
                    prepared = TakePreparedUserTokenNonce();
                }
                List<Exception>? failures = null;
                Cleanup(() => retired?.Dispose());
                Cleanup(() => prepared?.Dispose());
                Cleanup(m_continuationPoints.Clear);
                IdentityToken = null!;
                Cleanup(() => ClientCertificate?.Dispose());
                Cleanup(() => m_clientIssuerCertificates?.Dispose());
                try
                {
                    m_serverCertificate?.Dispose();
                }
                catch (Exception failure) when (failure is not OutOfMemoryException)
                {
                    (failures ??= []).Add(failure);
                }
                if (failures is { Count: 1 })
                {
                    ExceptionDispatchInfo.Capture(failures[0]).Throw();
                }
                if (failures is { Count: > 1 })
                {
                    throw new AggregateException("Session disposal failed.", failures);
                }

                void Cleanup(Action action)
                {
                    try
                    {
                        action();
                    }
                    catch (Exception failure) when (failure is not OutOfMemoryException)
                    {
                        (failures ??= []).Add(failure);
                    }
                }
            }
        }

        /// <summary>
        /// Gets the identifier assigned to the session when it was created.
        /// </summary>
        public NodeId Id { get; internal set; }

        /// <summary>
        /// Checks exact membership in the stock manager without publishing the private session token.
        /// </summary>
        internal bool IsRegisteredWith(SessionManager manager)
        {
            return ReferenceEquals(manager.GetSession(m_authenticationToken), this);
        }

        /// <summary>
        /// The SessionId <see cref="InitializeAsync"/> asks the server diagnostics
        /// to assign, for example a cluster-unique id or the id of a session restored from
        /// another replica of a redundant server set. A null id, or one that is already in
        /// use, lets the server diagnostics assign its own.
        /// </summary>
        internal NodeId RequestedId { get; set; }

        /// <summary>
        /// The certificate of the server that created the session when it was restored on
        /// another replica of a redundant server set. A client may keep signing the
        /// certificate it received in CreateSession (OPC 10000-4 5.7.3.2), so the client
        /// signature is also verified against it.
        /// </summary>
        internal ByteString OriginalServerCertificate { get; set; }

        /// <summary>
        /// The user identity provided by the client.
        /// </summary>
        public IUserIdentity Identity { get; private set; }

        /// <summary>
        /// The application defined mapping for user identity provided by the client.
        /// </summary>
        public IUserIdentity EffectiveIdentity { get; private set; } = null!;

        /// <summary>
        /// Gets the current authorization epoch without taking a subscription or monitored-item dependency.
        /// </summary>
        internal NotificationAuthorization? NotificationAuthorization => Volatile.Read(ref m_notificationAuthorization);

        /// <summary>
        /// Captures a request's effective identity and notification epoch together.
        /// </summary>
        internal (IUserIdentity Identity, NotificationAuthorization? Authorization, string? ClientUserId)
            CaptureNotificationContext()
        {
            lock (m_lock)
            {
                return (EffectiveIdentity, m_notificationAuthorization, m_clientUserId);
            }
        }

        /// <summary>
        /// Completes notification delivery in the current identity context.
        /// The caller already owns its subscription; identity commits never enter subscriptions.
        /// </summary>
        /// <typeparam name="T">The operation's result type.</typeparam>
        internal T ExecuteNotificationOperation<T>(Func<T> operation)
        {
            // Subscriptions of one session publish and acknowledge in parallel, each under its
            // own subscription lock; only an identity commit excludes them.
            m_notificationAuthorizationLock.EnterReadLock();
            try
            {
                return operation();
            }
            finally
            {
                m_notificationAuthorizationLock.ExitReadLock();
            }
        }

        /// <summary>
        /// Enters an identity commit: no notification operation of the session's subscriptions
        /// runs until the returned scope is disposed.
        /// </summary>
        private IdentityCommitScope EnterIdentityCommit()
        {
            m_notificationAuthorizationLock.EnterWriteLock();
            return new IdentityCommitScope(m_notificationAuthorizationLock);
        }

        /// <summary>
        /// Leaves an identity commit entered by <see cref="EnterIdentityCommit"/>.
        /// </summary>
        private readonly ref struct IdentityCommitScope
        {
            public IdentityCommitScope(ReaderWriterLockSlim gate)
            {
                m_gate = gate;
            }

            public void Dispose()
            {
                m_gate.ExitWriteLock();
            }

            private readonly ReaderWriterLockSlim m_gate;
        }

        /// <summary>
        /// Whether the session's <see cref="EffectiveIdentity"/> has been
        /// invalidated by a configuration change (e.g. Role identity-mapping
        /// rules) and should be recomputed on the next request.
        /// </summary>
        /// <remarks>
        /// A generation is advanced by <see cref="MarkIdentityStale"/> and
        /// captured refreshes clear only their own generation. Per OPC UA Part 18 §4.4.1
        /// role grants must reflect the live RoleSet without forcing the
        /// client to re-activate.
        /// </remarks>
        internal bool IsIdentityStale
        {
            get
            {
                // Every monitored item checks this per delivery; the published state avoids the lock.
                IdentityState state = Volatile.Read(ref m_identityState);
                return state.RefreshGeneration != state.Generation;
            }
        }

        /// <summary>
        /// Captures the identity and generation used for a conditional role refresh.
        /// </summary>
        /// <returns>The identity and its current refresh generation.</returns>
        internal IdentityRefreshSnapshot CaptureIdentityRefreshSnapshot()
        {
            // One published object carries the identity and its generation, so the pair stays atomic.
            IdentityState state = Volatile.Read(ref m_identityState);
            return new IdentityRefreshSnapshot(state.Identity, state.Generation);
        }

        /// <summary>
        /// Marks the session's <see cref="EffectiveIdentity"/> as stale so
        /// the next request triggers a re-evaluation of the role mapping.
        /// </summary>
        /// <remarks>
        /// Safe to call from any thread. Multiple concurrent calls advance
        /// the generation so no stale refresh can clear a newer change.
        /// </remarks>
        internal void MarkIdentityStale()
        {
            using (EnterIdentityCommit())
            {
                lock (m_lock)
                {
                    m_identityGeneration++;
                    PublishIdentityStateLocked();
                    Volatile.Write(ref m_notificationAuthorization, null);
                }
            }
        }

        /// <summary>
        /// Publishes the identity, its generation and its refresh generation after a change under
        /// <see cref="m_lock"/>, so the lock-free readers see them change together.
        /// </summary>
        private void PublishIdentityStateLocked()
        {
            Volatile.Write(
                ref m_identityState,
                new IdentityState(Identity, m_identityGeneration, m_identityRefreshGeneration));
        }

        /// <summary>
        /// The identity state the lock-free readers see; replaced, never changed.
        /// </summary>
        private sealed class IdentityState
        {
            public IdentityState(IUserIdentity identity, long generation, long refreshGeneration)
            {
                Identity = identity;
                Generation = generation;
                RefreshGeneration = refreshGeneration;
            }

            public IUserIdentity Identity { get; }

            public long Generation { get; }

            public long RefreshGeneration { get; }
        }

        /// <summary>
        /// Atomically replaces the session's <see cref="EffectiveIdentity"/>
        /// with the supplied value and clears the
        /// <see cref="IsIdentityStale"/> flag.
        /// </summary>
        /// <param name="effectiveIdentity">
        /// The newly resolved effective identity (including any roles layered
        /// on by mandatory-role assignment and the live RoleSet).
        /// </param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="effectiveIdentity"/> compares equal to <see langword="null"/>.
        /// </exception>
        internal void RefreshEffectiveIdentity(IUserIdentity effectiveIdentity)
        {
            if (effectiveIdentity == null)
            {
                throw new ArgumentNullException(nameof(effectiveIdentity));
            }

            using (EnterIdentityCommit())
            {
                lock (m_lock)
                {
                    UpdateNotificationAuthorization(IdentityToken, Identity, effectiveIdentity);
                    EffectiveIdentity = effectiveIdentity;
                    m_identityRefreshGeneration = m_identityGeneration;
                    PublishIdentityStateLocked();
                }
            }
        }

        /// <summary>
        /// Replaces the effective identity only when the captured identity generation is current.
        /// </summary>
        /// <param name="expectedIdentity">The identity captured before resolving the updated roles.</param>
        /// <param name="expectedGeneration">The refresh generation captured with the identity.</param>
        /// <param name="effectiveIdentity">The resolved identity to publish if the snapshot remains current.</param>
        /// <returns>True when the identity was replaced; false when the snapshot was stale.</returns>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="effectiveIdentity"/> compares equal to <see langword="null"/>;
        /// <paramref name="expectedIdentity"/> compares equal to <see langword="null"/>.
        /// </exception>
        internal bool TryRefreshEffectiveIdentity(
            IUserIdentity expectedIdentity,
            long expectedGeneration,
            IUserIdentity effectiveIdentity)
        {
            if (expectedIdentity == null)
            {
                throw new ArgumentNullException(nameof(expectedIdentity));
            }
            if (effectiveIdentity == null)
            {
                throw new ArgumentNullException(nameof(effectiveIdentity));
            }

            using (EnterIdentityCommit())
            {
                lock (m_lock)
                {
                    if (!ReferenceEquals(Identity, expectedIdentity) ||
                        m_identityGeneration != expectedGeneration ||
                        m_identityRefreshGeneration == m_identityGeneration)
                    {
                        return false;
                    }

                    UpdateNotificationAuthorization(IdentityToken, Identity, effectiveIdentity);
                    EffectiveIdentity = effectiveIdentity;
                    m_identityRefreshGeneration = m_identityGeneration;
                    PublishIdentityStateLocked();
                    return true;
                }
            }
        }

        /// <summary>
        /// Gets a detached copy of the current application nonce while holding the
        /// session state lock.
        /// </summary>
        internal ByteString GetServerNonceData()
        {
            lock (m_lock)
            {
                return m_serverNonce.Data.ToByteString();
            }
        }

        /// <summary>
        /// The user identity token provided by the client.
        /// </summary>
        public IUserIdentityTokenHandler IdentityToken { get; private set; } = null!;

        /// <summary>
        /// The ClientUserId of the activated user (OPC 10000-5 6.4.3), or <c>null</c>
        /// for an anonymous user.
        /// </summary>
        internal string? ClientUserId => Volatile.Read(ref m_clientUserId);

        /// <summary>
        /// Applies an update to the session diagnostics while holding the session's
        /// diagnostics lock.
        /// </summary>
        /// <remarks>
        /// Replaces the former <c>DiagnosticsLock</c> property. The session owns its lock
        /// and never hands it out, so callers cannot participate in - or deadlock against -
        /// the server's locking order. The update runs on the caller's thread; keep it
        /// short and free of I/O or callbacks into the server.
        /// </remarks>
        /// <param name="update">The mutation to apply to the diagnostics.</param>
        /// <exception cref="ArgumentNullException">Thrown if update is null.</exception>
        internal void UpdateDiagnostics(Action<SessionDiagnosticsDataType> update)
        {
            if (update == null)
            {
                throw new ArgumentNullException(nameof(update));
            }

            lock (m_diagnosticsLock)
            {
                FoldPendingDiagnosticsLocked();
                update.Invoke(SessionDiagnostics);
                PublishSessionTimeoutLocked();
            }
        }

        /// <summary>
        /// Reads a value derived from the session diagnostics while holding the session's
        /// diagnostics lock.
        /// </summary>
        /// <remarks>
        /// Use this to take a consistent snapshot of the fields needed. Do not let the
        /// diagnostics object itself escape the callback: once the lock is released, any
        /// field read from it is unsynchronized.
        /// </remarks>
        /// <typeparam name="TResult">The type of the value produced.</typeparam>
        /// <param name="read">The projection applied to the diagnostics.</param>
        /// <exception cref="ArgumentNullException">Thrown if read is null.</exception>
        public TResult ReadDiagnostics<TResult>(Func<SessionDiagnosticsDataType, TResult> read)
        {
            if (read == null)
            {
                throw new ArgumentNullException(nameof(read));
            }

            lock (m_diagnosticsLock)
            {
                FoldPendingDiagnosticsLocked();
                return read.Invoke(SessionDiagnostics);
            }
        }

        /// <summary>
        /// The diagnostics associated with the session.
        /// </summary>
        /// <remarks>
        /// Not on <see cref="ISession"/>: it is the mutable structure the diagnostics lock
        /// protects, so handing it out lets a caller read a field the owner may be writing.
        /// Callers reach values through <see cref="ReadDiagnostics{TResult}"/>, or through
        /// <see cref="SessionName"/> and <see cref="ClientApplicationUri"/> for the two the
        /// server itself needs.
        /// </remarks>
        public SessionDiagnosticsDataType SessionDiagnostics { get; }

        /// <inheritdoc/>
        /// <remarks>
        /// Read from the field rather than from the diagnostics: it is assigned once during
        /// construction and never changes, so no lock is involved.
        /// </remarks>
        public string SessionName { get; }

        /// <inheritdoc/>
        public string? ClientApplicationUri
            => ReadDiagnostics(diagnostics => diagnostics.ClientDescription?.ApplicationUri);

        /// <summary>
        /// The client Nonce associated with the session.
        /// </summary>
        internal ByteString ClientNonce { get; }

        /// <summary>
        /// The server application instance certificate used by this session.
        /// </summary>
        public Certificate ServerCertificate => m_serverCertificate;

        /// <summary>
        /// The application instance certificate associated with the client.
        /// </summary>
        public Certificate ClientCertificate { get; }

        /// <summary>
        /// The locales requested when the session was created.
        /// </summary>
        public string[] PreferredLocales { get; private set; } = null!;

        /// <summary>
        /// Whether the session timeout has elapsed since the last communication from the client.
        /// </summary>
        /// <remarks>
        /// Checked at admission and dispatch of every request, so it takes no lock. An
        /// observed expiry is recorded in the contact time, so a request that read the
        /// clock earlier cannot refresh it afterwards (see <see cref="TryRefreshLastContact"/>).
        /// </remarks>
        public bool HasExpired
        {
            get
            {
                while (true)
                {
                    long contact = ReadContactWord();
                    if ((contact & kExpiredFlag) != 0)
                    {
                        return true;
                    }
                    if (m_timeProvider.GetTimestampMilliseconds() - contact <=
                        ReadSessionTimeout())
                    {
                        return false;
                    }
                    if (Interlocked.CompareExchange(
                            ref m_lastContactTickCount, contact | kExpiredFlag, contact) == contact)
                    {
                        return true;
                    }
                }
            }
        }

        /// <summary>
        /// The last time the session was contacted by the client.
        /// </summary>
        public DateTime ClientLastContactTime
        {
            get
            {
                lock (m_diagnosticsLock)
                {
                    FoldPendingDiagnosticsLocked();
                    return (DateTime)SessionDiagnostics.ClientLastContactTime;
                }
            }
        }

        /// <summary>
        /// The monotonic tick count (milliseconds) at the last client contact.
        /// Used for timeout calculations that are immune to system time changes.
        /// </summary>
        internal long LastContactTickCount => ReadContactWord() & ~kExpiredFlag;

        /// <summary>
        /// Whether the session has been activated.
        /// </summary>
        /// <remarks>
        /// Set once under the session lock and read without it by request validation.
        /// </remarks>
        public bool Activated
        {
            get => Volatile.Read(ref m_activated);
            private set => Volatile.Write(ref m_activated, value);
        }

        /// <summary>
        /// Whether the session is being closed. Closing is entered once and never left, so a
        /// Session that started closing never serves new work again.
        /// </summary>
        public bool IsClosing => Volatile.Read(ref m_closing) != 0;

        /// <summary>
        /// Marks the session as being closed. The mark is one way: once a close has started the
        /// Session is on its way out, so nothing that would create new state for it is accepted
        /// again, even if the close itself fails.
        /// </summary>
        /// <returns>
        /// <c>true</c> when this call transitioned the session into the closing state;
        /// <c>false</c> when the session was already closing.
        /// </returns>
        internal bool MarkClosing()
        {
            return Interlocked.Exchange(ref m_closing, 1) == 0;
        }

        /// <summary>
        /// Set the ECC security policy URI
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        internal void SetUserTokenSecurityPolicy(string securityPolicyUri)
        {
            Nonce? retired;
            lock (m_lock)
            {
                if (m_userTokenNonceStopped)
                {
                    throw new ObjectDisposedException(nameof(Session));
                }
                m_userTokenSecurityPolicyUri = securityPolicyUri;
                retired = ReplaceUserTokenNonce(null);
            }
            retired?.Dispose();
        }

        /// <summary>
        /// Create new ECC ephemeral key
        /// </summary>
        /// <returns>A new ephemeral key</returns>
        /// <exception cref="ObjectDisposedException"></exception>
        internal EphemeralKeyType? GetNewEphemeralKey()
        {
            Nonce? retired;
            EphemeralKeyType key;
            lock (m_lock)
            {
                if (m_userTokenNonceStopped)
                {
                    throw new ObjectDisposedException(nameof(Session));
                }
                if (m_userTokenSecurityPolicyUri == null)
                {
                    return null;
                }
                key = CreateEphemeralKey(m_userTokenSecurityPolicyUri, out Nonce nonce);
                retired = ReplaceUserTokenNonce(nonce);
            }
            retired?.Dispose();
            return key;
        }

        /// <summary>
        /// Takes the EphemeralKey that the last committed activation installed in place
        /// of the key its identity token used, if it has not been handed out yet.
        /// </summary>
        /// <remarks>
        /// OPC 10000-6 6.8.2: without an ECDHPolicyUri the Server returns a new key only
        /// when the previous key was used in the request, and otherwise returns nothing
        /// and retains the previous key. The replacement is created before the
        /// activation commits, so a used key is never retired without one; any later
        /// change of the session key (<see cref="GetNewEphemeralKey"/>,
        /// <see cref="SetUserTokenSecurityPolicy"/>) discards it.
        /// </remarks>
        /// <returns>The new key, or <c>null</c> when there is nothing to return.</returns>
        internal EphemeralKeyType? TakeUnsentEphemeralKey()
        {
            lock (m_lock)
            {
                EphemeralKeyType? key = m_unsentEphemeralKey;
                m_unsentEphemeralKey = null;
                return key;
            }
        }

        /// <summary>
        /// Whether the client application certificate passed the server's validation
        /// when the session was created. <c>false</c> when an
        /// <see cref="StandardServer.OnApplicationCertificateError"/> override accepted
        /// a validation error: the session may still activate and sign with the
        /// certificate, but the certificate does not establish a trusted application
        /// identity for role assignment (OPC 10000-3 4.9, OPC 10000-18 4.4.4).
        /// </summary>
        internal bool ClientCertificateValidated
        {
            get => ClientCertificateProvenance.IsValidated(this);
            set => ClientCertificateProvenance.SetValidated(this, value);
        }

        /// <summary>
        /// Whether a signed EphemeralKey can be created for the policy with this
        /// session's server certificate (e.g. an ECC policy cannot be signed with an
        /// RSA certificate). Leaves the session's key state untouched, so a policy
        /// that cannot be served is rejected before the working key is discarded.
        /// </summary>
        internal bool CanCreateEphemeralKey(string securityPolicyUri)
        {
            lock (m_lock)
            {
                if (m_userTokenNonceStopped)
                {
                    throw new ObjectDisposedException(nameof(Session));
                }
                try
                {
                    CreateEphemeralKey(securityPolicyUri, out Nonce nonce);
                    nonce.Dispose();
                    return true;
                }
                catch (Exception e) when (e is not ObjectDisposedException)
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Creates a new ephemeral key for the policy, signed with the server certificate.
        /// </summary>
        private EphemeralKeyType CreateEphemeralKey(string securityPolicyUri, out Nonce nonce)
        {
            var created = Nonce.CreateNonce(securityPolicyUri);
            try
            {
                var key = new EphemeralKeyType
                {
                    PublicKey = created.Data.ToByteString(),
                    Signature = CryptoUtils.Sign(
                        new ArraySegment<byte>(created.Data!),
                        m_serverCertificate,
                        securityPolicyUri).ToByteString()
                };
                nonce = created;
                return key;
            }
            catch
            {
                created.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Returns the session's endpoint
        /// </summary>
        public EndpointDescription EndpointDescription { get; } = null!;

        /// <summary>
        /// Gets the endpoint of the channel accepted by the latest activation without changing the original endpoint.
        /// </summary>
        internal EndpointDescription BoundEndpointDescription =>
            Volatile.Read(ref m_boundEndpointDescription) ?? EndpointDescription;

        /// <summary>
        /// Returns the session's SecureChannelId
        /// </summary>
        public string SecureChannelId
        {
            get => Volatile.Read(ref m_secureChannelId);
            private set => Volatile.Write(ref m_secureChannelId, value);
        }

        /// <summary>
        /// The maximum number of browse continuation points of the session.
        /// </summary>
        internal int MaxBrowseContinuationPoints
        {
            get => m_continuationPoints.MaxBrowse;
            set => m_continuationPoints.MaxBrowse = value;
        }

        /// <summary>
        /// Validates the request.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="requestHeader"/> is <c>null</c>.</exception>
        /// <exception cref="ServiceResultException"></exception>
        internal void ValidateRequest(RequestHeader requestHeader, SecureChannelContext secureChannelContext, RequestType requestType)
        {
            if (requestHeader == null)
            {
                throw new ArgumentNullException(nameof(requestHeader));
            }

            // Runs for every request, so it takes neither the session lock nor the
            // diagnostics lock. The channel id and the activated flag are published with
            // volatile writes by Activate, the closing flag is entered once, the contact
            // refresh is a compare-and-swap and the counters are interlocked increments.
            if (secureChannelContext == null || !IsSecureChannelValid(secureChannelContext.SecureChannelId))
            {
                UpdateDiagnosticCounters(requestType, true, true);

                if (requestType == RequestType.CloseSession)
                {
                    throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
                }

                throw new ServiceResultException(StatusCodes.BadSecureChannelIdInvalid);
            }

            // verify that session has been activated.
            if (!Activated && requestType != RequestType.CloseSession)
            {
                UpdateDiagnosticCounters(requestType, true, true);
                throw new ServiceResultException(StatusCodes.BadSessionNotActivated);
            }

            // OPC 10000-4 5.7.2.1: a Session that is being closed, or whose timeout has
            // elapsed, is terminated and serves no further requests. The expiry check and
            // the contact refresh are one compare-and-swap, and an observed expiry is
            // recorded in the contact time, so a request cannot revive a Session that the
            // session monitor has already seen expire. CloseSession on an expired Session
            // that is not closing yet is still the client's close, so the requested
            // DeleteSubscriptions is honoured.
            if (IsClosing || (!TryRefreshLastContact() && requestType != RequestType.CloseSession))
            {
                UpdateDiagnosticCounters(requestType, true, false);
                throw new ServiceResultException(StatusCodes.BadSessionClosed);
            }

            // OPC 10000-4 7.40.6: the credentials of an identity token with an
            // expiration are invalid once it has expired. The Session stays open, and
            // requests fail until the Client activates it with a new token. Identities
            // without an expiration skip the clock read.
            // A Publish request that parks re-checks before it delivers notifications
            // (SubscriptionManager.PublishAsync).
            if (requestType != RequestType.CloseSession && HaveCredentialsExpired())
            {
                UpdateDiagnosticCounters(requestType, true, false);
                throw new ServiceResultException(
                    StatusCodes.BadIdentityTokenInvalid,
                    "The user identity token has expired. Activate the session with a new token.");
            }

            // request accepted.
            UpdateDiagnosticCounters(requestType, false, false);
        }

        /// <summary>
        /// Validates requested diagnostic flags against the session's server-authorized roles.
        /// </summary>
        /// <param name="requestHeader">The request header whose diagnostic flags must be validated.</param>
        /// <exception cref="ArgumentNullException">The request header is null.</exception>
        internal void ValidateDiagnosticInfo(RequestHeader requestHeader)
        {
            if (requestHeader is null)
            {
                throw new ArgumentNullException(nameof(requestHeader));
            }
            requestHeader.ReturnDiagnostics &= ~(uint)DiagnosticsMasks.UserPermissionAdditionalInfo;
            const uint additionalInfoDiagnosticsMask = (uint)(
                DiagnosticsMasks.ServiceAdditionalInfo | DiagnosticsMasks.OperationAdditionalInfo);
            if ((requestHeader.ReturnDiagnostics & additionalInfoDiagnosticsMask) != 0)
            {
                ArrayOf<NodeId> currentRoleIds = EffectiveIdentity?.GrantedRoleIds ?? default;
                if (currentRoleIds.Contains(ObjectIds.WellKnownRole_SecurityAdmin) ||
                    currentRoleIds.Contains(ObjectIds.WellKnownRole_ConfigureAdmin))
                {
                    requestHeader.ReturnDiagnostics
                        |= (uint)DiagnosticsMasks.UserPermissionAdditionalInfo;
                }
            }
        }

        /// <summary>
        /// Checks if the secure channel is currently valid.
        /// </summary>
        /// <remarks>
        /// Checked for every request; the channel id is written under the session lock
        /// and published with a volatile write, so it is read without the lock.
        /// </remarks>
        internal bool IsSecureChannelValid(string secureChannelId)
        {
            return SecureChannelId == secureChannelId;
        }

        /// <summary>
        /// Returns the preferences in the LocaleIds of a client.
        /// </summary>
        /// <remarks>
        /// A null LocaleId is legal on the wire (Part 3 8.4, "unknown") but
        /// carries no preference, and translation helpers do not expect it.
        /// Only the first kMaxPreferredLocales entries are kept: every translated
        /// text scans the list, so its length must not be chosen by the client.
        /// </remarks>
        internal static string[] GetPreferredLocales(ArrayOf<string?> localeIds)
        {
            var preferred = new List<string>(Math.Min(localeIds.Count, kMaxPreferredLocales));
            for (int ii = 0; ii < localeIds.Count && preferred.Count < kMaxPreferredLocales; ii++)
            {
                if (localeIds[ii] is { } id)
                {
                    preferred.Add(id);
                }
            }
            return [.. preferred];
        }

        /// <summary>
        /// Updates the requested locale ids.
        /// </summary>
        /// <returns>true if the new locale ids are different from the old locale ids.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="localeIds"/> is <c>null</c>.</exception>
        internal bool UpdateLocaleIds(ArrayOf<string> localeIds)
        {
            lock (m_lock)
            {
                string[] ids = GetPreferredLocales(localeIds!);

                // The diagnostics report the LocaleIds as specified by the client,
                // null entries included (Part 5 12.11); only the preference list is filtered.
                lock (m_diagnosticsLock)
                {
                    SessionDiagnostics.LocaleIds = [.. localeIds];
                }

                if (!Utils.IsEqual(ids, PreferredLocales))
                {
                    PreferredLocales = ids;
                    return true;
                }

                return false;
            }
        }

        /// <summary>
        /// Validates the application signature and user identity token before activation.
        /// </summary>
        /// <param name="context">The operation context for the activation request.</param>
        /// <param name="clientSignature">The client application signature.</param>
        /// <param name="userIdentityToken">The encoded user identity token.</param>
        /// <param name="userTokenSignature">The user token signature.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The validated identity token handler and matching user token policy.</returns>
        internal async ValueTask<(
            IUserIdentityTokenHandler IdentityToken,
            UserTokenPolicy? UserTokenPolicy)> ValidateBeforeActivateAsync(
                OperationContext context,
                SignatureData clientSignature,
                ExtensionObject userIdentityToken,
                SignatureData userTokenSignature,
                CancellationToken cancellationToken)
        {
            Nonce? stale = null;
            try
            {
                lock (m_lock)
                {
                    // a previous activation attempt that failed before Activate must not
                    // make this one retire a key it did not use.
                    m_consumedUserTokenNonce = null;
                    stale = TakePreparedUserTokenNonce();
                    ValidateChannelBeforeActivate(context, clientSignature);
                }
            }
            finally
            {
                // detached above, so it is disposed even when the channel check throws.
                stale?.Dispose();
            }

            (IUserIdentityTokenHandler identityToken, UserTokenPolicy? userTokenPolicy) =
                await ValidateUserIdentityTokenAsync(
                    context,
                    userIdentityToken,
                    userTokenSignature,
                    cancellationToken).ConfigureAwait(false);

            // The identity token used the EphemeralKey: create its replacement now,
            // before the activation commits, so the activation that retires the used
            // key can install the new one in the same step (OPC 10000-6 6.8.2). A
            // failure here fails the activation while the used key is still valid.
            Nonce? superseded = null;
            try
            {
                lock (m_lock)
                {
                    if (m_consumedUserTokenNonce != null &&
                        ReferenceEquals(m_consumedUserTokenNonce, m_userTokenNonce) &&
                        m_userTokenSecurityPolicyUri != null &&
                        !m_userTokenNonceStopped)
                    {
                        superseded = TakePreparedUserTokenNonce();
                        m_preparedEphemeralKey = CreateEphemeralKey(
                            m_userTokenSecurityPolicyUri,
                            out Nonce prepared);
                        m_preparedUserTokenNonce = prepared;
                    }
                }
            }
            finally
            {
                superseded?.Dispose();
            }

            TraceState("VALIDATED");
            return (identityToken, userTokenPolicy);
        }

        private void ValidateChannelBeforeActivate(
            OperationContext context,
            SignatureData clientSignature)
        {
            // verify that a secure channel was specified.
            if (context.ChannelContext == null)
            {
                throw new ServiceResultException(StatusCodes.BadSecureChannelIdInvalid);
            }

            // verify that the same security policy has been used.
            EndpointDescription? endpoint = context.ChannelContext.EndpointDescription;

            if (endpoint!.SecurityPolicyUri != EndpointDescription.SecurityPolicyUri ||
                endpoint.SecurityMode != EndpointDescription.SecurityMode)
            {
                throw new ServiceResultException(StatusCodes.BadSecurityPolicyRejected);
            }

            // verify the client signature.
            if (EndpointDescription.SecurityPolicyUri != SecurityPolicies.None &&
                (ClientCertificate == null ||
                    clientSignature == null ||
                    clientSignature.Signature.IsEmpty))
            {
                throw new ServiceResultException(
                    StatusCodes.BadApplicationSignatureInvalid);
            }

            if (ClientCertificate != null)
            {
                SecurityPolicyInfo securityPolicy = m_securityPolicies.GetInfo(
                    EndpointDescription.SecurityPolicyUri!)!;

                byte[] clientNonceData = ClientNonce.ToArray();

                byte[] dataToSign = securityPolicy.GetClientSignatureData(
                    context.ChannelContext.ChannelThumbprint.ToArrayOrNull(),
                    m_serverNonce.Data,
                    m_serverCertificate.RawData,
                    context.ChannelContext.ServerChannelCertificate.ToArrayOrNull(),
                    context.ChannelContext.ClientChannelCertificate.ToArrayOrNull(),
                    clientNonceData);

                if (!VerifyClientSignature(clientSignature!, dataToSign) &&
                    !VerifyClientSignatureOverServerCertificateChain(
                        context.ChannelContext,
                        securityPolicy,
                        clientSignature!,
                        clientNonceData) &&
                    !VerifyClientSignatureOverOriginalServerCertificate(
                        context.ChannelContext,
                        securityPolicy,
                        clientSignature!,
                        clientNonceData))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadApplicationSignatureInvalid);
                }
            }

            if (!Activated && SecureChannelId != context.ChannelContext.SecureChannelId)
            {
                throw new ServiceResultException(StatusCodes.BadSecureChannelIdInvalid);
            }
        }

        /// <summary>
        /// Verifies the client signature over the complete server certificate chain of
        /// the endpoint, for a client that signed the chain rather than the leaf.
        /// </summary>
        private bool VerifyClientSignatureOverServerCertificateChain(
            SecureChannelContext channelContext,
            SecurityPolicyInfo securityPolicy,
            SignatureData clientSignature,
            byte[] clientNonceData)
        {
            using CertificateCollection serverCertificateChain =
                Utils.ParseCertificateChainBlob(
                    EndpointDescription.ServerCertificate,
                    m_server.Telemetry);
            if (serverCertificateChain.Count <= 1)
            {
                return false;
            }

            var serverCertificateChainList = new List<byte>();
            for (int i = 0; i < serverCertificateChain.Count; i++)
            {
                serverCertificateChainList.AddRange(serverCertificateChain[i].RawData);
            }

            byte[] dataToSign = securityPolicy.GetClientSignatureData(
                channelContext.ChannelThumbprint.ToArrayOrNull(),
                m_serverNonce.Data,
                [.. serverCertificateChainList],
                channelContext.ServerChannelCertificate.ToArrayOrNull(),
                channelContext.ClientChannelCertificate.ToArrayOrNull(),
                clientNonceData);
            return VerifyClientSignature(clientSignature, dataToSign);
        }

        /// <summary>
        /// Verifies the client signature over the certificate of the server that created a
        /// session restored on this replica: replicas of a non-transparent redundant server
        /// set have their own ApplicationUri and certificate (OPC 10000-4 6.6.2.4.1).
        /// </summary>
        private bool VerifyClientSignatureOverOriginalServerCertificate(
            SecureChannelContext channelContext,
            SecurityPolicyInfo securityPolicy,
            SignatureData clientSignature,
            byte[] clientNonceData)
        {
            ByteString original = OriginalServerCertificate;
            if (original.IsEmpty || original == m_serverCertificate.RawData.ToByteString())
            {
                return false;
            }

            // The original server may have returned its complete chain; a client signs
            // either that blob or the leaf certificate.
            if (VerifyClientSignatureOverServerCertificate(
                    channelContext, securityPolicy, clientSignature, clientNonceData, original.ToArray()))
            {
                return true;
            }

            using CertificateCollection chain = Utils.ParseCertificateChainBlob(original, m_server.Telemetry);
            return chain.Count > 1 &&
                VerifyClientSignatureOverServerCertificate(
                    channelContext, securityPolicy, clientSignature, clientNonceData, chain[0].RawData);
        }

        private bool VerifyClientSignatureOverServerCertificate(
            SecureChannelContext channelContext,
            SecurityPolicyInfo securityPolicy,
            SignatureData clientSignature,
            byte[] clientNonceData,
            byte[] serverCertificate)
        {
            byte[] dataToSign = securityPolicy.GetClientSignatureData(
                channelContext.ChannelThumbprint.ToArrayOrNull(),
                m_serverNonce.Data,
                serverCertificate,
                channelContext.ServerChannelCertificate.ToArrayOrNull(),
                channelContext.ClientChannelCertificate.ToArrayOrNull(),
                clientNonceData);
            return VerifyClientSignature(clientSignature, dataToSign);
        }

        /// <summary>
        /// Verifies the client signature against the client certificate.
        /// </summary>
        /// <remarks>
        /// The shared signature check reports an unexpected SignatureData algorithm as
        /// the channel-level Bad_SecurityChecksFailed; for ActivateSession that is a
        /// missing or invalid client signature, Bad_ApplicationSignatureInvalid
        /// (Part 4 5.7.3.3).
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        private bool VerifyClientSignature(SignatureData clientSignature, byte[] dataToSign)
        {
            try
            {
                return m_securityPolicies.VerifySignatureData(
                    clientSignature,
                    EndpointDescription.SecurityPolicyUri!,
                    ClientCertificate!,
                    dataToSign);
            }
            catch (ServiceResultException e)
                when (e.StatusCode == StatusCodes.BadSecurityChecksFailed)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadApplicationSignatureInvalid,
                    e,
                    "The client signature uses an unexpected algorithm.");
            }
        }

        /// <summary>
        /// Activates the session and binds it to the current secure channel.
        /// </summary>
        internal bool Activate(
            OperationContext context,
            IUserIdentityTokenHandler identityToken,
            IUserIdentity identity,
            IUserIdentity effectiveIdentity,
            ArrayOf<string> localeIds,
            Nonce serverNonce)
        {
            using (EnterIdentityCommit())
            {
                return ActivateCore(context, identityToken, identity, effectiveIdentity, localeIds, serverNonce, null);
            }
        }

        /// <summary>
        /// Commits activation without clearing invalidation that occurred during role resolution.
        /// </summary>
        internal bool ActivateWithRoleGeneration(
            OperationContext context,
            IUserIdentityTokenHandler identityToken,
            IUserIdentity identity,
            IUserIdentity effectiveIdentity,
            ArrayOf<string> localeIds,
            Nonce serverNonce,
            long expectedIdentityGeneration)
        {
            using (EnterIdentityCommit())
            {
                return ActivateCore(context, identityToken, identity, effectiveIdentity, localeIds, serverNonce,
                    expectedIdentityGeneration);
            }
        }

        /// <summary>
        /// Commits activation while notification publication cannot observe an intermediate identity.
        /// </summary>
        private bool ActivateCore(
            OperationContext context,
            IUserIdentityTokenHandler identityToken,
            IUserIdentity identity,
            IUserIdentity effectiveIdentity,
            ArrayOf<string> localeIds,
            Nonce serverNonce,
            long? expectedIdentityGeneration)
        {
            Nonce? retiredUserTokenNonce = null;
            Nonce? unusedUserTokenNonce = null;
            bool changed = false;
            lock (m_lock)
            {
                bool rolesChanged = expectedIdentityGeneration.HasValue &&
                    expectedIdentityGeneration.Value != m_identityGeneration;
                // update user identity.
                if (identityToken != null &&
                    UpdateUserIdentity(identityToken, identity, effectiveIdentity))
                {
                    changed = true;
                }
                if (rolesChanged)
                {
                    m_identityGeneration++;
                    PublishIdentityStateLocked();
                    Volatile.Write(ref m_notificationAuthorization, null);
                }

                // update local ids. Part 4 §5.7.3.2: a null or empty list keeps
                // the LocaleIds the Session already has; the first activation
                // always initializes them.
                if ((!localeIds.IsEmpty || PreferredLocales == null) &&
                    UpdateLocaleIds(localeIds))
                {
                    changed = true;
                }

                if (!Activated)
                {
                    // toggle the activated flag.
                    Activated = true;

                    TraceState("FIRST ACTIVATION");
                }
                else
                {
                    // bind to the new secure channel. Activate is invoked from the
                    // session activation pipeline, which always supplies a channel context.
                    SecureChannelId = context.ChannelContext!.SecureChannelId;

                    TraceState("RE-ACTIVATION");
                }

                if (context.ChannelContext?.EndpointDescription is EndpointDescription boundEndpoint)
                {
                    Volatile.Write(ref m_boundEndpointDescription, boundEndpoint);
                }

                // update server nonce.
                m_serverNonce = serverNonce;

                // once ActivateSession succeeds the EphemeralKey that decrypted the
                // identity token shall not be accepted again (OPC 10000-6 6.8.2).
                // It is replaced here, inside the activation, by the key prepared
                // during validation, so the used key is never accepted again and the
                // session is never left without a key the response can hand out.
                // A key the identity token did not use is retained.
                if (m_consumedUserTokenNonce != null &&
                    ReferenceEquals(m_consumedUserTokenNonce, m_userTokenNonce))
                {
                    EphemeralKeyType? replacementKey = m_preparedEphemeralKey;
                    Nonce? replacement = TakePreparedUserTokenNonce();
                    retiredUserTokenNonce = ReplaceUserTokenNonce(replacement);
                    m_unsentEphemeralKey = replacement != null ? replacementKey : null;
                }
                unusedUserTokenNonce = TakePreparedUserTokenNonce();
                m_consumedUserTokenNonce = null;

                // update the contact time; an expiry already observed stays expired, and
                // then the diagnostic contact time is not advanced either. Stamped even when
                // the tick count did not advance, so the activation itself is recorded.
                if (TryRefreshLastContact())
                {
                    WriteContactUtcTicks(m_timeProvider.GetUtcNow().UtcDateTime.Ticks);
                }
            }
            retiredUserTokenNonce?.Dispose();
            unusedUserTokenNonce?.Dispose();

            // indicate whether the user context has changed.
            return changed;
        }

        /// <summary>
        /// Closes a session and removes itself from the address space.
        /// </summary>
        internal async ValueTask CloseAsync(CancellationToken cancellationToken = default)
        {
            TraceState("CLOSED");

            await m_server.Diagnostics
                .DeleteSessionDiagnosticsAsync(m_server.DefaultSystemContext, Id, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public ISessionContinuationPoints ContinuationPoints =>
            Volatile.Read(ref m_continuationPointsView) ?? m_continuationPoints;

        /// <summary>
        /// Exposes a wrapper of the built-in continuation point store as <see cref="ContinuationPoints"/>.
        /// </summary>
        /// <param name="wrapper">
        /// The built-in store, or a wrapper whose <see cref="IDelegatingSessionContinuationPoints"/> chain
        /// leads to it.
        /// </param>
        /// <exception cref="ArgumentException">The wrapper does not lead to the built-in store.</exception>
        internal void UseContinuationPoints(ISessionContinuationPoints wrapper)
        {
            if (!ReferenceEquals(SessionContinuationPoints.Resolve(wrapper), m_continuationPoints))
            {
                throw new ArgumentException(
                    "A continuation point store must be the session's own store or an " +
                    "IDelegatingSessionContinuationPoints that leads to it.",
                    nameof(wrapper));
            }
            Volatile.Write(
                ref m_continuationPointsView,
                ReferenceEquals(wrapper, m_continuationPoints) ? null : wrapper);
        }

        /// <summary>
        /// The built-in continuation point store of the session, which the server pins
        /// history continuation points and resumed reads in (OPC 10000-4 7.9).
        /// </summary>
        internal SessionContinuationPoints HistoryContinuationPoints => m_continuationPoints;

        /// <summary>
        /// Loads mirrored continuation point envelopes for a session restored on a backup replica.
        /// </summary>
        /// <param name="ownerSessionId">The original owner session id from the active replica.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        public ValueTask LoadMirroredContinuationPointsAsync(
            NodeId ownerSessionId,
            CancellationToken cancellationToken = default)
        {
            return m_continuationPoints.LoadMirroredAsync(ownerSessionId, cancellationToken);
        }

        /// <summary>
        /// Dumps the current state of the session queue.
        /// </summary>
        internal void TraceState(string context)
        {
            if (!m_eventLogger.IsEventLogEnabled())
            {
                return;
            }

            string sessionId = Id.ToString();

            m_eventLogger.CompatibilitySessionState(
                context,
                sessionId,
                SessionName,
                SecureChannelId,
                Identity?.DisplayName ?? "(none)");
        }

        /// <summary>
        /// Returns a copy of the current diagnostics.
        /// </summary>
        /// <remarks>
        /// <c>copy: true</c> is what makes it a copy: the default overload wraps the live
        /// structure without copying it, so the caller would read the fields after the lock
        /// was released and see them change under it.
        /// </remarks>
        private ServiceResult OnUpdateDiagnostics(
            ISystemContext context,
            NodeState node,
            ref Variant value)
        {
            lock (m_diagnosticsLock)
            {
                FoldPendingDiagnosticsLocked();
                value = Variant.FromStructure(SessionDiagnostics, copy: true);
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Returns a copy of the current security diagnostics.
        /// </summary>
        /// <remarks>
        /// See <see cref="OnUpdateDiagnostics"/> for why the copy is not optional.
        /// </remarks>
        private ServiceResult OnUpdateSecurityDiagnostics(
            ISystemContext context,
            NodeState node,
            ref Variant value)
        {
            lock (m_diagnosticsLock)
            {
                value = Variant.FromStructure(m_securityDiagnostics, copy: true);
            }

            return ServiceResult.Good;
        }

        /// <summary>
        /// Resolves the endpoint's user-token policy and verifies the identity token
        /// while retaining its decryption nonce.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async ValueTask<(
            IUserIdentityTokenHandler IdentityToken,
            UserTokenPolicy? UserTokenPolicy)> ValidateUserIdentityTokenAsync(
                OperationContext context,
                ExtensionObject identityToken,
                SignatureData userTokenSignature,
                CancellationToken cancellationToken)
        {
            UserTokenPolicy? policy = null;

            // check for anonymous (same as empty) token.
            AnonymousIdentityToken? anonymousToken = null;
            if (identityToken.IsNull ||
                identityToken.TryGetValue(out anonymousToken))
            {
                // check if an anonymous login is permitted.
                // Part 4 7.14: the endpoint accepts only the listed token types, so an
                // empty list accepts none, anonymous included.
                bool found = false;

                for (int ii = 0; ii < EndpointDescription.UserIdentityTokens.Count; ii++)
                {
                    if (EndpointDescription.UserIdentityTokens[ii]
                        .TokenType == UserTokenType.Anonymous)
                    {
                        found = true;
                        policy = EndpointDescription.UserIdentityTokens[ii];
                        break;
                    }
                }

                if (!found)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadIdentityTokenRejected,
                        "Anonymous user token policy not supported.");
                }

                // a token that names its policy must conform to that policy
                // (Part 4 7.40.3); only an omitted token or PolicyId falls back
                // to the first anonymous policy of the endpoint.
                if (!string.IsNullOrEmpty(anonymousToken?.PolicyId))
                {
                    policy = null;
                    for (int ii = 0; ii < EndpointDescription.UserIdentityTokens.Count; ii++)
                    {
                        UserTokenPolicy candidate = EndpointDescription.UserIdentityTokens[ii];
                        if (candidate.TokenType == UserTokenType.Anonymous &&
                            string.Equals(
                                candidate.PolicyId,
                                anonymousToken!.PolicyId,
                                StringComparison.Ordinal))
                        {
                            policy = candidate;
                            break;
                        }
                    }

                    if (policy == null)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadIdentityTokenInvalid,
                            "The anonymous identity token does not match an anonymous user token policy.");
                    }
                }

                return (AnonymousIdentityTokenHandler.Create(policy!), policy);
            }

            IUserIdentityTokenHandler token;
            // check for unrecognized token. A token that cannot be decoded or names an
            // unknown policy is Bad_IdentityTokenInvalid (Part 4 5.7.3.3), the same
            // result the regular path below returns.
            if (identityToken.TryGetValue(out UserIdentityToken? decodedToken))
            {
                token = decodedToken.AsTokenHandler(m_securityPolicies);
            }
            else
            {
                // handle the use case when the UserIdentityToken is binary encoded over xml message encoding
                if (identityToken.Encoding != ExtensionObjectEncoding.Binary ||
                    !identityToken.TryGetAsBinary(out ByteString _))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadIdentityTokenInvalid,
                        "Invalid user identity token provided.");
                }
                if (BaseVariableState.DecodeExtensionObject(
                        null!,
                        typeof(UserIdentityToken),
                        identityToken,
                        false)
                    is not UserIdentityToken newToken)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadIdentityTokenInvalid,
                        "Invalid user identity token provided.");
                }

                policy = EndpointDescription.FindUserTokenPolicy(
                    newToken.PolicyId!,
                    EndpointDescription.SecurityPolicyUri!) ??
                    throw ServiceResultException.Create(
                        StatusCodes.BadIdentityTokenInvalid,
                        "User token policy not supported.",
                        "Opc.Ua.Server.Session.ValidateUserIdentityTokenAsync");

                UserIdentityToken? userToken;
                switch (policy.TokenType)
                {
                    case UserTokenType.Anonymous:
                        userToken = (AnonymousIdentityToken)BaseVariableState.DecodeExtensionObject(
                            null!,
                            typeof(AnonymousIdentityToken),
                            identityToken,
                            true)!;
                        break;
                    case UserTokenType.UserName:
                        userToken = (UserNameIdentityToken)BaseVariableState.DecodeExtensionObject(
                            null!,
                            typeof(UserNameIdentityToken),
                            identityToken,
                            true)!;
                        break;
                    case UserTokenType.Certificate:
                        userToken = (X509IdentityToken)BaseVariableState.DecodeExtensionObject(
                            null!,
                            typeof(X509IdentityToken),
                            identityToken,
                            true)!;
                        break;
                    case UserTokenType.IssuedToken:
                        userToken = (IssuedIdentityToken)BaseVariableState.DecodeExtensionObject(
                            null!,
                            typeof(IssuedIdentityToken),
                            identityToken,
                            true)!;
                        break;
                    default:
                        throw ServiceResultException.Create(
                            StatusCodes.BadIdentityTokenInvalid,
                            "Invalid user identity token provided.");
                }

                token = userToken.AsTokenHandler(m_securityPolicies)!;
            }

            // find the user token policy.
            policy = EndpointDescription.FindUserTokenPolicy(
                token.Token.PolicyId!,
                EndpointDescription.SecurityPolicyUri!) ??
                throw ServiceResultException.Create(
                    StatusCodes.BadIdentityTokenInvalid,
                    "User token policy not supported.");

            if (policy.TokenType != token.TokenType)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadIdentityTokenInvalid,
                    "The identity token type does not match its user token policy.");
            }

            token.UpdatePolicy(policy);

            // Part 4 §7.40.4 Table 189: a clear-text secret over a Sign channel is
            // an invalid configuration, even when a custom server publishes it.
            if (ServerBase.IsCleartextTokenPolicyOnSignChannel(
                EndpointDescription.SecurityMode, policy))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadIdentityTokenRejected,
                    "A {0} token with SecurityPolicy None is not accepted on a Sign channel.",
                    policy.TokenType);
            }

            // determine the security policy uri.
            string? securityPolicyUri = policy.SecurityPolicyUri;

            if (string.IsNullOrEmpty(securityPolicyUri))
            {
                securityPolicyUri = EndpointDescription.SecurityPolicyUri;
            }

            if (ServerBase.RequireEncryption(EndpointDescription))
            {
                // decrypt the token.
                m_serverCertificate ??= Certificate.FromRawData(
                    EndpointDescription.ServerCertificate) ??
                    throw ServiceResultException.ConfigurationError(
                        "ApplicationCertificate cannot be found.");

                Nonce? userTokenNonce = AcquireUserTokenNonce();
                try
                {
                    await token.DecryptAsync(
                        m_serverCertificate,
                        m_serverNonce,
                        securityPolicyUri!,
                        m_server.MessageContext,
                        userTokenNonce,
                        ClientCertificate,
                        m_clientIssuerCertificates,
                        // a signing certificate the client embeds in an
                        // EncryptedSecret is validated before it is used
                        // (OPC 10000-6 6.8.3); without a validator it must be
                        // the client certificate.
                        (m_server as ICertificateValidatorProvider)?.CertificateValidator,
                        cancellationToken).ConfigureAwait(false);

                    // Only a token that was decrypted with the EphemeralKey used it;
                    // an Anonymous or X509 token, or a token under a policy without
                    // an ephemeral key, leaves it valid (OPC 10000-6 6.8.2).
                    if (userTokenNonce != null && UsesEphemeralKey(token, securityPolicyUri))
                    {
                        lock (m_lock)
                        {
                            if (string.Equals(
                                    securityPolicyUri,
                                    m_userTokenSecurityPolicyUri,
                                    StringComparison.Ordinal))
                            {
                                m_consumedUserTokenNonce = userTokenNonce;
                            }
                        }
                    }
                }
                catch (Exception e)
                    when (e is not OperationCanceledException)
                {
                    // Every decryption, padding, layout, signature or nonce error must
                    // look the same to the client (OPC 10000-4 7.40.2.1). The cause is
                    // logged here only: attaching it as the inner result would let a
                    // client that asks for inner diagnostics tell the failures apart
                    // and use the server key as a decryption oracle.
                    m_server.Telemetry.CreateLogger<Session>()
                        .IdentityTokenDecryptionFailed(e, Id, securityPolicyUri);
                    throw ServiceResultException.Create(
                        StatusCodes.BadIdentityTokenInvalid,
                        "Could not decrypt identity token.");
                }
                finally
                {
                    ReleaseUserTokenNonce(userTokenNonce);
                }

                // verify the signature.
                if (securityPolicyUri != SecurityPolicies.None)
                {
                    SecurityPolicyInfo securityPolicy = m_securityPolicies.GetInfo(
                        securityPolicyUri!)!;

                    SecureChannelContext channelContext = context.ChannelContext!;
                    byte[] clientNonceData = ClientNonce.ToArray();

                    byte[] dataToSign = securityPolicy.GetUserTokenSignatureData(
                        channelContext.ChannelThumbprint.ToArrayOrNull(),
                        m_serverNonce.Data,
                        m_serverCertificate.RawData,
                        channelContext.ServerChannelCertificate.ToArrayOrNull(),
                        ClientCertificate?.RawData,
                        channelContext.ClientChannelCertificate.ToArrayOrNull(),
                        clientNonceData,
                        EndpointDescription.SecurityMode);

                    if (!await token.VerifyAsync(
                            dataToSign,
                            userTokenSignature,
                            securityPolicyUri!,
                            cancellationToken).ConfigureAwait(false))
                    {
                        // verify for certificate chain in endpoint.
                        // validate the signature with complete chain if the check with leaf certificate failed.
                        using CertificateCollection serverCertificateChain =
                            Utils.ParseCertificateChainBlob(
                                EndpointDescription.ServerCertificate,
                                m_server.Telemetry);
                        if (serverCertificateChain.Count > 1)
                        {
                            var serverCertificateChainList = new List<byte>();

                            for (int i = 0; i < serverCertificateChain.Count; i++)
                            {
                                serverCertificateChainList.AddRange(
                                    serverCertificateChain[i].RawData);
                            }

                            dataToSign = securityPolicy.GetUserTokenSignatureData(
                                channelContext.ChannelThumbprint.ToArrayOrNull(),
                                m_serverNonce.Data,
                                [.. serverCertificateChainList],
                                channelContext.ServerChannelCertificate.ToArrayOrNull(),
                                ClientCertificate?.RawData,
                                channelContext.ClientChannelCertificate.ToArrayOrNull(),
                                clientNonceData,
                                EndpointDescription.SecurityMode);

                            if (!await token.VerifyAsync(
                                    dataToSign,
                                    userTokenSignature,
                                    securityPolicyUri!,
                                    cancellationToken).ConfigureAwait(false))
                            {
                                throw new ServiceResultException(
                                    StatusCodes.BadUserSignatureInvalid,
                                    "Invalid user signature!");
                            }
                        }
                        else
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadUserSignatureInvalid,
                                "Invalid user signature!");
                        }
                    }
                }
            }

            return (token, policy);
        }

        /// <summary>
        /// Borrows the current user-token nonce so replacement cannot dispose it during token validation.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        private Nonce? AcquireUserTokenNonce()
        {
            lock (m_lock)
            {
                if (m_userTokenNonceStopped)
                {
                    throw new ObjectDisposedException(nameof(Session));
                }
                Nonce? nonce = m_userTokenNonce;
                if (nonce != null)
                {
                    m_userTokenNonceBorrows ??= [];
                    m_userTokenNonceBorrows.TryGetValue(nonce, out int borrowers);
                    m_userTokenNonceBorrows[nonce] = borrowers + 1;
                }
                return nonce;
            }
        }

        /// <summary>
        /// Releases a nonce borrow and disposes a retired nonce after its final borrower finishes.
        /// </summary>
        private void ReleaseUserTokenNonce(Nonce? nonce)
        {
            if (nonce == null)
            {
                return;
            }
            Nonce? retired = null;
            lock (m_lock)
            {
                int borrowers = m_userTokenNonceBorrows![nonce] - 1;
                if (borrowers == 0)
                {
                    m_userTokenNonceBorrows.Remove(nonce);
                    if (m_retiredUserTokenNonces?.Remove(nonce) == true)
                    {
                        retired = nonce;
                    }
                }
                else
                {
                    m_userTokenNonceBorrows[nonce] = borrowers;
                }
            }
            retired?.Dispose();
        }

        /// <summary>
        /// Replaces the user-token nonce, returning the old nonce for disposal unless borrowers still need it.
        /// </summary>
        private Nonce? ReplaceUserTokenNonce(Nonce? replacement)
        {
            Nonce? previous = m_userTokenNonce;
            m_userTokenNonce = replacement;
            // a key that was not handed out yet no longer belongs to the session.
            m_unsentEphemeralKey = null;
            if (previous != null && m_userTokenNonceBorrows?.ContainsKey(previous) == true)
            {
                m_retiredUserTokenNonces ??= [];
                m_retiredUserTokenNonces.Add(previous);
                return null;
            }
            return previous;
        }

        /// <summary>
        /// Clears the replacement key prepared for the activation being validated and
        /// returns its nonce for disposal. The prepared nonce is never borrowed.
        /// </summary>
        private Nonce? TakePreparedUserTokenNonce()
        {
            Nonce? prepared = m_preparedUserTokenNonce;
            m_preparedUserTokenNonce = null;
            m_preparedEphemeralKey = null;
            return prepared;
        }

        /// <summary>
        /// Whether decrypting the token used the session's EphemeralKey: only UserName
        /// and IssuedToken secrets are encrypted, and only a policy with an ephemeral
        /// key algorithm (ECC, RSA-DH) encrypts them with it (OPC 10000-6 6.8.2).
        /// </summary>
        private bool UsesEphemeralKey(IUserIdentityTokenHandler token, string? securityPolicyUri)
        {
            if (token.TokenType is not (UserTokenType.UserName or UserTokenType.IssuedToken) ||
                string.IsNullOrEmpty(securityPolicyUri))
            {
                return false;
            }
            SecurityPolicyInfo? securityPolicy = m_securityPolicies.GetInfo(securityPolicyUri!);
            return securityPolicy != null &&
                securityPolicy.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None;
        }

        /// <summary>
        /// The UTC ticks after which the credentials of the identity are invalid, or
        /// <see cref="long.MaxValue"/> when the identity has no expiration.
        /// </summary>
        /// <remarks>
        /// Role wrappers (<see cref="RoleBasedIdentity"/> and subclasses such as the GDS
        /// role identity) are unwrapped, so an expiration of the authenticated identity
        /// behind them is not lost. When several layers report one, the earliest applies.
        /// </remarks>
        internal static long GetCredentialsExpiryUtcTicks(IUserIdentity identity)
        {
            long earliest = long.MaxValue;
            IUserIdentity? current = identity;
            while (current != null)
            {
                if (current is IIdentityExpiration { ExpiresAt: DateTime expiresAt })
                {
                    long ticks = expiresAt.Kind == DateTimeKind.Local
                        ? expiresAt.ToUniversalTime().Ticks
                        : expiresAt.Ticks;
                    // DateTime.MaxValue means no practical expiration.
                    if (ticks < DateTime.MaxValue.Ticks && ticks < earliest)
                    {
                        earliest = ticks;
                    }
                }
                current = (current as RoleBasedIdentity)?.InnerIdentity;
            }
            return earliest;
        }

        /// <summary>
        /// Whether the credentials of the current identity have expired (OPC 10000-4
        /// 7.40.6). One volatile read when the identity has no expiration; otherwise
        /// one clock read and a comparison. Does not allocate.
        /// </summary>
        internal bool HaveCredentialsExpired()
        {
            long credentialsExpiryUtcTicks = Volatile.Read(ref m_credentialsExpiryUtcTicks);
            return credentialsExpiryUtcTicks != long.MaxValue &&
                m_timeProvider.GetUtcNow().UtcDateTime.Ticks > credentialsExpiryUtcTicks;
        }

        /// <summary>
        /// Updates the user identity.
        /// </summary>
        /// <returns>true if the new identity is different from the old identity.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="identityToken"/> is <c>null</c>.</exception>
        [MemberNotNull(nameof(EffectiveIdentity), nameof(IdentityToken))]
        private bool UpdateUserIdentity(
            IUserIdentityTokenHandler identityToken,
            IUserIdentity identity,
            IUserIdentity effectiveIdentity)
        {
            if (identityToken == null)
            {
                throw new ArgumentNullException(nameof(identityToken));
            }

            lock (m_lock)
            {
                bool changed = EffectiveIdentity == null && effectiveIdentity != null;

                if (EffectiveIdentity != null)
                {
                    changed = !EffectiveIdentity.Equals(effectiveIdentity);
                }

                UpdateNotificationAuthorization(identityToken, identity, effectiveIdentity!);

                // always save the new identity since it may have additional information that does not affect equality.
                IdentityToken = identityToken;
                Identity = identity;
                Volatile.Write(ref m_credentialsExpiryUtcTicks, GetCredentialsExpiryUtcTicks(identity));
                m_identityGeneration++;
                m_identityRefreshGeneration = m_identityGeneration;
                EffectiveIdentity = effectiveIdentity!;
                PublishIdentityStateLocked();

                // update diagnostics.
                lock (m_diagnosticsLock)
                {
                    string? clientUserId = ClientUserIdResolver.Resolve(
                        identityToken,
                        identity);
                    Volatile.Write(ref m_clientUserId, clientUserId);
                    ArrayOf<string> history = m_securityDiagnostics.ClientUserIdHistory;

                    // ClientUserIdOfSession names the user authenticated when the session
                    // was created (Part 5 12.12); later identity changes go to the history only.
                    if (history.Count == 0)
                    {
                        m_securityDiagnostics.ClientUserIdOfSession = clientUserId;
                    }
                    m_securityDiagnostics.AuthenticationMechanism = identity.TokenType.ToString();
                    if (history.Count == 0 ||
                        !string.Equals(
                            history[^1],
                            clientUserId,
                            StringComparison.Ordinal))
                    {
                        int retainedCount = Math.Min(history.Count, kMaxClientUserIdHistory - 1);
                        string[] updatedHistory = new string[retainedCount + 1];
                        if (retainedCount > 0)
                        {
                            history.Span[^retainedCount..].CopyTo(updatedHistory);
                        }
                        updatedHistory[retainedCount] = clientUserId!;
                        m_securityDiagnostics.ClientUserIdHistory = updatedHistory.ToArrayOf();
                    }
                }

                return changed;
            }
        }

        /// <summary>
        /// Invalidates every pending and retained notification atomically with an identity commit.
        /// Equivalent reactivation keeps the epoch, including retransmission sequence numbers.
        /// </summary>
        private void UpdateNotificationAuthorization(
            IUserIdentityTokenHandler identityToken,
            IUserIdentity identity,
            IUserIdentity effectiveIdentity)
        {
            if (identityToken == null)
            {
                return;
            }
            var authorization = new NotificationAuthorization(
                identityToken, identity, effectiveIdentity, ClientApplicationUri);
            if (m_notificationAuthorization == null ||
                !m_notificationAuthorization.IsEquivalentTo(authorization))
            {
                Volatile.Write(ref m_notificationAuthorization, authorization);
            }
        }

        /// <summary>
        /// Refreshes the last contact time unless the session timeout has already elapsed.
        /// </summary>
        /// <returns><c>false</c> when the session has expired.</returns>
        /// <remarks>
        /// Lock free. The expiry check and the refresh are one compare-and-swap on the
        /// contact time, and an expiry observed here or by <see cref="HasExpired"/> is
        /// recorded in it (<see cref="kExpiredFlag"/>), so a request that read the clock
        /// before the expiry was observed cannot refresh it afterwards. Requests within
        /// the same millisecond do not write: the contact time already says that.
        /// </remarks>
        private bool TryRefreshLastContact()
        {
            while (true)
            {
                long contact = ReadContactWord();
                if ((contact & kExpiredFlag) != 0)
                {
                    return false;
                }
                long now = m_timeProvider.GetTimestampMilliseconds();
                if (now - contact > ReadSessionTimeout())
                {
                    if (Interlocked.CompareExchange(
                            ref m_lastContactTickCount, contact | kExpiredFlag, contact) == contact)
                    {
                        return false;
                    }
                    continue;
                }
                if (now <= contact)
                {
                    return true;
                }
                if (Interlocked.CompareExchange(ref m_lastContactTickCount, now, contact) == contact)
                {
                    WriteContactUtcTicks(m_timeProvider.GetUtcNow().UtcDateTime.Ticks);
                    return true;
                }
            }
        }

        /// <summary>
        /// Reads the contact time word (tick count plus <see cref="kExpiredFlag"/>);
        /// atomic on 32-bit too.
        /// </summary>
        private long ReadContactWord()
        {
            return IntPtr.Size == 8
                ? Volatile.Read(ref m_lastContactTickCount)
                : Interlocked.Read(ref m_lastContactTickCount);
        }

        /// <summary>
        /// The session timeout in milliseconds, read without the diagnostics lock.
        /// </summary>
        /// <remarks>
        /// <see cref="SessionDiagnostics"/> may be changed under the diagnostics lock
        /// (<see cref="UpdateDiagnostics"/>), so the expiry checks do not read its
        /// ActualSessionTimeout directly: the value is republished as an atomic integer
        /// after every update.
        /// </remarks>
        private long ReadSessionTimeout()
        {
            return IntPtr.Size == 8
                ? Volatile.Read(ref m_sessionTimeoutMs)
                : Interlocked.Read(ref m_sessionTimeoutMs);
        }

        /// <summary>
        /// Republishes ActualSessionTimeout for <see cref="ReadSessionTimeout"/>; called
        /// under the diagnostics lock after the diagnostics were updated.
        /// </summary>
        private void PublishSessionTimeoutLocked()
        {
            long timeout = (long)SessionDiagnostics.ActualSessionTimeout;
            if (IntPtr.Size == 8)
            {
                Volatile.Write(ref m_sessionTimeoutMs, timeout);
            }
            else
            {
                Interlocked.Exchange(ref m_sessionTimeoutMs, timeout);
            }
        }

        /// <summary>
        /// Publishes the wall-clock time of the last contact; folded into
        /// <see cref="SessionDiagnostics"/> when the diagnostics are read.
        /// </summary>
        private void WriteContactUtcTicks(long ticks)
        {
            if (IntPtr.Size == 8)
            {
                Volatile.Write(ref m_lastContactUtcTicks, ticks);
            }
            else
            {
                Interlocked.Exchange(ref m_lastContactUtcTicks, ticks);
            }
        }

        /// <summary>
        /// Applies the request counts and contact time that requests recorded without the
        /// diagnostics lock to <see cref="SessionDiagnostics"/>. Called under the
        /// diagnostics lock before the diagnostics are read or updated.
        /// </summary>
        private void FoldPendingDiagnosticsLocked()
        {
            long utcTicks = IntPtr.Size == 8
                ? Volatile.Read(ref m_lastContactUtcTicks)
                : Interlocked.Read(ref m_lastContactUtcTicks);
            if (utcTicks != m_foldedContactUtcTicks)
            {
                m_foldedContactUtcTicks = utcTicks;
                SessionDiagnostics.ClientLastContactTime = new DateTime(utcTicks, DateTimeKind.Utc);
            }

            uint total = 0;
            uint errors = 0;
            uint unauthorized = 0;
            for (int ii = 0; ii < kRequestTypeCount; ii++)
            {
                // Each request is one packed delta, so a fold takes whole requests: an error
                // is never counted without its request, nor an unauthorized one without its error.
                if (Volatile.Read(ref m_pendingRequestCounts[ii]) == 0)
                {
                    continue;
                }
                ulong pending = unchecked((ulong)Interlocked.Exchange(ref m_pendingRequestCounts[ii], 0));
                uint requests = (uint)(pending & kTotalMask);
                uint failed = (uint)((pending >> kErrorShift) & kErrorMask);
                total += requests;
                errors += failed;
                unauthorized += (uint)(pending >> kUnauthorizedShift);
                ServiceCounterDataType? counter = GetServiceCounter((RequestType)ii);
                if (counter != null)
                {
                    counter.TotalCount += requests;
                    counter.ErrorCount += failed;
                }
            }
            SessionDiagnostics.TotalRequestCount.TotalCount += total;
            SessionDiagnostics.TotalRequestCount.ErrorCount += errors;
            SessionDiagnostics.UnauthorizedRequestCount += unauthorized;
        }

        /// <summary>
        /// Updates the diagnostic counters associated with the request.
        /// </summary>
        /// <remarks>
        /// Runs for every request, so the counts are interlocked increments of per-session
        /// slots instead of updates under the diagnostics lock; they are applied to
        /// <see cref="SessionDiagnostics"/> when it is read (<see cref="FoldPendingDiagnosticsLocked"/>).
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        private void UpdateDiagnosticCounters(
            RequestType requestType,
            bool error,
            bool authorizationError)
        {
            AddPendingRequestCounts(
                requestType,
                !error
                    ? 1L
                    : authorizationError
                        ? 1L + (1L << kErrorShift) + (1L << kUnauthorizedShift)
                        : 1L + (1L << kErrorShift));
        }

        /// <summary>
        /// Counts a request that passed <see cref="ValidateRequest"/> but that its service
        /// rejected. <see cref="ValidateRequest"/> counted the request already, so only its
        /// error is added to the service and total counters (OPC 10000-5 12.13), and to
        /// UnauthorizedRequestCount when the rejection denied access (OPC 10000-5 12.11).
        /// </summary>
        /// <param name="requestType">The type of the rejected request.</param>
        /// <param name="statusCode">The status code the service rejected the request with.</param>
        internal void UpdateRejectedRequestCounters(RequestType requestType, StatusCode statusCode)
        {
            bool authorizationError =
                statusCode == StatusCodes.BadUserAccessDenied ||
                statusCode == StatusCodes.BadIdentityTokenInvalid ||
                statusCode == StatusCodes.BadIdentityTokenRejected ||
                statusCode == StatusCodes.BadSecurityModeInsufficient;

            AddPendingRequestCounts(
                requestType,
                authorizationError
                    ? (1L << kErrorShift) + (1L << kUnauthorizedShift)
                    : 1L << kErrorShift);
        }

        /// <summary>
        /// Adds a packed request count delta to the pending slot of a request type.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void AddPendingRequestCounts(RequestType requestType, long delta)
        {
            int slot = (int)requestType;
            if ((uint)slot >= (uint)kRequestTypeCount)
            {
                throw ServiceResultException.Unexpected(
                    $"Unexpected RequestType {requestType}");
            }

            ulong pending = unchecked((ulong)Interlocked.Add(ref m_pendingRequestCounts[slot], delta));

            // Without a diagnostics reader nothing folds the slots; fold before a field can
            // carry into the next one. Every field has half its range left as headroom for
            // the requests that add concurrently until the fold has taken the slot.
            if ((pending & kTotalMask) >= kTotalFoldThreshold ||
                ((pending >> kErrorShift) & kErrorMask) >= kErrorFoldThreshold)
            {
                lock (m_diagnosticsLock)
                {
                    FoldPendingDiagnosticsLocked();
                }
            }

            // the services without a counter of their own only count in TotalRequestCount.
            if (requestType >= RequestType.Read)
            {
                m_server.SessionManager.RaiseSessionDiagnosticsChangedEvent(this);
            }
        }

        /// <summary>
        /// The per-service counter of a request type, or <c>null</c> for the services that
        /// only count in TotalRequestCount.
        /// </summary>
        private ServiceCounterDataType? GetServiceCounter(RequestType requestType)
        {
            return requestType switch
            {
                RequestType.Read => SessionDiagnostics.ReadCount,
                RequestType.HistoryRead => SessionDiagnostics.HistoryReadCount,
                RequestType.Write => SessionDiagnostics.WriteCount,
                RequestType.HistoryUpdate => SessionDiagnostics.HistoryUpdateCount,
                RequestType.Call => SessionDiagnostics.CallCount,
                RequestType.CreateMonitoredItems => SessionDiagnostics.CreateMonitoredItemsCount,
                RequestType.ModifyMonitoredItems => SessionDiagnostics.ModifyMonitoredItemsCount,
                RequestType.SetMonitoringMode => SessionDiagnostics.SetMonitoringModeCount,
                RequestType.SetTriggering => SessionDiagnostics.SetTriggeringCount,
                RequestType.DeleteMonitoredItems => SessionDiagnostics.DeleteMonitoredItemsCount,
                RequestType.CreateSubscription => SessionDiagnostics.CreateSubscriptionCount,
                RequestType.ModifySubscription => SessionDiagnostics.ModifySubscriptionCount,
                RequestType.SetPublishingMode => SessionDiagnostics.SetPublishingModeCount,
                RequestType.Publish => SessionDiagnostics.PublishCount,
                RequestType.Republish => SessionDiagnostics.RepublishCount,
                RequestType.TransferSubscriptions => SessionDiagnostics.TransferSubscriptionsCount,
                RequestType.DeleteSubscriptions => SessionDiagnostics.DeleteSubscriptionsCount,
                RequestType.AddNodes => SessionDiagnostics.AddNodesCount,
                RequestType.AddReferences => SessionDiagnostics.AddReferencesCount,
                RequestType.DeleteNodes => SessionDiagnostics.DeleteNodesCount,
                RequestType.DeleteReferences => SessionDiagnostics.DeleteReferencesCount,
                RequestType.Browse => SessionDiagnostics.BrowseCount,
                RequestType.BrowseNext => SessionDiagnostics.BrowseNextCount,
                RequestType.TranslateBrowsePathsToNodeIds => SessionDiagnostics.TranslateBrowsePathsToNodeIdsCount,
                RequestType.QueryFirst => SessionDiagnostics.QueryFirstCount,
                RequestType.QueryNext => SessionDiagnostics.QueryNextCount,
                RequestType.RegisterNodes => SessionDiagnostics.RegisterNodesCount,
                RequestType.UnregisterNodes => SessionDiagnostics.UnregisterNodesCount,
                _ => null
            };
        }

        private readonly Lock m_lock = new();

        /// <summary>
        /// Excludes notification delivery (shared) during identity commits (exclusive) before
        /// entering the session state. Recursion is allowed because the mutex it replaced was
        /// reentrant. It is never disposed: a subscription may still deliver after the session
        /// was disposed, and the gate only allocates wait handles while it is contended.
        /// </summary>
        [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
            Justification = "Subscriptions may still enter the gate after the session was disposed.")]
        private readonly ReaderWriterLockSlim m_notificationAuthorizationLock =
            new(LockRecursionPolicy.SupportsRecursion);

        /// <summary>The current notification epoch; null while effective grants require refresh.</summary>
        private NotificationAuthorization? m_notificationAuthorization;

        /// <summary>
        /// Guards the session and security diagnostics, and the last-contact tick count that
        /// is updated alongside them. Never exposed: callers reach the diagnostics through
        /// <see cref="UpdateDiagnostics"/> and <see cref="ReadDiagnostics{TResult}"/>.
        /// </summary>
        private readonly Lock m_diagnosticsLock = new();
        private const int kMaxClientUserIdHistory = 100;

        /// <summary>
        /// The number of LocaleIds of ActivateSession that take part in translation.
        /// </summary>
        internal const int kMaxPreferredLocales = 64;
        private int m_closing;
        private readonly ILogger m_eventLogger;
        private readonly IServerInternal m_server;
        private readonly NodeId m_authenticationToken;
        private readonly TimeProvider m_timeProvider;
        private readonly ISecurityPolicyRegistry m_securityPolicies;

        /// <summary>The most recently accepted channel endpoint, published with activation's channel binding.</summary>
        private EndpointDescription? m_boundEndpointDescription;
        private Certificate m_serverCertificate;
        private Nonce m_serverNonce;
        private string? m_userTokenSecurityPolicyUri;
        private Nonce? m_userTokenNonce;

        /// <summary>
        /// The user-token nonce that decrypted the identity token of the activation
        /// being validated; <see cref="Activate"/> retires it when it commits.
        /// Only compared by reference and not owned (the borrow tracking disposes
        /// the nonce), hence typed as object.
        /// </summary>
        private object? m_consumedUserTokenNonce;

        /// <summary>
        /// The replacement for <see cref="m_consumedUserTokenNonce"/>, created while the
        /// activation is validated and installed by <see cref="Activate"/>. Owned.
        /// </summary>
        private Nonce? m_preparedUserTokenNonce;

        /// <summary>
        /// The signed EphemeralKey of <see cref="m_preparedUserTokenNonce"/>.
        /// </summary>
        private EphemeralKeyType? m_preparedEphemeralKey;

        /// <summary>
        /// The EphemeralKey of the current user-token nonce that an activation
        /// installed and that was not returned to the client yet.
        /// </summary>
        private EphemeralKeyType? m_unsentEphemeralKey;

        /// <summary>
        /// Counts active validation operations borrowing each user-token nonce.
        /// </summary>
        private Dictionary<Nonce, int>? m_userTokenNonceBorrows;

        /// <summary>
        /// Retains replaced nonces until their outstanding validation operations release them.
        /// </summary>
        private HashSet<Nonce>? m_retiredUserTokenNonces;

        /// <summary>
        /// Prevents new nonce borrows after session disposal starts.
        /// </summary>
        private bool m_userTokenNonceStopped;
        private readonly CertificateCollection? m_clientIssuerCertificates;
        private readonly SessionContinuationPoints m_continuationPoints;
        private ISessionContinuationPoints? m_continuationPointsView;
        private int m_disposed;

        /// <summary>
        /// Whether the session has been disposed.
        /// </summary>
        internal bool IsDisposed => Volatile.Read(ref m_disposed) != 0;
        private readonly SessionSecurityDiagnosticsDataType m_securityDiagnostics;

        /// <summary>
        /// The tick count (milliseconds) of the last contact, with <see cref="kExpiredFlag"/>
        /// set once an expiry was observed.
        /// </summary>
        private long m_lastContactTickCount;
        private long m_lastContactUtcTicks;
        private long m_sessionTimeoutMs;
        private long m_foldedContactUtcTicks;
        private string? m_clientUserId;

        /// <summary>
        /// Request counts not yet applied to <see cref="SessionDiagnostics"/>, one packed
        /// slot per <see cref="RequestType"/> so that a request is recorded with a single
        /// interlocked add: bits 0-31 total, 32-47 errors, 48-63 unauthorized. Unauthorized
        /// requests are a subset of the errors, so the error threshold also bounds them.
        /// </summary>
        private readonly long[] m_pendingRequestCounts = new long[kRequestTypeCount];
        private const int kRequestTypeCount = (int)RequestType.UnregisterNodes + 1;
        private const int kErrorShift = 32;
        private const int kUnauthorizedShift = 48;
        private const ulong kTotalMask = 0xFFFF_FFFF;
        private const ulong kErrorMask = 0xFFFF;
        private const ulong kTotalFoldThreshold = 0x8000_0000;
        private const ulong kErrorFoldThreshold = 0x8000;

        /// <summary>
        /// Marks <see cref="m_lastContactTickCount"/> as expired; tick counts stay far below it.
        /// </summary>
        private const long kExpiredFlag = 1L << 62;
        private bool m_activated;
        private string m_secureChannelId = null!;
        private long m_identityGeneration;
        private long m_identityRefreshGeneration;

        /// <summary>
        /// UTC ticks after which the credentials of the current identity are invalid;
        /// <see cref="long.MaxValue"/> when they do not expire.
        /// </summary>
        private long m_credentialsExpiryUtcTicks = long.MaxValue;
        private IdentityState m_identityState;
    }

    /// <summary>
    /// Source-generated log messages for Session.
    /// </summary>
    internal static partial class SessionLog
    {
        /// <summary>
        /// Logs session state and identity using the retained EventSource-compatible event identity.
        /// </summary>
        [LoggerMessage(
            EventId = ServerCompatibilityEventIds.SessionState,
            EventName = "SessionState",
            Level = LogLevel.Information,
            Message = "Session {Context}, Id={SessionId}, Name={SessionName}, ChannelId={SecureChannelId}, " +
                "User={Identity}")]
        public static partial void CompatibilitySessionState(
            this ILogger logger,
            string context,
            string sessionId,
            string sessionName,
            string secureChannelId,
            [UserIdentity] string identity);

        /// <summary>
        /// Logs the server-side cause of a user identity token decryption failure that is
        /// reported to the client only as Bad_IdentityTokenInvalid.
        /// </summary>
        [LoggerMessage(
            EventId = ServerEventIds.Session + 0,
            Level = LogLevel.Warning,
            Message = "Could not decrypt the user identity token of session {SessionId} " +
                "(SecurityPolicyUri={SecurityPolicyUri}).")]
        public static partial void IdentityTokenDecryptionFailed(
            this ILogger logger,
            Exception exception,
            NodeId sessionId,
            string? securityPolicyUri);
    }
}
