// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Stores information used while a thread is completing an operation on behalf of a client.
    /// <para>
    /// The context describes the request: its header data, Session, identity, locales,
    /// diagnostics mask and deadline. What the server keeps while it executes the request (the
    /// routing view and its pin, the response byte budget, request-tracking leases and per-request
    /// caches) is an internal <see cref="RequestExecutionState"/> held in the context.
    /// </para>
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
            m_execution.SetRoutingBootstrapCheckpoint(beforeRoutingBootstrap);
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
            m_execution.InitializeCallback(request, callbackPermit);
        }

        /// <summary>
        /// Gives one HistoryRead manager callback its own history flow, so work the callback leaves running
        /// keeps the flow of that callback instead of the one the request context holds later. Routing,
        /// admission and the response byte budget stay those of the request.
        /// </summary>
        internal OperationContext(OperationContext request, SessionContinuationPoints.HistoryFlow historyFlow)
            : this(request, request.Execution.NodeManagerCallbackPermit!)
        {
            m_execution.HistoryFlow = historyFlow;
            m_execution.ShareResponseBudget(request);
        }

        /// <summary>
        /// The context for the secure channel used to send the request.
        /// </summary>
        /// <value>The channel context.</value>
        public SecureChannelContext? ChannelContext { get; }

        /// <summary>
        /// The encoding of the response, which is that of the request: the results are
        /// charged against the response byte budget with their size in this encoding.
        /// </summary>
        internal RequestEncoding ResponseEncoding =>
            ChannelContext?.MessageEncoding ?? RequestEncoding.Binary;

        /// <summary>
        /// Whether optional values and outputs of the response may be reduced to fit the
        /// response byte budget. That needs their exact size, which is only measured for the
        /// binary encoding; the other encodings treat them as required.
        /// </summary>
        internal bool FitsOptionalResults =>
            Execution.ResponseBytesRemaining >= 0 && ResponseEncoding == RequestEncoding.Binary;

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
        /// The state the server keeps while it executes this operation: routing view and pin,
        /// response byte budget, leases, callback admission and per-request caches.
        /// </summary>
        /// <remarks>
        /// Returned by reference: use it in place (<c>context.Execution.TryChargeResponse(n)</c>)
        /// and never copy it into a local of its own.
        /// </remarks>
        internal ref RequestExecutionState Execution => ref m_execution;

        /// <summary>
        /// Passes a node-management callback's admission to a nested local operation.
        /// </summary>
        /// <param name="callbackContext">The operation context supplied to the callback.</param>
        /// <exception cref="ArgumentNullException"><paramref name="callbackContext"/> is null.</exception>
        public void InheritNodeManagerAdmission(OperationContext callbackContext)
        {
            m_execution.NodeManagerCallbackPermit = (callbackContext ??
                throw new ArgumentNullException(nameof(callbackContext))).m_execution.NodeManagerCallbackPermit;
        }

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
        public ArrayOf<string> PreferredLocales { get; internal init; }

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
        public StringTable StringTable => m_execution.GetStringTable();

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
                m_execution.Release(this);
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

        /// <summary>
        /// The slot of this context in the request table of the request manager that tracks it.
        /// </summary>
        private int m_tableSlot = RequestTable<OperationContext>.kNoSlot;

        /// <summary>
        /// The execution state; see <see cref="Execution"/>. A field, not an object, so the
        /// context of a request stays one allocation.
        /// </summary>
        private RequestExecutionState m_execution;
        private static uint s_lastRequestId;
    }
}
