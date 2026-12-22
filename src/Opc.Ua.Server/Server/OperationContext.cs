// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Stores information used while a thread is completing an operation on behalf of a client.
    /// <para>
    /// A context created for a Client request owns that request's tracking scope, so disposing the
    /// context reports the request as completed. Internal contexts own no request tracking scope.
    /// Service calls borrowing an unpinned context share one routing view until their last scope exits.
    /// </para>
    /// </summary>
    public class OperationContext : ISessionOperationContext, IDisposable, IRequestTableEntry
    {
        /// <summary>
        /// Initializes the context with a session.
        /// </summary>
        /// <param name="requestHeader">The request header.</param>
        /// <param name="secureChannelContext">The secure channel context.</param>
        /// <param name="requestType">Type of the request.</param>
        /// <param name="requestLifetime">The request lifetime.</param>
        /// <param name="identity">The identity used in the request.</param>
        public OperationContext(
            RequestHeader requestHeader,
            SecureChannelContext? secureChannelContext,
            RequestType requestType,
            RequestLifetime requestLifetime,
            IUserIdentity? identity = null)
        {
            if (requestHeader == null)
            {
                throw new ArgumentNullException(nameof(requestHeader));
            }

            ChannelContext = secureChannelContext;
            Session = null!;
            UserIdentity = identity!;
            PreferredLocales = Array.Empty<string>();
            DiagnosticsMask = (DiagnosticsMasks)requestHeader.ReturnDiagnostics;
            AuditEntryId = requestHeader.AuditEntryId!;
            ClientTimestamp = requestHeader.Timestamp.IsNull
                ? DateTime.MinValue
                : (DateTime)requestHeader.Timestamp;
            RequestId = Utils.IncrementIdentifier(ref s_lastRequestId);
            RequestType = requestType;
            ClientHandle = requestHeader.RequestHandle;
            OperationDeadline = DateTime.MaxValue;
            RequestLifetime = requestLifetime ?? RequestLifetime.None;

            if (requestHeader.TimeoutHint > 0)
            {
                OperationDeadline = DateTime.UtcNow.AddMilliseconds(requestHeader.TimeoutHint);
            }
        }

        /// <summary>
        /// Creates the context of an operation the server performs on its own, not on
        /// behalf of a Session or a client request: for example deleting an expired
        /// subscription.
        /// </summary>
        /// <remarks>
        /// The context has no Session, no channel and no identity, and
        /// <see cref="IsServerInitiated"/> is <see langword="true"/>. A manager that
        /// checks the calling Session owns what it changes skips that check for it.
        /// The caller disposes the context.
        /// </remarks>
        /// <returns>The context.</returns>
        public static OperationContext CreateServerInitiated()
        {
            return new OperationContext(
                new RequestHeader
                {
                    ReturnDiagnostics = (int)DiagnosticsMasks.OperationSymbolicIdAndText
                },
                null,
                RequestType.Unknown,
                RequestLifetime.None)
            {
                IsServerInitiated = true
            };
        }

        /// <summary>
        /// Whether the server performs the operation on its own, not on behalf of a
        /// Session; see <see cref="CreateServerInitiated"/>.
        /// </summary>
        public bool IsServerInitiated { get; private init; }

        /// <summary>
        /// Initializes the context with a session.
        /// </summary>
        /// <param name="requestHeader">The request header.</param>
        /// <param name="secureChannelContext">The secure channel context.</param>
        /// <param name="requestType">Type of the request.</param>
        /// <param name="requestLifetime">The request lifetime.</param>
        /// <param name="session">The session.</param>
        public OperationContext(
            RequestHeader requestHeader,
            SecureChannelContext secureChannelContext,
            RequestType requestType,
            RequestLifetime requestLifetime,
            ISession session)
        {
            if (requestHeader == null)
            {
                throw new ArgumentNullException(nameof(requestHeader));
            }

            ChannelContext = secureChannelContext;
            Session = session ?? throw new ArgumentNullException(nameof(session));
            (UserIdentity, NotificationAuthorization, m_sessionClientUserId) = CaptureNotificationContext(session);
            PreferredLocales = session.PreferredLocales;
            DiagnosticsMask = (DiagnosticsMasks)requestHeader.ReturnDiagnostics;
            AuditEntryId = requestHeader.AuditEntryId!;
            ClientTimestamp = requestHeader.Timestamp.IsNull
                ? DateTime.MinValue
                : (DateTime)requestHeader.Timestamp;
            RequestId = Utils.IncrementIdentifier(ref s_lastRequestId);
            RequestType = requestType;
            ClientHandle = requestHeader.RequestHandle;
            OperationDeadline = DateTime.MaxValue;
            RequestLifetime = requestLifetime ?? RequestLifetime.None;

            if (requestHeader.TimeoutHint > 0)
            {
                OperationDeadline = DateTime.UtcNow.AddMilliseconds(requestHeader.TimeoutHint);
            }
        }

        /// <summary>
        /// Initializes the context with a session.
        /// </summary>
        /// <param name="session">The session.</param>
        /// <param name="diagnosticsMasks">The diagnostics masks.</param>
        public OperationContext(ISession session, DiagnosticsMasks diagnosticsMasks)
        {
            ChannelContext = null!;
            Session = session ?? throw new ArgumentNullException(nameof(session));
            (UserIdentity, NotificationAuthorization, m_sessionClientUserId) = CaptureNotificationContext(session);
            PreferredLocales = session.PreferredLocales;
            DiagnosticsMask = diagnosticsMasks;
            AuditEntryId = null!;
            RequestId = 0;
            RequestType = RequestType.Unknown;
            ClientHandle = 0;
            OperationDeadline = DateTime.MaxValue;
            RequestLifetime = RequestLifetime.None;
        }

        /// <summary>
        /// Initializes the context with a monitored item.
        /// </summary>
        /// <remarks>
        /// The identity is the Session's <see cref="ISession.EffectiveIdentity"/>, the
        /// one the Roles granted by <see cref="IRoleManager.ResolveGrantedRoles"/> were
        /// layered onto, and not <see cref="ISession.Identity"/>, which is the token as
        /// it arrived. Permission checks made from a monitored item - most visibly the
        /// Part 3 8.55 ReceiveEvents check on an event's EventType and SourceNode - have
        /// to see the Roles the Session actually holds.
        /// </remarks>
        /// <param name="monitoredItem">The monitored item.</param>
        public OperationContext(IMonitoredItem monitoredItem)
            : this(monitoredItem, DiagnosticsMasks.SymbolicId)
        {
        }

        /// <summary>
        /// Creates a sessionless subscriber context with the sampling group's diagnostics.
        /// </summary>
        internal OperationContext(IMonitoredItem monitoredItem, DiagnosticsMasks diagnostics)
        {
            if (monitoredItem == null)
            {
                throw new ArgumentNullException(nameof(monitoredItem));
            }

            ChannelContext = null!;
            UserIdentity = monitoredItem.EffectiveIdentity;
            Session = monitoredItem.Session;

            if (Session != null)
            {
                (UserIdentity, NotificationAuthorization, m_sessionClientUserId) = CaptureNotificationContext(Session);
                PreferredLocales = Session.PreferredLocales;
            }

            DiagnosticsMask = diagnostics;
            AuditEntryId = null!;
            RequestId = 0;
            RequestType = RequestType.Unknown;
            ClientHandle = 0;
            OperationDeadline = DateTime.MaxValue;
            RequestLifetime = RequestLifetime.None;
        }

        /// <summary>
        /// Creates an internal read context with a construction-bound routing bootstrap checkpoint.
        /// </summary>
        /// <param name="requestHeader">The request header.</param>
        /// <param name="beforeRoutingBootstrap">Observes null-cohort selection before reading its pin state.</param>
        /// <param name="requestLifetime">The request lifetime.</param>
        internal OperationContext(
            RequestHeader requestHeader,
            Action beforeRoutingBootstrap,
            RequestLifetime requestLifetime)
            : this(requestHeader, null, RequestType.Read, requestLifetime)
        {
            Cold.BeforeRoutingBootstrap =
                beforeRoutingBootstrap ?? throw new ArgumentNullException(nameof(beforeRoutingBootstrap));
        }

        /// <summary>
        /// Gives one node-management callback its own permit without transferring request ownership.
        /// </summary>
        internal OperationContext(OperationContext request, NodeManagerCallbackPermit callbackPermit)
        {
            ChannelContext = request.ChannelContext;
            Session = request.Session;
            NotificationAuthorization = request.NotificationAuthorization;
            m_sessionClientUserId = request.m_sessionClientUserId;
            UserIdentity = request.UserIdentity;
            PreferredLocales = request.PreferredLocales;
            DiagnosticsMask = request.DiagnosticsMask;
            AuditEntryId = request.AuditEntryId;
            ClientTimestamp = request.ClientTimestamp;
            RequestId = request.RequestId;
            RequestType = request.RequestType;
            ClientHandle = request.ClientHandle;
            OperationDeadline = request.OperationDeadline;
            RequestLifetime = request.RequestLifetime;
            Readiness = request.Readiness;
            PublicationDecision = request.PublicationDecision;
            NodeManagerCallbackPermit = callbackPermit;
            HistoryFlow = request.HistoryFlow;
            m_callbackRequest = Volatile.Read(ref request.m_callbackRequest) ?? request;
        }

        /// <summary>
        /// Gives one HistoryRead manager callback its own history flow, so work the callback leaves running
        /// keeps the flow of that callback instead of the one the request context holds later. Routing,
        /// admission and the response byte budget stay those of the request.
        /// </summary>
        internal OperationContext(OperationContext request, SessionContinuationPoints.HistoryFlow historyFlow)
            : this(request, request.NodeManagerCallbackPermit!)
        {
            HistoryFlow = historyFlow;
            Cold.ResponseBudgetOwner = request.m_cold?.ResponseBudgetOwner ?? request;
        }

        /// <summary>
        /// The context for the secure channel used to send the request.
        /// </summary>
        /// <value>The channel context.</value>
        public SecureChannelContext? ChannelContext { get; }

        /// <summary>
        /// The session associated with the context.
        /// </summary>
        /// <value>The session.</value>
        public ISession Session { get; } = null!;

        /// <summary>
        /// Gets the authorization epoch captured with the request identity.
        /// </summary>
        internal NotificationAuthorization? NotificationAuthorization { get; }

        /// <summary>
        /// Gets the routing view explicitly owned by this operation, if it is dispatching a service.
        /// Internal subscriber contexts without a service scope use live routing.
        /// </summary>
        internal NodeManagerRoutingTable.RoutingSnapshot? RoutingSnapshot
        {
            get => Volatile.Read(ref m_callbackRequest)?.RoutingSnapshot ?? m_routingSnapshot;
            private set => m_routingSnapshot = value;
        }

        /// <summary>
        /// Gets or sets the local initializer that admitted this request, independently of its routing view.
        /// </summary>
        internal NodeManagerReadinessScope? Readiness
        {
            get => Volatile.Read(ref m_cold)?.Readiness;
            set
            {
                if (value is not null || Volatile.Read(ref m_cold) is not null)
                {
                    Cold.Readiness = value;
                }
            }
        }

        /// <summary>
        /// Identifies a local durable decision when its callback invokes node management.
        /// </summary>
        internal NodeManagerDecisionContext? PublicationDecision
        {
            get => Volatile.Read(ref m_cold)?.PublicationDecision;
            init
            {
                if (value is not null || m_cold is not null)
                {
                    Cold.PublicationDecision = value;
                }
            }
        }

        /// <summary>
        /// Gets or sets the revocable permit for a node-management callback.
        /// </summary>
        internal NodeManagerCallbackPermit? NodeManagerCallbackPermit
        {
            get => Volatile.Read(ref m_cold)?.NodeManagerCallbackPermit;
            set
            {
                if (value is not null || Volatile.Read(ref m_cold) is not null)
                {
                    Cold.NodeManagerCallbackPermit = value;
                }
            }
        }

        /// <summary>
        /// Gets or sets the HistoryRead request, manager callback and resumed read that history continuation
        /// calls made through this context belong to. The dispatcher sets it around each manager callback.
        /// </summary>
        internal SessionContinuationPoints.HistoryFlow HistoryFlow
        {
            get => Volatile.Read(ref m_cold) is { } cold ? cold.HistoryFlow : default;
            set => Cold.HistoryFlow = value;
        }

        /// <summary>
        /// Passes a node-management callback's admission to a nested local operation.
        /// </summary>
        /// <param name="callbackContext">The operation context supplied to the callback.</param>
        /// <exception cref="ArgumentNullException"><paramref name="callbackContext"/> is null.</exception>
        public void InheritNodeManagerAdmission(OperationContext callbackContext)
        {
            NodeManagerCallbackPermit = (callbackContext ??
                throw new ArgumentNullException(nameof(callbackContext))).NodeManagerCallbackPermit;
        }

        /// <summary>
        /// Gets whether this operation currently owns a routing-view pin.
        /// </summary>
        internal bool HasRoutingPin =>
            Volatile.Read(ref m_callbackRequest)?.HasRoutingPin ??
            (Volatile.Read(ref m_routingPinState) is
                kRoutingPinActive or kRoutingPinTemporary or kRoutingPinDisposedActive or kRoutingPinCohortOwned);

        /// <summary>
        /// Gets whether this operation's pin protects the currently selected routing view.
        /// </summary>
        internal bool RoutingPinMatchesSnapshot =>
            Volatile.Read(ref m_callbackRequest)?.RoutingPinMatchesSnapshot ??
            (m_routingSnapshot is { } snapshot &&
             HasRoutingPin &&
             ReferenceEquals(Volatile.Read(ref m_routingEpoch), snapshot.Epoch));

        /// <summary>
        /// The lifetime of the request.
        /// This object is used to track the lifetime of the request and to trigger cancellation if the client aborts the request or if the request times out.
        /// </summary>
        public RequestLifetime RequestLifetime { get; }

        /// <summary>
        /// The security policy used for the secure channel.
        /// </summary>
        /// <value>The security policy URI.</value>
        public string SecurityPolicyUri
        {
            get
            {
                if (ChannelContext != null && ChannelContext.EndpointDescription != null)
                {
                    return ChannelContext.EndpointDescription.SecurityPolicyUri!;
                }

                return null!;
            }
        }

        /// <summary>
        /// The type of request.
        /// </summary>
        /// <value>The type of the request.</value>
        public RequestType RequestType { get; }

        /// <summary>
        /// A unique identifier assigned to the request by the server.
        /// </summary>
        /// <value>The request id.</value>
        public uint RequestId { get; }

        /// <summary>
        /// The handle assigned by the client to the request.
        /// </summary>
        /// <value>The client handle.</value>
        public uint ClientHandle { get; }

        /// <summary>
        /// The time the client sent the request (RequestHeader.Timestamp), or
        /// <see cref="DateTime.MinValue"/> when unknown.
        /// </summary>
        internal DateTime ClientTimestamp { get; }

        /// <summary>
        /// The id of the Session an ActivateSession request is activating, or null.
        /// </summary>
        /// <remarks>
        /// An ActivateSession request runs without a Session context (its Session is not
        /// activated yet, so <see cref="Session"/> and <see cref="SessionId"/> stay null), but a
        /// close of the Session it targets still has to abort it like any other outstanding
        /// request of that Session (OPC 10000-4 5.7.2.1). It is assigned before the request is
        /// registered with the request manager and never changes afterwards.
        /// </remarks>
        internal NodeId ActivationTargetSessionId
        {
            get => Volatile.Read(ref m_cold)?.ActivationTargetSessionId ?? default;
            set => Cold.ActivationTargetSessionId = value;
        }

        /// <summary>
        /// Whether a CreateSession request's client certificate is kept although an
        /// <see cref="StandardServer.OnApplicationCertificateError"/> override accepted a
        /// validation error for it.
        /// </summary>
        /// <remarks>
        /// Assigned before the session manager creates the Session, so the Session is
        /// marked as not validated (<see cref="ClientCertificateProvenance"/>) before it is
        /// published to other requests, to role evaluation or to a session mirror.
        /// </remarks>
        internal bool ClientCertificateErrorAccepted
        {
            get => Volatile.Read(ref m_cold)?.ClientCertificateErrorAccepted == true;
            set => Cold.ClientCertificateErrorAccepted = value;
        }

        /// <summary>
        /// Starts the response byte budget of the service call: the results the call
        /// keeps for its response are charged against <paramref name="maxResponseBytes"/>
        /// while they are built, so a response that cannot fit the message size limit
        /// is refused before all of it is built. Zero or less disables the budget, which
        /// is the default: the services that send their results start it, in-process
        /// callers of the node managers do not.
        /// </summary>
        /// <param name="maxResponseBytes">The response size limit in bytes.</param>
        internal void StartResponseBudget(int maxResponseBytes)
        {
            // an unused budget is kept negated until the first charge.
            Volatile.Write(
                ref ResponseBudget,
                maxResponseBytes <= 0 ? kNoResponseBudget :
                maxResponseBytes == int.MaxValue ? -int.MaxValue : -(maxResponseBytes + 1));
        }

        /// <summary>
        /// Starts a response byte budget that has nothing left before any result is
        /// charged, for a response whose reserved framing alone exceeds the message size
        /// limit: no result value fits, and the reserved framing that results do not use
        /// is not returned to it (<see cref="CreditResponse(long)"/>), because the deficit
        /// of the framing cannot be recorded.
        /// </summary>
        internal void StartExhaustedResponseBudget()
        {
            Volatile.Write(ref ResponseBudget, kResponseBudgetExhausted);
        }

        /// <summary>
        /// Whether the budget was started exhausted
        /// (<see cref="StartExhaustedResponseBudget"/>) and nothing was charged since:
        /// results may not use the framing reserved for them for values.
        /// </summary>
        internal bool ResponseBudgetExhausted =>
            Volatile.Read(ref ResponseBudget) == kResponseBudgetExhausted;

        /// <summary>
        /// Whether the call has a response byte budget that nothing was charged against
        /// yet: a result that does not fit it cannot fit any response of the call.
        /// </summary>
        internal bool ResponseBudgetUnused
        {
            get
            {
                int current = Volatile.Read(ref ResponseBudget);
                return current < 0 && current != kResponseBudgetExceeded;
            }
        }

        /// <summary>
        /// Charges result bytes against the response byte budget.
        /// </summary>
        /// <param name="bytes">A lower bound of the encoded size of the result.</param>
        /// <returns><c>false</c> once the charged bytes exceed the budget.</returns>
        internal bool TryChargeResponse(long bytes)
        {
            int current = Volatile.Read(ref ResponseBudget);
            while (true)
            {
                if (current == kNoResponseBudget)
                {
                    return true;
                }
                if (current == kResponseBudgetExceeded)
                {
                    return false;
                }
                if (bytes == 0)
                {
                    return true;
                }
                long remaining = (current < 0 ? -(long)current : current) - bytes;
                int next = remaining < 1 ? kResponseBudgetExceeded : (int)remaining;
                int observed = Interlocked.CompareExchange(ref ResponseBudget, next, current);
                if (observed == current)
                {
                    return next != kResponseBudgetExceeded;
                }
                current = observed;
            }
        }

        /// <summary>
        /// Returns bytes to the response byte budget that it reserved for framing the
        /// response does not hold (the continuation point of a result that is complete).
        /// A budget that nothing was charged against stays unused, an exceeded budget
        /// stays exceeded.
        /// </summary>
        /// <param name="bytes">The reserved bytes the response does not hold.</param>
        internal void CreditResponse(long bytes)
        {
            if (bytes <= 0)
            {
                return;
            }
            int current = Volatile.Read(ref ResponseBudget);
            while (current != kNoResponseBudget &&
                current != kResponseBudgetExceeded &&
                current != kResponseBudgetExhausted)
            {
                long next = Math.Min(
                    (current < 0 ? -(long)current : current) + bytes,
                    int.MaxValue);
                int stored = current < 0 ? -(int)next : (int)next;
                int observed = Interlocked.CompareExchange(ref ResponseBudget, stored, current);
                if (observed == current)
                {
                    return;
                }
                current = observed;
            }
        }

        /// <summary>
        /// The bytes left in the response byte budget, or -1 when the call has no budget.
        /// </summary>
        internal long ResponseBytesRemaining
        {
            get
            {
                int current = Volatile.Read(ref ResponseBudget);
                return current == kNoResponseBudget ? -1 :
                    current == kResponseBudgetExceeded ? 0 :
                    current < 0 ? -(long)current - 1L : current - 1L;
            }
        }

        /// <summary>
        /// Whether the results charged so far exceed the response byte budget.
        /// </summary>
        internal bool ResponseBudgetExceeded => Volatile.Read(ref ResponseBudget) == kResponseBudgetExceeded;

        /// <summary>
        /// The identifier for the session (null if multiple sessions are associated with the operation).
        /// </summary>
        /// <value>The session id.</value>
        public NodeId SessionId
        {
            get
            {
                if (Session != null)
                {
                    return Session.Id;
                }

                return default;
            }
        }

        /// <summary>
        /// The identity context to use when processing the request.
        /// </summary>
        /// <value>The user identity.</value>
        public IUserIdentity UserIdentity { get; }

        /// <inheritdoc/>
        /// <remarks>
        /// The ClientUserId of the Session's user, captured together with
        /// <see cref="UserIdentity"/> when the context was created, or of
        /// <see cref="UserIdentity"/> when the operation has no Session.
        /// </remarks>
        public string? ClientUserId => Session != null
            ? m_sessionClientUserId
            : ClientUserIdResolver.ResolveIdentity(UserIdentity);

        /// <summary>
        /// The locales to use for the operation.
        /// </summary>
        /// <value>The preferred locales.</value>
        public ArrayOf<string> PreferredLocales { get; }

        /// <summary>
        /// The diagnostics mask specified with the request.
        /// </summary>
        /// <value>The diagnostics mask.</value>
        public DiagnosticsMasks DiagnosticsMask { get; }

        /// <summary>
        /// A table of diagnostics strings to return in the response.
        /// </summary>
        /// <value>The string table.</value>
        /// <remarks>
        /// This object is thread safe.
        /// </remarks>
        public StringTable StringTable
        {
            get
            {
                if (Volatile.Read(ref m_callbackRequest) is { } request)
                {
                    return request.StringTable;
                }
                ColdState cold = Cold;
                StringTable? table = Volatile.Read(ref cold.StringTable);
                if (table != null)
                {
                    return table;
                }

                // created on first use: most requests write no diagnostic strings.
                table = new StringTable();
                return Interlocked.CompareExchange(ref cold.StringTable, table, null) ?? table;
            }
        }

        /// <summary>
        /// The string table if anything asked for it, else <c>null</c>.
        /// </summary>
        internal StringTable? CreatedStringTable =>
            Volatile.Read(ref m_callbackRequest)?.CreatedStringTable ??
            (Volatile.Read(ref m_cold) is { } cold ? Volatile.Read(ref cold.StringTable) : null);

        /// <summary>
        /// When the request times out.
        /// </summary>
        /// <value>The operation deadline.</value>
        public DateTime OperationDeadline { get; }

        /// <summary>
        /// Gets the token that will be cancelled when the request is aborted.
        /// </summary>
        public System.Threading.CancellationToken CancellationToken => RequestLifetime?.CancellationToken ?? System.Threading.CancellationToken.None;

        /// <summary>
        /// The current status of the request (used to check for timeouts/client cancel requests).
        /// </summary>
        /// <value>The operation status.</value>
        public StatusCode OperationStatus => RequestLifetime.StatusCode;

        /// <summary>
        /// The audit log entry id provided by the client which must be included in an audit events generated by the server.
        /// </summary>
        /// <value>The audit entry id.</value>
        public string AuditEntryId { get; } = null!;

        /// <summary>
        /// Reports the request as completed and releases context-owned routing.
        /// Active borrowed service scopes retain their admission until the last scope exits.
        /// Disposing the same context twice is safe; a disposed context cannot capture another view.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Overridable method to dispose of resources.
        /// </summary>
        /// <param name="disposing"><c>true</c> when called from <see cref="Dispose()"/>.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (Interlocked.Exchange(ref m_callbackRequest, null) is not null)
                {
                    Readiness = null;
                    NodeManagerCallbackPermit = null;
                }
                try
                {
                    if (Volatile.Read(ref m_cold) is { } scopeCold)
                    {
                        Interlocked.Exchange(ref scopeCold.RequestScope, null)?.Dispose();
                    }
                    System.Threading.Interlocked.Exchange(ref m_requestCompletion, null)?
                        .CompleteAttachedRequest(this);
                }
                finally
                {
                    try
                    {
                        ReleaseRoutingPin();
                    }
                    finally
                    {
                        if (Volatile.Read(ref m_routingCohort) is null)
                        {
                            RoutingSnapshot = null;
                        }
                        try
                        {
                            if (Volatile.Read(ref m_cold) is { } leaseCold)
                            {
                                Interlocked.Exchange(ref leaseCold.SessionlessLease, null)?.Dispose();
                            }
                        }
                        finally
                        {
                            System.Threading.Interlocked.Exchange(ref m_firstSystemContext, null);
                            if (Volatile.Read(ref m_cold) is { } cacheCold)
                            {
                                Interlocked.Exchange(ref cacheCold.SystemContextCache, null);
                                Interlocked.Exchange(ref cacheCold.SystemContextList, null);
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Pins the current routing view once for this request before admission or service callbacks run.
        /// Subsequent calls are no-ops and do not replace the view.
        /// </summary>
        /// <param name="routingTable">The routing table providing the current published view.</param>
        internal void PinRouting(NodeManagerRoutingTable routingTable)
        {
            if (Volatile.Read(ref m_callbackRequest) is { } request)
            {
                request.PinRouting(routingTable);
                return;
            }
            if (routingTable is null)
            {
                throw new ArgumentNullException(nameof(routingTable));
            }
            var spinWait = new SpinWait();
            while (true)
            {
                RoutingCohort? cohort = Volatile.Read(ref m_routingCohort);
                if (cohort is not null)
                {
                    cohort.PinRouting(routingTable);
                    return;
                }
                m_cold?.BeforeRoutingBootstrap?.Invoke();
                int state = Volatile.Read(ref m_routingPinState);
                if (state == kRoutingPinReleased)
                {
                    throw new ObjectDisposedException(nameof(OperationContext));
                }
                if (state is kRoutingPinAcquiring or kRoutingPinTemporary or kRoutingPinDisposedActive or
                    kRoutingPinCohortIdle or kRoutingPinCohortOwned)
                {
                    spinWait.SpinOnce();
                    continue;
                }
                if (state == kRoutingPinActive)
                {
                    return;
                }
                if (Interlocked.CompareExchange(
                    ref m_routingPinState,
                    kRoutingPinAcquiring,
                    kRoutingPinUnclaimed) == kRoutingPinUnclaimed)
                {
                    break;
                }
            }

            AcquireRoutingPin(routingTable, kRoutingPinActive);
        }

        /// <summary>
        /// Enters a service view without transferring a borrowed context's pin to its caller.
        /// Overlapping and nested calls share the view until quiescence; continuous overlap can extend it.
        /// </summary>
        /// <param name="routingTable">The routing table providing the published view.</param>
        /// <returns>The scope releasing this service's temporary ownership.</returns>
        internal RoutingScope CaptureRouting(NodeManagerRoutingTable routingTable)
        {
            if (Volatile.Read(ref m_callbackRequest) is { } request)
            {
                return request.CaptureRouting(routingTable);
            }
            if (routingTable is null)
            {
                throw new ArgumentNullException(nameof(routingTable));
            }
            var spinWait = new SpinWait();
            while (true)
            {
                RoutingCohort? cohort = Volatile.Read(ref m_routingCohort);
                if (cohort is not null)
                {
                    return cohort.Enter(routingTable);
                }
                m_cold?.BeforeRoutingBootstrap?.Invoke();
                int state = Volatile.Read(ref m_routingPinState);
                if (state == kRoutingPinReleased)
                {
                    throw new ObjectDisposedException(nameof(OperationContext));
                }
                if (state is kRoutingPinAcquiring or kRoutingPinTemporary or kRoutingPinDisposedActive or
                    kRoutingPinCohortIdle or kRoutingPinCohortOwned)
                {
                    spinWait.SpinOnce();
                    continue;
                }
                if (state == kRoutingPinActive)
                {
                    return default;
                }
                if (Interlocked.CompareExchange(
                    ref m_routingPinState, kRoutingPinAcquiring, kRoutingPinUnclaimed) != kRoutingPinUnclaimed)
                {
                    continue;
                }
                try
                {
                    return new RoutingCohort(this).Enter(routingTable);
                }
                catch
                {
                    _ = Interlocked.CompareExchange(
                        ref m_routingPinState, kRoutingPinUnclaimed, kRoutingPinAcquiring);
                    throw;
                }
            }
        }

        /// <summary>
        /// Acquires an epoch slot after the caller has reserved pin initialization.
        /// </summary>
        private void AcquireRoutingPin(NodeManagerRoutingTable routingTable, int state)
        {
            AddressSpaceEpoch? epoch = null;
            int slot = -1;
            try
            {
                (NodeManagerRoutingTable.RoutingSnapshot snapshot, AddressSpaceEpoch pinnedEpoch, int pinSlot) =
                    routingTable.PinCurrent();
                epoch = pinnedEpoch;
                slot = pinSlot;
                m_routingEpoch = pinnedEpoch;
                m_routingPinSlot = pinSlot;
                RoutingSnapshot = snapshot;
                Volatile.Write(ref m_routingPinState, state);
            }
            catch
            {
                if (epoch is not null && slot >= 0)
                {
                    epoch.Exit(slot);
                }
                m_routingEpoch = null;
                m_routingPinSlot = -1;
                RoutingSnapshot = null;
                _ = Interlocked.CompareExchange(
                    ref m_routingPinState,
                    kRoutingPinUnclaimed,
                    kRoutingPinAcquiring);
                throw;
            }
        }

        private void ReleaseRoutingPin()
        {
            var spinWait = new SpinWait();
            while (true)
            {
                RoutingCohort? cohort = Volatile.Read(ref m_routingCohort);
                if (cohort is not null)
                {
                    cohort.DisposeContext();
                    return;
                }
                m_cold?.BeforeRoutingBootstrap?.Invoke();
                int state = Volatile.Read(ref m_routingPinState);
                if (state == kRoutingPinReleased)
                {
                    return;
                }
                if (state is kRoutingPinAcquiring or kRoutingPinTemporary or kRoutingPinDisposedActive or
                    kRoutingPinCohortIdle or kRoutingPinCohortOwned)
                {
                    spinWait.SpinOnce();
                    continue;
                }
                if (Interlocked.CompareExchange(
                    ref m_routingPinState,
                    kRoutingPinReleased,
                    state) != state)
                {
                    continue;
                }
                if (state == kRoutingPinActive)
                {
                    AddressSpaceEpoch? epoch = m_routingEpoch;
                    int slot = m_routingPinSlot;
                    m_routingEpoch = null;
                    m_routingPinSlot = -1;
                    if (epoch is null || slot < 0)
                    {
                        throw new InvalidOperationException("An active routing pin has no epoch slot.");
                    }
                    epoch.Exit(slot);
                }
                return;
            }
        }

        /// <summary>
        /// Attaches the scope that tracks this request while it executes, so that disposing the
        /// context completes the request.
        /// </summary>
        /// <param name="requestScope">The scope that tracks the request.</param>
        internal void AttachRequestScope(IDisposable requestScope)
        {
            Cold.RequestScope = requestScope;
        }

        /// <summary>
        /// Attaches the request manager that tracks this request while it executes, for a
        /// request that needs no scope object (see
        /// <see cref="RequestManager.AttachRequestScope(OperationContext)"/>), so that disposing
        /// the context completes the request exactly once.
        /// </summary>
        /// <param name="requestManager">The request manager the request was registered with.</param>
        internal void AttachRequestCompletion(RequestManager requestManager)
        {
            m_requestCompletion = requestManager;
        }

        /// <summary>
        /// Attaches the capacity a Session-less request holds in the Session-less request budget, so
        /// that disposing the context returns it however the request ends.
        /// </summary>
        /// <param name="lease">The lease to dispose with the context.</param>
        internal void AttachSessionlessLease(IDisposable lease)
        {
            Cold.SessionlessLease = lease;
        }

        /// <summary>
        /// Uses weakly keyed system-context copies for a subscriber context retained by a session
        /// or monitored item.
        /// </summary>
        internal void EnableWeakSystemContextCache()
        {
            Interlocked.Exchange(ref m_weakSystemContextCache, 1);
            Interlocked.Exchange(ref m_firstSystemContext, null);
            if (Volatile.Read(ref m_cold) is { } cold)
            {
                Interlocked.Exchange(ref cold.SystemContextList, null);
            }
        }

        /// <summary>
        /// Returns a copy of a node manager's system context bound to this operation,
        /// reusing the copy made for the previous call with the same template.
        /// </summary>
        /// <remarks>
        /// Node manager service calls and their per-node callbacks (permission and node
        /// metadata, reference descriptions) otherwise clone the system context once for
        /// every call or node of a request. The copies are equal for one request and
        /// node manager, so one copy is kept per template. A request that touches several
        /// node managers keeps one copy for each live template, so they do not evict each other.
        /// An ordinary request owning a routing pin retains its copies until disposal, alongside
        /// its pinned manager generations. Unpinned and borrowed operations weakly key copies
        /// beyond the first. Shared subscriber operations weakly key every copy so retired
        /// templates can be collected while the operation remains live. Copies cached before
        /// pinning keep their identity and weak ownership. Disposing releases the cache.
        /// </remarks>
        /// <param name="template">The node manager's system context.</param>
        internal ServerSystemContext GetSystemContext(ServerSystemContext template)
        {
            if (Volatile.Read(ref m_weakSystemContextCache) == 0)
            {
                // Ordinary request contexts keep their first copy directly, avoiding a cache entry
                // on the single-manager hot path. Shared subscriber contexts use weak keys instead.
                ServerSystemContext? first = Volatile.Read(ref m_firstSystemContext);
                if (first != null && ReferenceEquals(first.CopiedFrom, template))
                {
                    return first;
                }

                if (first == null)
                {
                    ServerSystemContext firstCopy = template.Copy(this);
                    firstCopy.CopiedFrom = template;

                    // a concurrent caller may have published a copy for another template.
                    first = System.Threading.Interlocked.CompareExchange(ref m_firstSystemContext, firstCopy, null);
                    if (Volatile.Read(ref m_weakSystemContextCache) != 0)
                    {
                        Interlocked.CompareExchange(ref m_firstSystemContext, null, firstCopy);
                    }
                    if (first == null || ReferenceEquals(first.CopiedFrom, template))
                    {
                        return first ?? firstCopy;
                    }
                }

                if (Volatile.Read(ref m_routingPinState) == kRoutingPinActive &&
                    (Volatile.Read(ref m_cold) is not { } listedCold ||
                     Volatile.Read(ref listedCold.SystemContextCache) is null))
                {
                    return GetListedSystemContext(template);
                }
            }

            ColdState cacheCold = Cold;
            SystemContextCache? cache = Volatile.Read(ref cacheCold.SystemContextCache);
            if (cache != null && cache.Contexts.TryGetValue(template, out ServerSystemContext? cachedCopy))
            {
                return cachedCopy;
            }

            if (cache is null)
            {
                SystemContextCache candidate = new();
                cache = Interlocked.CompareExchange(ref cacheCold.SystemContextCache, candidate, null) ?? candidate;
            }

            lock (cache.Lock)
            {
                if (cache.Contexts.TryGetValue(template, out cachedCopy))
                {
                    return cachedCopy;
                }

                ServerSystemContext copy = template.Copy(this);
                copy.CopiedFrom = template;
                cache.Contexts.Add(template, copy);
                return copy;
            }
        }

        /// <summary>
        /// Returns the copy for a template after the first of a request owning its routing pin.
        /// </summary>
        /// <remarks>
        /// A per-request <see cref="ConditionalWeakTable{TKey, TValue}"/> made every request
        /// served by two node managers allocate a finalizable container and dependent handles,
        /// which multiplied the gen0 mark time. Entries are immutable and prepended with a
        /// compare-and-swap; a caller that loses the race looks the template up again, so
        /// concurrent callers share one copy per template.
        /// </remarks>
        private ServerSystemContext GetListedSystemContext(ServerSystemContext template)
        {
            ColdState cold = Cold;
            SystemContextEntry? head = Volatile.Read(ref cold.SystemContextList);
            ServerSystemContext? copy = null;
            while (true)
            {
                for (SystemContextEntry? entry = head; entry != null; entry = entry.Next)
                {
                    if (ReferenceEquals(entry.Template, template))
                    {
                        return entry.Copy;
                    }
                }

                if (copy == null)
                {
                    copy = template.Copy(this);
                    copy.CopiedFrom = template;
                }

                var added = new SystemContextEntry(template, copy, head);
                SystemContextEntry? current = Interlocked.CompareExchange(ref cold.SystemContextList, added, head);
                if (ReferenceEquals(current, head))
                {
                    if (Volatile.Read(ref m_weakSystemContextCache) != 0)
                    {
                        Interlocked.CompareExchange(ref cold.SystemContextList, null, added);
                    }
                    return copy;
                }

                // another caller prepended entries: search them before adding this copy.
                head = current;
            }
        }

        /// <inheritdoc/>
        uint IRequestTableEntry.TableKey => RequestId;

        /// <inheritdoc/>
        ref int IRequestTableEntry.TableSlot => ref m_tableSlot;

        /// <summary>
        /// Captures the identity, the authorization epoch and the ClientUserId of a session atomically. An
        /// <see cref="ISession"/> that no <see cref="SessionManager"/> created gets no authorization epoch, so its
        /// notification checks fail closed; its ClientUserId is read from its token for audit records.
        /// </summary>
        private static (IUserIdentity Identity, NotificationAuthorization? Authorization, string? ClientUserId)
            CaptureNotificationContext(ISession session)
        {
            return Opc.Ua.Server.Session.Resolve(session) is { } runtime
                ? runtime.CaptureNotificationContext()
                : (session.EffectiveIdentity, null, ClientUserIdResolver.ResolveSession(session));
        }

        private readonly string? m_sessionClientUserId;
        private int m_tableSlot = RequestTable<OperationContext>.kNoSlot;
        private int m_weakSystemContextCache;

        /// <summary>
        /// The system context copy of the first node manager the request called.
        /// </summary>
        private ServerSystemContext? m_firstSystemContext;


        /// <summary>
        /// An immutable system context copy and its template in the list of an ordinary request context.
        /// </summary>
        private sealed class SystemContextEntry
        {
            public SystemContextEntry(
                ServerSystemContext template,
                ServerSystemContext copy,
                SystemContextEntry? next)
            {
                Template = template;
                Copy = copy;
                Next = next;
            }

            public ServerSystemContext Template { get; }

            public ServerSystemContext Copy { get; }

            public SystemContextEntry? Next { get; }
        }

        /// <summary>
        /// Holds weakly keyed system-context copies beyond the first request copy, or all copies
        /// for a shared subscriber context.
        /// </summary>
        private sealed class SystemContextCache
        {
            /// <summary>
            /// Synchronizes cache misses so concurrent calls create one copy per template.
            /// </summary>
            public System.Threading.Lock Lock { get; } = new();

            /// <summary>
            /// Stores copies without keeping retired templates alive, even though each copy points back
            /// to its template.
            /// </summary>
            public ConditionalWeakTable<ServerSystemContext, ServerSystemContext> Contexts { get; } = new();
        }

        /// <summary>
        /// Returns the namespace default permissions remembered for this service
        /// request by <see cref="SetDefaultPermissions(NamespaceDefaultPermissions)"/>.
        /// </summary>
        /// <remarks>
        /// Permission checks read the DefaultAccessRestrictions, DefaultRolePermissions
        /// and DefaultUserRolePermissions of the node's namespace for every node of a
        /// request. Static defaults are remembered server-wide by
        /// <see cref="NamespaceDefaultPermissionCache"/>; this cache keeps the defaults
        /// that depend on the caller (read callbacks) for one service request. Contexts
        /// that are not a service request (monitored item and session contexts, which can
        /// be kept for a long time) remember nothing here, so a changed dynamic default
        /// applies to them at once. The first namespace of a request is kept in a field of
        /// its own, so a request over one namespace allocates no index. The others are
        /// indexed by namespace index: a slot array for the first
        /// <see cref="kDefaultPermissionSlots"/> namespaces, sized to the highest index seen,
        /// and a concurrent dictionary beyond it.
        /// </remarks>
        internal bool TryGetDefaultPermissions(
            ushort namespaceIndex,
            out NamespaceDefaultPermissions permissions)
        {
            StrongBox<NamespaceDefaultPermissions>? entry = Volatile.Read(ref m_firstDefaultPermissions);
            if (entry != null && entry.Value.NamespaceIndex == namespaceIndex)
            {
                // the first namespace of the request
            }
            else if (namespaceIndex < kDefaultPermissionSlots)
            {
                entry = null;
                StrongBox<NamespaceDefaultPermissions>?[]? slots = Volatile.Read(ref m_cold) is { } slotCold
                    ? Volatile.Read(ref slotCold.DefaultPermissionSlots)
                    : null;
                if (slots != null && namespaceIndex < slots.Length)
                {
                    entry = Volatile.Read(ref slots[namespaceIndex]);
                }
            }
            else
            {
                entry = null;
                ConcurrentDictionary<ushort, StrongBox<NamespaceDefaultPermissions>>? overflow =
                    Volatile.Read(ref m_cold) is { } overflowCold
                        ? Volatile.Read(ref overflowCold.DefaultPermissionOverflow)
                        : null;
                overflow?.TryGetValue(namespaceIndex, out entry);
            }

            if (entry != null && entry.Value.Generation == NamespaceDefaultPermissionReader.Generation)
            {
                permissions = entry.Value;
                return true;
            }

            permissions = default;
            return false;
        }

        /// <summary>
        /// Remembers the namespace default permissions for the rest of this service request.
        /// Node managers can validate nodes of one request concurrently: each slot is replaced
        /// as a whole, and a lost update only costs a second read.
        /// </summary>
        internal void SetDefaultPermissions(NamespaceDefaultPermissions permissions)
        {
            if (IsRemembered(permissions))
            {
                Remember(new StrongBox<NamespaceDefaultPermissions>(permissions));
            }
        }

        /// <summary>
        /// Remembers namespace default permissions held in a box that is shared and never
        /// changed: defaults without role entries are the same for every caller, so requests
        /// share one box instead of allocating one each.
        /// </summary>
        internal void SetDefaultPermissions(StrongBox<NamespaceDefaultPermissions> shared)
        {
            if (IsRemembered(shared.Value))
            {
                Remember(shared);
            }
        }

        /// <summary>
        /// Whether this context remembers the given defaults.
        /// </summary>
        internal bool IsRemembered(in NamespaceDefaultPermissions permissions)
        {
            return RequestType != RequestType.Unknown &&
                !(Volatile.Read(ref m_cold)?.DefaultPermissionCacheDisabled ?? false) &&
                StatusCode.IsGood(permissions.Status) &&
                permissions.Generation == NamespaceDefaultPermissionReader.Generation;
        }

        /// <summary>
        /// Stores an entry: in the field of the first namespace, else by namespace index.
        /// </summary>
        private void Remember(StrongBox<NamespaceDefaultPermissions> entry)
        {
            ushort namespaceIndex = entry.Value.NamespaceIndex;
            StrongBox<NamespaceDefaultPermissions>? first = Volatile.Read(ref m_firstDefaultPermissions);
            if (first == null)
            {
                first = Interlocked.CompareExchange(ref m_firstDefaultPermissions, entry, null);
                if (first == null)
                {
                    return;
                }
            }

            if (first.Value.NamespaceIndex == namespaceIndex)
            {
                Volatile.Write(ref m_firstDefaultPermissions, entry);
                return;
            }

            if (namespaceIndex < kDefaultPermissionSlots)
            {
                StrongBox<NamespaceDefaultPermissions>?[] slots = GetDefaultPermissionSlots(namespaceIndex);

                Volatile.Write(ref slots[namespaceIndex], entry);
                return;
            }

            ColdState cold = Cold;
            ConcurrentDictionary<ushort, StrongBox<NamespaceDefaultPermissions>>? overflow =
                Volatile.Read(ref cold.DefaultPermissionOverflow);
            if (overflow == null)
            {
                overflow = new ConcurrentDictionary<ushort, StrongBox<NamespaceDefaultPermissions>>();
                overflow = Interlocked.CompareExchange(ref cold.DefaultPermissionOverflow, overflow, null) ?? overflow;
            }

            overflow[namespaceIndex] = entry;
        }

        /// <summary>
        /// Returns a slot array that holds <paramref name="namespaceIndex"/>, sized to the
        /// highest index seen so a request over a few low namespaces allocates little. A
        /// store into an array that a concurrent grow just replaced is lost; that only costs
        /// a second read.
        /// </summary>
        private StrongBox<NamespaceDefaultPermissions>?[] GetDefaultPermissionSlots(ushort namespaceIndex)
        {
            ColdState cold = Cold;
            while (true)
            {
                StrongBox<NamespaceDefaultPermissions>?[]? slots = Volatile.Read(ref cold.DefaultPermissionSlots);
                if (slots != null && namespaceIndex < slots.Length)
                {
                    return slots;
                }

                int length = slots?.Length ?? 4;
                while (length <= namespaceIndex)
                {
                    length *= 2;
                }

                var grown = new StrongBox<NamespaceDefaultPermissions>?[Math.Min(length, kDefaultPermissionSlots)];
                if (slots != null)
                {
                    for (int ii = 0; ii < slots.Length; ii++)
                    {
                        grown[ii] = Volatile.Read(ref slots[ii]);
                    }
                }

                if (ReferenceEquals(Interlocked.CompareExchange(ref cold.DefaultPermissionSlots, grown, slots), slots))
                {
                    return grown;
                }
            }
        }

        /// <summary>
        /// Stops this context from remembering namespace defaults. Contexts that outlive a
        /// single service request, such as subscriber contexts created with a request type,
        /// call it so dynamic namespace defaults are read again on every check.
        /// </summary>
        internal void DisableDefaultPermissionCache()
        {
            ColdState cold = Cold;
            cold.DefaultPermissionCacheDisabled = true;
            Volatile.Write(ref m_firstDefaultPermissions, null);
            Volatile.Write(ref cold.DefaultPermissionSlots, null);
            Volatile.Write(ref cold.DefaultPermissionOverflow, null);
        }

        /// <summary>
        /// Releases temporary service ownership without changing the execution context.
        /// </summary>
        internal readonly struct RoutingScope : IDisposable
        {
            /// <summary>
            /// Creates a scope owning one admission to a borrowed context's routing cohort.
            /// </summary>
            internal RoutingScope(IDisposable cohortScope)
            {
                m_cohortScope = cohortScope;
            }

            /// <summary>
            /// Releases temporary ownership exactly once.
            /// </summary>
            public void Dispose()
            {
                m_cohortScope?.Dispose();
            }

            /// <summary>The idempotent admission owned by a borrowed service scope.</summary>
            private readonly IDisposable? m_cohortScope;
        }

        /// <summary>
        /// Serializes borrowed-context ownership without locking ordinary request-owned service dispatch.
        /// </summary>
        private sealed class RoutingCohort
        {
            /// <summary>
            /// Creates the ownership state for a context's first borrowed service call.
            /// </summary>
            public RoutingCohort(OperationContext context)
            {
                m_context = context;
            }

            /// <summary>
            /// Joins the current view or pins a fresh view after the previous cohort drained.
            /// </summary>
            public RoutingScope Enter(NodeManagerRoutingTable routingTable)
            {
                lock (m_lock)
                {
                    ThrowIfDisposed();
                    var scope = new CohortScope(this);
                    if (m_activeScopes == 0 && !m_contextOwned)
                    {
                        m_context.AcquireRoutingPin(routingTable, kRoutingPinTemporary);
                    }
                    m_activeScopes++;
                    Volatile.Write(ref m_context.m_routingCohort, this);
                    return new RoutingScope(scope);
                }
            }

            /// <summary>
            /// Transfers the current view to explicit context ownership without replacing it.
            /// </summary>
            public void PinRouting(NodeManagerRoutingTable routingTable)
            {
                lock (m_lock)
                {
                    ThrowIfDisposed();
                    if (!m_contextOwned)
                    {
                        if (m_activeScopes == 0)
                        {
                            m_context.AcquireRoutingPin(routingTable, kRoutingPinCohortOwned);
                        }
                        m_contextOwned = true;
                        Volatile.Write(ref m_context.m_routingPinState, kRoutingPinCohortOwned);
                    }
                }
            }

            /// <summary>
            /// Rejects new scopes and releases the epoch after any active scopes finish.
            /// </summary>
            public void DisposeContext()
            {
                lock (m_lock)
                {
                    m_disposed = true;
                    m_contextOwned = false;
                    if (m_activeScopes == 0)
                    {
                        ReleasePin();
                    }
                    else
                    {
                        Volatile.Write(ref m_context.m_routingPinState, kRoutingPinDisposedActive);
                    }
                }
            }

            /// <summary>
            /// Releases the last temporary owner without making the reusable context terminal.
            /// </summary>
            private void Exit()
            {
                lock (m_lock)
                {
                    m_activeScopes--;
                    if (m_activeScopes == 0 && !m_contextOwned)
                    {
                        ReleasePin();
                    }
                }
            }

            /// <summary>
            /// Clears the selected view and exits its epoch slot exactly once.
            /// </summary>
            private void ReleasePin()
            {
                AddressSpaceEpoch? epoch = m_context.m_routingEpoch;
                int slot = m_context.m_routingPinSlot;
                m_context.m_routingEpoch = null;
                m_context.m_routingPinSlot = -1;
                m_context.RoutingSnapshot = null;
                Volatile.Write(
                    ref m_context.m_routingPinState, m_disposed ? kRoutingPinReleased : kRoutingPinCohortIdle);
                if (epoch is not null)
                {
                    epoch.Exit(slot);
                }
            }

            /// <summary>
            /// Rejects pin acquisition after context disposal, even while old scopes still own a view.
            /// </summary>
            private void ThrowIfDisposed()
            {
                if (m_disposed)
                {
                    throw new ObjectDisposedException(nameof(OperationContext));
                }
            }

            /// <summary>
            /// Releases one cohort admission once even if a routing scope is copied or disposed twice.
            /// </summary>
            private sealed class CohortScope : IDisposable
            {
                /// <summary>
                /// Creates one service admission.
                /// </summary>
                public CohortScope(RoutingCohort cohort)
                {
                    m_cohort = cohort;
                }

                /// <inheritdoc/>
                public void Dispose()
                {
                    Interlocked.Exchange(ref m_cohort, null)?.Exit();
                }

                /// <summary>The cohort awaiting this admission's release.</summary>
                private RoutingCohort? m_cohort;
            }

            /// <summary>The context whose identity and selected view remain unchanged.</summary>
            private readonly OperationContext m_context;

            /// <summary>Serializes acquisition, explicit ownership, and scope release.</summary>
            private readonly System.Threading.Lock m_lock = new();

            /// <summary>The number of service scopes still using the selected view.</summary>
            private int m_activeScopes;

            /// <summary>Whether an explicit pin keeps the view after the last service returns.</summary>
            private bool m_contextOwned;

            /// <summary>Whether disposal forbids new admissions.</summary>
            private bool m_disposed;
        }

        /// <summary>
        /// The response byte budget: <see cref="kNoResponseBudget"/>, the bytes left plus
        /// one (negated while nothing was charged), or <see cref="kResponseBudgetExceeded"/>.
        /// </summary>
        private int m_responseBudget;

        /// <summary>
        /// The budget this context charges: its own, or the request's for a per-callback context.
        /// </summary>
        private ref int ResponseBudget => ref (m_cold?.ResponseBudgetOwner ?? this).m_responseBudget;
        private const int kNoResponseBudget = 0;
        private const int kResponseBudgetExceeded = int.MinValue;

        /// <summary>
        /// An unused budget with no bytes left, which only
        /// <see cref="StartExhaustedResponseBudget"/> starts: every other unused budget
        /// has at least one byte left.
        /// </summary>
        private const int kResponseBudgetExhausted = -1;

        private RequestManager? m_requestCompletion;
        private OperationContext? m_callbackRequest;
        private NodeManagerRoutingTable.RoutingSnapshot? m_routingSnapshot;
        private AddressSpaceEpoch? m_routingEpoch;
        private int m_routingPinSlot = -1;
        private int m_routingPinState;
        private RoutingCohort? m_routingCohort;
        private StrongBox<NamespaceDefaultPermissions>? m_firstDefaultPermissions;
        private const int kDefaultPermissionSlots = 64;

        /// <summary>
        /// The state that only some operations set, created on first use; see <see cref="ColdState"/>.
        /// </summary>
        private ColdState? m_cold;

        /// <summary>
        /// Gets the cold state, creating it on first use. Concurrent callers share one instance.
        /// </summary>
        private ColdState Cold
        {
            get
            {
                ColdState? cold = Volatile.Read(ref m_cold);
                if (cold != null)
                {
                    return cold;
                }
                cold = new ColdState();
                return Interlocked.CompareExchange(ref m_cold, cold, null) ?? cold;
            }
        }

        /// <summary>
        /// The fields of an operation context that a plain service request (Read, Write, Call,
        /// Browse on one node manager) never sets: callback, history and node-management state,
        /// session establishment details, the caches beyond the first node manager and namespace,
        /// and test hooks.
        /// </summary>
        /// <remarks>
        /// One context is created per service request; keeping these fields out of it makes it
        /// 208 instead of 336 bytes on the hot path (64-bit). The fields are read and written with the
        /// same atomic operations as when they were fields of the context.
        /// </remarks>
        private sealed class ColdState
        {
            public SessionContinuationPoints.HistoryFlow HistoryFlow;
            public NodeId ActivationTargetSessionId;
            public NodeManagerDecisionContext? PublicationDecision;
            public NodeManagerCallbackPermit? NodeManagerCallbackPermit;
            public NodeManagerReadinessScope? Readiness;

            /// <summary>The diagnostic strings, created on first use: most requests write none.</summary>
            public StringTable? StringTable;

            /// <summary>The request context whose budget a per-callback context charges.</summary>
            public OperationContext? ResponseBudgetOwner;
            public IDisposable? RequestScope;
            public IDisposable? SessionlessLease;

            /// <summary>The construction-bound null-cohort routing checkpoint.</summary>
            public Action? BeforeRoutingBootstrap;
            public SystemContextCache? SystemContextCache;

            /// <summary>The copies after the first of a request owning its routing pin, newest first.</summary>
            public SystemContextEntry? SystemContextList;
            public StrongBox<NamespaceDefaultPermissions>?[]? DefaultPermissionSlots;
            public ConcurrentDictionary<ushort, StrongBox<NamespaceDefaultPermissions>>? DefaultPermissionOverflow;
            public bool DefaultPermissionCacheDisabled;
            public bool ClientCertificateErrorAccepted;
        }
        private static uint s_lastRequestId;
        private const int kRoutingPinUnclaimed = 0;
        private const int kRoutingPinAcquiring = 1;
        private const int kRoutingPinActive = 2;
        private const int kRoutingPinReleased = 3;
        private const int kRoutingPinTemporary = 4;
        private const int kRoutingPinDisposedActive = 5;
        // Once installed, a cohort never reuses states accepted by stale null-cohort bootstrap paths.
        private const int kRoutingPinCohortIdle = 6;
        private const int kRoutingPinCohortOwned = 7;
    }

    /// <summary>
    /// The default permissions of a namespace, read from its NamespaceMetadata by
    /// <see cref="NamespaceDefaultPermissionReader"/>.
    /// </summary>
    internal readonly struct NamespaceDefaultPermissions
    {
        /// <summary>
        /// Creates a good result of the current generation; a non-default value counts as present.
        /// </summary>
        public NamespaceDefaultPermissions(
            ushort namespaceIndex,
            AccessRestrictionType defaultAccessRestrictions,
            ArrayOf<RolePermissionType> defaultRolePermissions,
            ArrayOf<RolePermissionType> defaultUserRolePermissions)
            : this(
                namespaceIndex,
                defaultAccessRestrictions,
                defaultRolePermissions,
                defaultUserRolePermissions,
                NamespaceDefaultPermissionReader.Generation)
        {
        }

        /// <summary>
        /// Creates a good result of the given generation; a non-default value counts as present.
        /// </summary>
        public NamespaceDefaultPermissions(
            ushort namespaceIndex,
            AccessRestrictionType defaultAccessRestrictions,
            ArrayOf<RolePermissionType> defaultRolePermissions,
            ArrayOf<RolePermissionType> defaultUserRolePermissions,
            long generation)
            : this(
                namespaceIndex,
                defaultAccessRestrictions,
                defaultRolePermissions,
                defaultUserRolePermissions,
                generation,
                StatusCodes.Good,
                defaultAccessRestrictions != AccessRestrictionType.None,
                !defaultRolePermissions.IsNull,
                !defaultUserRolePermissions.IsNull)
        {
        }

        /// <summary>
        /// Creates a result with explicit status and presence.
        /// </summary>
        public NamespaceDefaultPermissions(
            ushort namespaceIndex,
            AccessRestrictionType defaultAccessRestrictions,
            ArrayOf<RolePermissionType> defaultRolePermissions,
            ArrayOf<RolePermissionType> defaultUserRolePermissions,
            long generation,
            StatusCode status,
            bool hasDefaultAccessRestrictions,
            bool hasDefaultRolePermissions,
            bool hasDefaultUserRolePermissions)
        {
            NamespaceIndex = namespaceIndex;
            DefaultAccessRestrictions = defaultAccessRestrictions;
            DefaultRolePermissions = defaultRolePermissions;
            DefaultUserRolePermissions = defaultUserRolePermissions;
            Generation = generation;
            Status = status;
            HasDefaultAccessRestrictions = hasDefaultAccessRestrictions;
            HasDefaultRolePermissions = hasDefaultRolePermissions;
            HasDefaultUserRolePermissions = hasDefaultUserRolePermissions;
        }

        /// <summary>
        /// The namespace index.
        /// </summary>
        public ushort NamespaceIndex { get; }

        /// <summary>
        /// The decoded DefaultAccessRestrictions, None when absent or failed.
        /// </summary>
        public AccessRestrictionType DefaultAccessRestrictions { get; }

        /// <summary>
        /// The DefaultRolePermissions, default when absent or failed.
        /// </summary>
        public ArrayOf<RolePermissionType> DefaultRolePermissions { get; }

        /// <summary>
        /// The DefaultUserRolePermissions, default when absent or failed.
        /// </summary>
        public ArrayOf<RolePermissionType> DefaultUserRolePermissions { get; }

        /// <summary>
        /// The namespace default generation the values were read in.
        /// </summary>
        public long Generation { get; }

        /// <summary>
        /// Good, or the Bad code of a failed read/decode. A Bad status must deny the operation.
        /// </summary>
        public StatusCode Status { get; }

        /// <summary>
        /// Whether DefaultAccessRestrictions is configured (an explicit zero counts as configured).
        /// </summary>
        public bool HasDefaultAccessRestrictions { get; }

        /// <summary>
        /// Whether DefaultRolePermissions is configured (an explicit empty array counts as configured).
        /// </summary>
        public bool HasDefaultRolePermissions { get; }

        /// <summary>
        /// Whether DefaultUserRolePermissions is configured (an explicit empty array counts as configured).
        /// </summary>
        public bool HasDefaultUserRolePermissions { get; }
    }
}
