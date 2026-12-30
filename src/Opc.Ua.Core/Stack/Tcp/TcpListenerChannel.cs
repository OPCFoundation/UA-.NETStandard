// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Called when a server-side <see cref="TcpListenerChannel"/>
    /// activates a new <see cref="ChannelToken"/>.
    /// </summary>
    /// <remarks>
    /// ⚠️ This delegate exposes symmetric channel keys. See remarks on <c>OnTokenActivated</c>.
    /// </remarks>
    public delegate void ListenerChannelTokenActivatedEventHandler(
        TcpListenerChannel channel,
        ChannelToken? currentToken,
        ChannelToken? previousToken);

    /// <summary>
    /// Manages the listening side of a UA TCP channel.
    /// </summary>
    public class TcpListenerChannel : UaSCUaBinaryChannel
    {
        /// <summary>
        /// Attaches the object to an existing socket.
        /// </summary>
        public TcpListenerChannel(
            string contextId,
            ITcpChannelListener listener,
            BufferManager bufferManager,
            ChannelQuotas quotas,
            ICertificateRegistry serverCertificates,
            List<EndpointDescription> endpoints,
            ITelemetryContext telemetry)
            : this(
                contextId,
                listener,
                bufferManager,
                quotas,
                serverCertificates,
                endpoints,
                telemetry,
                null)
        {
        }

        /// <summary>
        /// Attaches the object to an existing socket using the supplied
        /// <see cref="TimeProvider"/> for activity tracking.
        /// </summary>
        public TcpListenerChannel(
            string contextId,
            ITcpChannelListener listener,
            BufferManager bufferManager,
            ChannelQuotas quotas,
            ICertificateRegistry serverCertificates,
            List<EndpointDescription> endpoints,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider)
            : base(
                contextId,
                bufferManager,
                quotas,
                serverCertificates,
                endpoints,
                MessageSecurityMode.None,
                SecurityPolicies.None,
                telemetry,
                timeProvider)
        {
            m_logger = telemetry.CreateLogger<TcpListenerChannel>();
            Listener = listener;

            // Bridge the base channel's token-activated callback to the
            // public event so external diagnostic taps can observe token
            // transitions without needing to subclass.
            TokenActivatedCallback = (current, previous)
                => m_tokenActivated?.Invoke(this, current, previous);

            quotas.MessageAssemblyScheduler.Register(this, TimeProvider, quotas.MessageAssemblyLifetime);
        }

        /// <summary>
        /// Raised when the channel activates a new <see cref="ChannelToken"/>
        /// (initial activation, renewal or final close). The handler is
        /// invoked with the newly active token and the previously active
        /// token, both of which may be <c>null</c>. The token's derived
        /// signing and encrypting key material is intentionally
        /// <see langword="internal"/> on <see cref="ChannelToken"/>; tools
        /// that need offline decryption capture it through a separate
        /// stack-level diagnostics API.
        /// </summary>
        /// <remarks>
        /// <para>
        /// ⚠️ Registering a handler grants the consumer full access to the
        /// symmetric channel keys carried by the activated <see cref="ChannelToken"/>
        /// — signing key, encryption key, IV, and nonces. This is a key-disclosure
        /// surface intended only for in-process diagnostic bindings (for example,
        /// the <c>Opc.Ua.Pcap</c> capture binding).
        /// </para>
        /// <para>
        /// All non-diagnostic consumers MUST instead inject an
        /// <c>IFrameCaptureSink</c> through the binding registry, which carries
        /// the same audit semantics. Operations triggered through this event
        /// must be recorded through <c>IPcapAuditSink</c> (or equivalent) so
        /// key access remains observable.
        /// </para>
        /// </remarks>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public event ListenerChannelTokenActivatedEventHandler? OnTokenActivated
        {
            add => m_tokenActivated += value;
            remove => m_tokenActivated -= value;
        }

        /// <summary>
        /// An overrideable version of the Dispose.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Volatile.Write(ref m_disposed, 1);
                Volatile.Write(ref m_peerCertificateChain, null);
                Quotas.MessageAssemblyScheduler.Unregister(this, TimeProvider);
                CancelPendingRequests();
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// The channel name used in trace output.
        /// </summary>
        public virtual string ChannelName => "TCPLISTENERCHANNEL";

        /// <summary>
        /// The TCP channel listener.
        /// </summary>
        protected ITcpChannelListener Listener { get; }

        /// <summary>
        /// Optional decorator applied to the byte transport when the channel
        /// is attached to an accepted socket. Set by the listener from
        /// <see cref="TransportListenerSettings.AcceptedTransportDecorator"/>
        /// so an in-process capture binding can wrap the transport. When
        /// <c>null</c> (the default) the transport is used unchanged.
        /// </summary>
        internal Func<IUaSCByteTransport, IUaSCByteTransport>? TransportDecorator { get; set; }

        /// <summary>
        /// Sets the callback used to receive notifications of new events.
        /// </summary>
        /// <remarks>
        /// Deliberately takes no lock. The listener calls this from the
        /// reverse-hello completion callback, which the channel invokes inline
        /// while it holds the gate, so taking the gate here would deadlock. A
        /// single delegate field needs no more than a volatile write.
        /// </remarks>
        public void SetRequestReceivedCallback(TcpChannelRequestEventHandler callback)
        {
            RequestReceived = callback;
        }

        /// <summary>
        /// Sets the callback used to raise channel audit events.
        /// </summary>
        /// <inheritdoc cref="SetRequestReceivedCallback" path="/remarks"/>
        public void SetReportOpenSecureChannelAuditCallback(
            ReportAuditOpenSecureChannelEventHandler callback)
        {
            ReportAuditOpenSecureChannelEvent = callback;
        }

        /// <summary>
        /// Sets the callback used to raise channel audit events.
        /// </summary>
        /// <inheritdoc cref="SetRequestReceivedCallback" path="/remarks"/>
        public void SetReportCloseSecureChannelAuditCallback(
            ReportAuditCloseSecureChannelEventHandler callback)
        {
            ReportAuditCloseSecureChannelEvent = callback;
        }

        /// <summary>
        /// Sets the callback used to raise channel audit events.
        /// </summary>
        /// <inheritdoc cref="SetRequestReceivedCallback" path="/remarks"/>
        public void SetReportCertificateAuditCallback(ReportAuditCertificateEventHandler callback)
        {
            ReportAuditCertificateEvent = callback;
        }

        /// <summary>
        /// Attaches the channel to an existing socket.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="socket"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException"></exception>
        public void Attach(uint channelId, Socket socket)
        {
            using (Gate.Enter())
            {
                AttachCore(channelId, socket);
            }
        }

        /// <summary>
        /// Wraps an accepted socket in its decorated byte transport and releases both wrappers if attachment fails.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="socket"/> is <c>null</c>.</exception>
        internal void AttachCore(
            uint channelId,
            Socket socket,
            UaScConnectionAdmission.Lease? admission = null)
        {
            if (socket == null)
            {
                throw new ArgumentNullException(nameof(socket));
            }
            TcpByteTransport? socketTransport = new(socket, BufferManager, ReceiveBufferSize, Telemetry);
            IUaSCByteTransport? transport = null;
            try
            {
                transport = TransportDecorator?.Invoke(socketTransport) ?? socketTransport;
                if (admission != null)
                {
                    admission.Attach(transport);
                    transport = admission;
                }
                AttachCore(channelId, transport);
                transport = null;
                socketTransport = null;
            }
            finally
            {
                if (!ReferenceEquals(transport, socketTransport))
                {
                    transport?.Close();
                }
                socketTransport?.Dispose();
            }
        }

        /// <summary>
        /// Attaches the channel to an existing byte transport (TCP, WebSocket,
        /// or any other <see cref="IUaSCByteTransport"/> implementation) and
        /// starts the channel's receive loop.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="transport"/> is <c>null</c>.</exception>
        /// <exception cref="InvalidOperationException"></exception>
        public void Attach(uint channelId, IUaSCByteTransport transport)
        {
            if (transport == null)
            {
                throw new ArgumentNullException(nameof(transport));
            }

            using (Gate.Enter())
            {
                AttachCore(channelId, transport);
            }
        }

        /// <summary>
        /// Installs a transport on an undisposed channel and starts receiving its messages.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        /// <exception cref="InvalidOperationException"></exception>
        private void AttachCore(uint channelId, IUaSCByteTransport transport)
        {
            if (Volatile.Read(ref m_disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(TcpListenerChannel));
            }
            if (Transport != null)
            {
                throw new InvalidOperationException("Channel is already attached to a transport.");
            }
            ChannelId = channelId;
            State = TcpChannelState.Connecting;
            Transport = transport;
            if (Volatile.Read(ref m_disposed) != 0)
            {
                DetachTransportForHandoff()?.Close();
                throw new ObjectDisposedException(nameof(TcpListenerChannel));
            }
            m_logger.TcpListenChannelLog0(ChannelName, transport.RemoteEndpoint, ChannelId);
            StartReceiveLoop();
        }

        /// <summary>
        /// Whether chunks of an unfinished message are waiting on the channel.
        /// Admission reclaim tries channels without one first.
        /// </summary>
        internal bool HoldsPartialMessage => HasPartialMessage;

        /// <summary>
        /// How long outstanding response writes keep a channel without a session from
        /// being reclaimed for admission.
        /// </summary>
        /// <remarks>
        /// Long enough to deliver a discovery response over a slow link; a peer that
        /// needs longer while the server is out of channel slots connects again.
        /// </remarks>
        internal static readonly TimeSpan SessionlessWriteGrace = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Closes an unused channel to make room for admission unless it is disposed, closing, or serving a session.
        /// </summary>
        /// <remarks>
        /// An unfinished message does not protect a channel that serves no session
        /// (Part 4 §5.6.2.1 closes the oldest SecureChannel that has no Session).
        /// Otherwise a peer without credentials could pin every channel slot by
        /// trickling chunks of messages it never finishes. Callers try channels
        /// without an unfinished message first (<see cref="HoldsPartialMessage"/>).
        /// <para>
        /// A response still being written protects such a channel only for
        /// <see cref="SessionlessWriteGrace"/>. The peer decides how fast it reads,
        /// so it could otherwise keep one response outstanding on every channel by
        /// reading slowly, and hold every slot without a credential.
        /// </para>
        /// <para>
        /// A handshake protects its channel only while it makes progress. A peer that
        /// connects and then sends nothing, or stops after its Hello, has no message
        /// being processed; once it has kept the server waiting for longer than
        /// <see cref="HandshakeStallGrace"/> the channel may be closed for another
        /// connection. Otherwise silent connections could hold every slot until the
        /// handshake deadline and be reopened when it closes them.
        /// </para>
        /// </remarks>
        internal bool TryIdleCleanupForAdmission()
        {
            using (Gate.Enter())
            {
                if (Volatile.Read(ref m_disposed) != 0 ||
                    UsedBySession ||
                    !(State is TcpChannelState.Open or TcpChannelState.Faulted ||
                        (State == TcpChannelState.Connecting && IsReclaimableWhileConnecting) ||
                        (State is TcpChannelState.Connecting or TcpChannelState.Opening &&
                            ReclaimsStalledHandshake &&
                            IsStalledHandshake)))
                {
                    return false;
                }
                lock (m_pendingRequestLock)
                {
                    if (m_pendingServiceRequests != 0 ||
                        (HasPendingWrites && GetPendingWriteAge() <= SessionlessWriteGrace))
                    {
                        return false;
                    }
                    State = TcpChannelState.Closing;
                }
            }
            OnCleanup(new ServiceResult(
                StatusCodes.BadNoCommunication,
                LocalizedText.From("Channel closed due to inactivity.")));
            return true;
        }

        /// <summary>
        /// How long a peer may keep the server waiting for the next message of its
        /// handshake before the channel can be reclaimed for admission.
        /// </summary>
        /// <remarks>
        /// A client sends its Hello with the connection and its OpenSecureChannel
        /// request as soon as the Acknowledge arrives, so a round trip is all an
        /// honest peer needs. Holding every slot now takes a full set of new
        /// connections each interval, which the connection rate limit does not admit.
        /// </remarks>
        internal static readonly TimeSpan HandshakeStallGrace = TimeSpan.FromSeconds(1);

        /// <summary>
        /// Whether the peer has kept the handshake waiting for longer than
        /// <see cref="HandshakeStallGrace"/>. A message being processed is tracked as
        /// a pending request and protects the channel on its own.
        /// </summary>
        private bool IsStalledHandshake => GetElapsedSinceLastActive() > HandshakeStallGrace;

        /// <summary>
        /// Whether a handshake the peer left waiting may be closed for admission.
        /// False unless the next handshake message is the peer's to send: a channel
        /// that waits for this side, such as a reverse connection being handed to
        /// its client, is not stalled by its peer.
        /// </summary>
        private protected virtual bool ReclaimsStalledHandshake => false;

        /// <summary>
        /// Whether a channel that is still connecting may be closed to make room for
        /// admission. A handshake in progress is entitled to make progress, so this is
        /// false unless the channel has received nothing that starts its handshake.
        /// Evaluated under <see cref="UaSCUaBinaryChannel.Gate"/>.
        /// </summary>
        private protected virtual bool IsReclaimableWhileConnecting => false;

        /// <summary>
        /// How long the requests of a channel that lost its transport keep running for a reconnect.
        /// </summary>
        /// <remarks>
        /// A client that reconnects within it receives the responses on the new transport. A client
        /// that is gone (it dropped its socket without closing its Session) no longer holds server
        /// workers and queue slots with requests nobody reads.
        /// </remarks>
        internal static TimeSpan FaultedRequestGracePeriod { get; set; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Cancelled once the listener drops the channel (closed by the client, closed after a fault
        /// or disposed), or once the channel lost its transport and was not reconnected within
        /// <see cref="FaultedRequestGracePeriod"/>. Queued and running requests of the channel observe
        /// it, so the work of a client that abandoned its channel without closing its Session does not
        /// keep holding server capacity. A reconnect after the cancellation starts a new token.
        /// </summary>
        internal CancellationToken RequestCancellationToken => m_requestCancellation.Token;

        /// <summary>
        /// Cancels <see cref="RequestCancellationToken"/> once, on the thread pool: the callers may hold
        /// the channel gate, which the cancellation callbacks (completing queued requests) must not run under.
        /// </summary>
        private void CancelPendingRequests()
        {
            Interlocked.Exchange(ref m_faultedRequestTimer, null)?.Dispose();
            if (Interlocked.Exchange(ref m_requestsCancelled, 1) != 0)
            {
                return;
            }
            ThreadPool.UnsafeQueueUserWorkItem(
                static state =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Cancel();
                    }
                    catch (AggregateException)
                    {
                        // a request's callback failed; that request completes on its own
                    }
                },
                m_requestCancellation);
        }

        /// <summary>
        /// Cancels the requests of a channel that lost its transport unless it is reconnected
        /// within <see cref="FaultedRequestGracePeriod"/>. Called with the gate held.
        /// </summary>
        internal void ScheduleFaultedRequestCancellation()
        {
            if (Volatile.Read(ref m_requestsCancelled) != 0 || m_faultedRequestTimer != null)
            {
                return;
            }
            // a callback of an earlier fault may still wait for the gate after a reconnect:
            // only the callback of the current fault's timer may cancel
            long generation = ++m_faultedRequestGeneration;
            ITimer timer = TimeProvider.CreateTimer(
                _ => OnFaultedRequestGraceElapsed(generation),
                null,
                FaultedRequestGracePeriod,
                Timeout.InfiniteTimeSpan);
            Interlocked.Exchange(ref m_faultedRequestTimer, timer)?.Dispose();
        }

        /// <summary>
        /// The grace period of the fault numbered <paramref name="generation"/> ended: cancels
        /// the requests if that is still the current fault and the channel is still faulted.
        /// </summary>
        internal void OnFaultedRequestGraceElapsed(long generation)
        {
            using (Gate.Enter())
            {
                if (generation != m_faultedRequestGeneration || State != TcpChannelState.Faulted)
                {
                    return;
                }
                CancelPendingRequests();
            }
        }

        /// <summary>
        /// The number of the current fault's grace timer; a stale timer callback carries an older number.
        /// </summary>
        internal long FaultedRequestGeneration
        {
            get
            {
                using (Gate.Enter())
                {
                    return m_faultedRequestGeneration;
                }
            }
        }

        /// <summary>
        /// Keeps the requests of a channel that reconnected running, and gives the reconnected
        /// channel a new request token if the grace period already cancelled the old one.
        /// Called with the gate held, once the channel is open again.
        /// </summary>
        internal void OnRequestTransportReconnected()
        {
            Interlocked.Exchange(ref m_faultedRequestTimer, null)?.Dispose();
            if (Volatile.Read(ref m_requestsCancelled) != 0 && Volatile.Read(ref m_disposed) == 0)
            {
                m_requestCancellation = new CancellationTokenSource();
                Volatile.Write(ref m_requestsCancelled, 0);
            }
        }

        /// <summary>
        /// Keeps a decoded sessionless request classified as in-use through dispatch and asynchronous processing.
        /// </summary>
        internal PendingRequestScope TrackPendingRequest()
        {
            // Cleanup claims Closing under the same lock. A request that starts after the claim
            // is rejected when it acquires the channel gate.
            lock (m_pendingRequestLock)
            {
                m_pendingServiceRequests++;
            }
            return new PendingRequestScope(this);
        }

        /// <summary>
        /// Claims an inactive channel for cleanup only if no request or response write is in progress.
        /// </summary>
        internal bool TryIdleCleanupForInactivity(int lifetime)
        {
            using (Gate.Enter())
            {
                if (Volatile.Read(ref m_disposed) != 0 ||
                    State is not (TcpChannelState.Open or TcpChannelState.Connecting or
                        TcpChannelState.Opening or TcpChannelState.Faulted) ||
                    ElapsedSinceLastActiveTime <= lifetime)
                {
                    return false;
                }
                lock (m_pendingRequestLock)
                {
                    if (m_pendingServiceRequests != 0 || HasPendingWrites)
                    {
                        return false;
                    }
                    State = TcpChannelState.Closing;
                }
            }
            OnCleanup(new ServiceResult(
                StatusCodes.BadNoCommunication,
                LocalizedText.From("Channel closed due to inactivity.")));
            return true;
        }

        /// <summary>
        /// The secure channel context of a request received on the channel.
        /// </summary>
        /// <remarks>
        /// The context holds only values of the channel that stay the same for the life of a
        /// security token, so the requests of a token share one context. Every input is
        /// compared by reference on each call: a renewed token (a new thumbprint, a rotated
        /// certificate) or a transport that reconnected to the channel gets a new context.
        /// </remarks>
        internal SecureChannelContext GetRequestContext()
        {
            string channelId = GlobalChannelId;
            EndpointDescription? endpoint = EndpointDescription;
            byte[]? clientCertificate = ClientCertificateRawData;
            byte[]? serverCertificate = ServerCertificateRawData;
            byte[]? thumbprint = ChannelThumbprint;
            IUaSCByteTransport? transport = Transport;
            int maxResponseMessageSize = MaxResponseMessageSize;
            int maxResponseChunkCount = MaxResponseChunkCount;
            if (maxResponseChunkCount > 0)
            {
                long capacity = (long)maxResponseChunkCount * GetSymmetricPayloadSize(SendBufferSize);
                maxResponseMessageSize = (int)Math.Min(
                    capacity, maxResponseMessageSize > 0 ? maxResponseMessageSize : int.MaxValue);
            }

            RequestContext? cached = Volatile.Read(ref m_requestContext);
            if (cached != null &&
                ReferenceEquals(cached.ChannelId, channelId) &&
                ReferenceEquals(cached.Endpoint, endpoint) &&
                ReferenceEquals(cached.ClientCertificate, clientCertificate) &&
                ReferenceEquals(cached.ServerCertificate, serverCertificate) &&
                ReferenceEquals(cached.Thumbprint, thumbprint) &&
                ReferenceEquals(cached.Transport, transport) &&
                cached.Context.MaxResponseMessageSize == maxResponseMessageSize)
            {
                return cached.Context;
            }

            var context = new SecureChannelContext(
                channelId,
                endpoint,
                RequestEncoding.Binary,
                clientCertificate,
                serverCertificate,
                thumbprint,
                (transport?.RemoteEndpoint as IPEndPoint)?.Address)
            {
                MaxResponseMessageSize = maxResponseMessageSize
            };
            Volatile.Write(ref m_requestContext, new RequestContext(
                context, channelId, endpoint, clientCertificate, serverCertificate, thumbprint, transport));
            return context;
        }

        /// <summary>
        /// A secure channel context with the channel values it was created from.
        /// </summary>
        private sealed record RequestContext(
            SecureChannelContext Context,
            string ChannelId,
            EndpointDescription? Endpoint,
            byte[]? ClientCertificate,
            byte[]? ServerCertificate,
            byte[]? Thumbprint,
            IUaSCByteTransport? Transport);

        private RequestContext? m_requestContext;

        /// <summary>
        /// Clean up an Opening or Open channel that has been idle for too long.
        /// </summary>
        public void IdleCleanup()
        {
            TcpChannelState state;

            using (Gate.Enter())
            {
                state = State;
                if (state is TcpChannelState.Open or TcpChannelState.Connecting)
                {
                    state = State = TcpChannelState.Closing;
                }
            }

            if (state is TcpChannelState.Closing or TcpChannelState.Opening or TcpChannelState.Faulted)
            {
                OnCleanup(new ServiceResult(
                    StatusCodes.BadNoCommunication,
                    LocalizedText.From("Channel closed due to inactivity.")));
            }
        }

        /// <summary>
        /// The time in milliseconds elapsed since the channel received or sent messages
        /// or received a keep alive.
        /// </summary>
        public int ElapsedSinceLastActiveTime
        {
            get
            {
                long ms = (long)GetElapsedSinceLastActive().TotalMilliseconds;
                return (int)Math.Min(int.MaxValue, Math.Max(0, ms));
            }
        }

        /// <summary>
        /// Gets whether at least one active session is using the channel.
        /// </summary>
        /// <remarks>
        /// Managed servers use distinct committed session bindings. Without a provider this
        /// falls back to legacy response-count hints, not authoritative live membership.
        /// </remarks>
        public bool UsedBySession =>
            Quotas.SessionBindingProvider?.HasSession(GlobalChannelId) ??
            (Volatile.Read(ref m_sessionCount) > 0);

        /// <inheritdoc/>
        private protected override bool ServesActivatedSession => UsedBySession;

        /// <summary>
        /// Records an active session on the channel.
        /// </summary>
        protected void AddSession()
        {
            Interlocked.Increment(ref m_sessionCount);
        }

        /// <summary>
        /// Records a closed session on the channel.
        /// </summary>
        protected void RemoveSession()
        {
            int sessionCount;
            do
            {
                sessionCount = Volatile.Read(ref m_sessionCount);
                if (sessionCount == 0)
                {
                    return;
                }
            } while (Interlocked.CompareExchange(ref m_sessionCount, sessionCount - 1, sessionCount) !=
                sessionCount);
        }

        /// <summary>
        /// Force-closes the channel if it was negotiated against the
        /// server certificate identified by <paramref name="oldThumbprint"/>.
        /// Implements the channel-cut step required by OPC UA Part 12
        /// §7.10.9 (ApplyChanges → force renegotiate affected
        /// SecureChannels). The listener socket is unaffected — only the
        /// per-channel TCP connection is torn down so the client's
        /// reconnect logic can transfer the Session over a fresh
        /// SecureChannel.
        /// </summary>
        /// <param name="oldThumbprint">
        /// The thumbprint of the previously-active server application
        /// certificate. Compared case-insensitively against the channel's
        /// own <see cref="UaSCUaBinaryChannel.ServerCertificate"/>
        /// thumbprint.
        /// </param>
        /// <param name="globalChannelId">
        /// On <c>true</c> return, the
        /// <see cref="UaSCUaBinaryChannel.GlobalChannelId"/> of the
        /// channel that was just closed; otherwise <c>null</c>.
        /// </param>
        /// <returns>
        /// <c>true</c> when the channel matched and was closed;
        /// <c>false</c> when the channel's server certificate does not
        /// match or is the one the server presents for the security policy of
        /// the channel now, the channel is already closed/faulted, or there is no
        /// negotiated server certificate (e.g. a SecurityPolicy.None
        /// channel).
        /// </returns>
        internal bool TryCloseForCertificateRotation(
            string oldThumbprint,
            out string? globalChannelId)
        {
            globalChannelId = null;
            if (string.IsNullOrEmpty(oldThumbprint))
            {
                return false;
            }

            using (Gate.Enter())
            {
                if (State is TcpChannelState.Closed or TcpChannelState.Faulted)
                {
                    return false;
                }

                string? currentThumbprint = ServerCertificate?.Thumbprint;
                if (string.IsNullOrEmpty(currentThumbprint) ||
                    !string.Equals(currentThumbprint, oldThumbprint, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // The certificate may be current again, or still be current for
                // the security policy of this channel (another certificate slot
                // was rotated). A new channel would then get the same one. The
                // registry of the channel reads the one the listener uses now, also
                // when it was replaced while this call waited for the gate.
                using (CertificateEntry? current = ServerCertificates?
                    .AcquireApplicationCertificateBySecurityPolicy(SecurityPolicyUri))
                {
                    if (string.Equals(
                        current?.Certificate.Thumbprint,
                        currentThumbprint,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                globalChannelId = GlobalChannelId;
                m_logger.TcpListenChannelLog1(ChannelName, ChannelId, oldThumbprint);

                var reason = ServiceResult.Create(
                    StatusCodes.BadCertificateInvalid,
                    "Server certificate rotated. Renegotiate the SecureChannel.");

                if (Transport != null)
                {
                    try
                    {
                        SendErrorMessage(reason);
                    }
                    catch
                    {
                        // Best-effort — the goal is to close the channel
                        // even if the error message cannot be flushed.
                    }
                }

                ChannelFaulted();
                NotifyMonitors(reason, true);
                return true;
            }
        }

        /// <summary>
        /// Returns an independent public-key copy of the channel's
        /// negotiated client (peer) certificate for re-validation against an
        /// updated TrustList, or <see langword="null"/> when the channel has
        /// no client certificate (for example a
        /// <see cref="SecurityPolicies.None"/> channel) or is already
        /// closed/faulted. The returned reference is owned by the caller,
        /// which must dispose it. Snapshotting under the channel gate avoids
        /// racing the channel's own disposal of its live client certificate.
        /// </summary>
        internal Certificate? SnapshotClientCertificateForRevalidation()
        {
            using (Gate.Enter())
            {
                if (State is TcpChannelState.Closed or TcpChannelState.Faulted)
                {
                    return null;
                }

                byte[]? rawData = ClientCertificate?.RawData;
                if (rawData == null || rawData.Length == 0)
                {
                    return null;
                }

                return Certificate.FromRawData(rawData);
            }
        }

        /// <summary>
        /// Returns an owned snapshot of the peer chain for trust revalidation.
        /// </summary>
        internal CertificateCollection? SnapshotClientCertificateChainForRevalidation()
        {
            using (Gate.Enter())
            {
                if (Volatile.Read(ref m_disposed) != 0 ||
                    State is TcpChannelState.Closed or TcpChannelState.Faulted)
                {
                    return null;
                }
                byte[]? chain = Volatile.Read(ref m_peerCertificateChain);
                if (chain is { Length: > 0 })
                {
                    return Utils.ParseCertificateChainBlob(chain, Telemetry);
                }
                byte[]? leaf = ClientCertificate?.RawData;
                return leaf == null ? null : Utils.ParseCertificateChainBlob(leaf, Telemetry);
            }
        }

        /// <summary>
        /// Retains immutable public certificate data without borrowing native
        /// handles from the OPN decoder or the channel's disposal path.
        /// </summary>
        internal void RetainPeerCertificateChain(ByteString chain)
        {
            Volatile.Write(ref m_peerCertificateChain, chain.ToArray());
            if (Volatile.Read(ref m_disposed) != 0)
            {
                Volatile.Write(ref m_peerCertificateChain, null);
            }
        }

        /// <summary>
        /// Force-closes the channel because its negotiated client (peer)
        /// certificate is no longer trusted after a committed TrustList
        /// change. Implements the peer-trust channel-cut step required by
        /// OPC UA Part 12 §7.10.9 (ApplyChanges → force renegotiate affected
        /// SecureChannels). The listener socket is unaffected — only the
        /// per-channel TCP connection is torn down so the peer re-negotiates
        /// and is re-validated against the updated TrustList.
        /// </summary>
        /// <param name="globalChannelId">
        /// On <c>true</c> return, the
        /// <see cref="UaSCUaBinaryChannel.GlobalChannelId"/> of the channel
        /// that was just closed; otherwise <c>null</c>.
        /// </param>
        /// <returns>
        /// <c>true</c> when the channel was closed; <c>false</c> when it was
        /// already closed or faulted.
        /// </returns>
        internal bool CloseForUntrustedPeerCertificate(out string? globalChannelId)
        {
            globalChannelId = null;

            using (Gate.Enter())
            {
                if (State is TcpChannelState.Closed or TcpChannelState.Faulted)
                {
                    return false;
                }

                globalChannelId = GlobalChannelId;
                m_logger.TcpListenChannelLog9(ChannelName, ChannelId);

                var reason = ServiceResult.Create(
                    StatusCodes.BadCertificateUntrusted,
                    "Peer certificate is no longer trusted. Renegotiate the SecureChannel.");

                if (Transport != null)
                {
                    try
                    {
                        SendErrorMessage(reason);
                    }
                    catch
                    {
                        // Best-effort — the goal is to close the channel
                        // even if the error message cannot be flushed.
                    }
                }

                ChannelFaulted();
                NotifyMonitors(reason, true);
                return true;
            }
        }

        /// <summary>
        /// Handles a socket error.
        /// </summary>
        /// <remarks>
        /// Called without the gate held, so both branches take it. The close
        /// must be guarded: it moves the channel to <see cref="TcpChannelState.Closed"/>
        /// and notifies the listener, and letting that race an in-flight request
        /// on the same channel leaves the session it belongs to behind.
        /// </remarks>
        protected override void HandleSocketError(ServiceResult result)
        {
            // channel fault.
            if (ServiceResult.IsBad(result))
            {
                ForceChannelFault(result);
                return;
            }

            // gracefully shutdown the channel.
            using (Gate.Enter())
            {
                ChannelClosed();
            }
        }

        /// <summary>
        /// Applies a receive failure or clean closure only while the reporting transport is still attached.
        /// </summary>
        private protected override void OnTransportError(
            IUaSCByteTransport transport,
            ServiceResult result,
            CancellationToken ct)
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(Transport, transport))
            {
                return;
            }
            using (Gate.Enter())
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(Transport, transport))
                {
                    return;
                }
                if (ServiceResult.IsBad(result))
                {
                    ForceChannelFaultCore(result);
                }
                else
                {
                    ChannelClosed();
                }
            }
        }

        /// <summary>
        /// Forces the channel into a faulted state as a result of a fatal error.
        /// </summary>
        protected void ForceChannelFault(StatusCode statusCode, string format, params object[] args)
        {
            ForceChannelFault(ServiceResult.Create(statusCode, format, args));

            if (m_logger.IsEnabled(LogLevel.Error))
            {
                m_logger.TcpListenChannelLog2(ChannelId, Utils.Format(format, args));
            }
        }

        /// <summary>
        /// Forces the channel into a faulted state as a result of a fatal error,
        /// without taking the gate.
        /// </summary>
        /// <remarks>
        /// For callers that already hold it. See
        /// <see cref="ForceChannelFaultCore(ServiceResult)"/>.
        /// </remarks>
        private protected void ForceChannelFaultCore(
            StatusCode statusCode,
            string format,
            params object[] args)
        {
            ForceChannelFaultCore(ServiceResult.Create(statusCode, format, args));

            if (m_logger.IsEnabled(LogLevel.Error))
            {
                m_logger.TcpListenChannelLog2(ChannelId, Utils.Format(format, args));
            }
        }

        /// <summary>
        /// Forces the channel into a faulted state as a result of a fatal error.
        /// </summary>
        protected void ForceChannelFault(
            Exception exception,
            StatusCode defaultCode,
            string format,
            params object[] args)
        {
            ForceChannelFault(ServiceResult.Create(exception, defaultCode, format, args));

            if (m_logger.IsEnabled(LogLevel.Error))
            {
                m_logger.TcpListenChannelLog3(exception, ChannelId, Utils.Format(format, args));
            }
        }

        /// <summary>
        /// Forces the channel into a faulted state as a result of a fatal error,
        /// without taking the gate.
        /// </summary>
        /// <remarks>
        /// For callers that already hold it. See
        /// <see cref="ForceChannelFaultCore(ServiceResult)"/>.
        /// </remarks>
        private protected void ForceChannelFaultCore(
            Exception exception,
            StatusCode defaultCode,
            string format,
            params object[] args)
        {
            ForceChannelFaultCore(ServiceResult.Create(exception, defaultCode, format, args));

            if (m_logger.IsEnabled(LogLevel.Error))
            {
                m_logger.TcpListenChannelLog3(exception, ChannelId, Utils.Format(format, args));
            }
        }

        /// <summary>
        /// Forces the channel into a faulted state as a result of a fatal error.
        /// </summary>
        protected void ForceChannelFault(ServiceResult reason)
        {
            using (Gate.Enter())
            {
                ForceChannelFaultCore(reason);
            }
        }

        /// <summary>
        /// Forces the channel into a faulted state as a result of a fatal error,
        /// without taking the gate.
        /// </summary>
        /// <param name="reason">Why the channel faulted.</param>
        /// <remarks>
        /// The gate is not re-entrant, so a caller that already holds it — every
        /// message dispatch path does — must call this rather than
        /// <see cref="ForceChannelFault(ServiceResult)"/>.
        /// </remarks>
        private protected void ForceChannelFaultCore(ServiceResult reason)
        {
            CompleteReverseHello(new ServiceResultException(reason));
            TakeSavedChunks().Release(BufferManager, nameof(ForceChannelFaultCore));

            bool resourceLimitReached = reason.StatusCode == StatusCodes.BadTcpNotEnoughResources;
            if (State == TcpChannelState.Faulted && !resourceLimitReached)
            {
                return;
            }

            bool close = resourceLimitReached;
            if (State is not TcpChannelState.Connecting and not TcpChannelState.Opening)
            {
                EndPoint? remoteEndpoint = Transport?.RemoteEndpoint;
                if (remoteEndpoint != null)
                {
                    m_logger.TcpListenChannelLog4(
                        ChannelName,
                        remoteEndpoint,
                        CurrentToken != null ? CurrentToken.ChannelId : 0,
                        CurrentToken != null ? CurrentToken.TokenId : 0,
                        reason);
                }
            }
            else
            {
                // Close immediately if the client never got out of connecting or opening state
                close = true;
            }

            // Do not reveal by the response time which check the message failed
            // (OPC 10000-2 §6.3). Nothing waits here: the send and the close do.
            if (Transport is { } delayedTransport &&
                !resourceLimitReached &&
                (m_responseRequired || (close && IsInvalidFrame(reason.StatusCode))))
            {
                SetErrorDelay(Quotas.TransportErrorDelay?.TryBegin(delayedTransport, close));
            }

            // send error and close response.
            if (Transport != null && m_responseRequired && !resourceLimitReached)
            {
                try
                {
                    SendErrorMessage(reason);
                }
                catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadTcpNotEnoughResources)
                {
                    HandleMessageProcessingError(e.Result);
                    CancelErrorDelay();
                    close = true;
                    resourceLimitReached = true;
                }
                catch
                {
                    CancelErrorDelay();
                    throw;
                }
            }

            State = TcpChannelState.Faulted;
            m_responseRequired = false;
            if (!close)
            {
                // kept for a reconnect: its requests keep running for a while only
                ScheduleFaultedRequestCancellation();
            }

            if (close)
            {
                // mark the RemoteAddress as potential problematic if Basic128Rsa15
                if (SecurityPolicyUri == SecurityPolicies.Basic128Rsa15 &&
                    (reason.StatusCode == StatusCodes.BadSecurityChecksFailed ||
                        reason.StatusCode == StatusCodes.BadTcpMessageTypeInvalid))
                {
                    var tcpTransportListener = Listener as TcpTransportListener;
                    if (Transport?.RemoteEndpoint is IPEndPoint ipEndpoint)
                    {
                        tcpTransportListener?.MarkAsPotentialProblematic(ipEndpoint.Address);
                    }
                }

                // close channel immediately.
                ChannelFaulted(resourceLimitReached ? TcpChannelState.Closed : TcpChannelState.Faulted);
            }

            // notify any monitors.
            NotifyMonitors(reason, close);
        }

        /// <summary>
        /// Whether the transport rejected the bytes the peer sent, as opposed to a
        /// connection that was closed or failed.
        /// </summary>
        private static bool IsInvalidFrame(StatusCode statusCode)
        {
            return statusCode == StatusCodes.BadTcpMessageTypeInvalid ||
                statusCode == StatusCodes.BadTcpMessageTooLarge;
        }

        /// <summary>
        /// Reclaims incomplete messages even when the hosting listener has no inactivity sweep.
        /// </summary>
        internal void CheckMessageAssemblyTimeout()
        {
            if (Volatile.Read(ref m_disposed) != 0 ||
                !HasExpiredPartialMessage ||
                Interlocked.CompareExchange(ref m_messageCleanupPending, 1, 0) != 0)
            {
                return;
            }
            if (!BackgroundWork.Run(nameof(CleanupExpiredMessageAsync), CleanupExpiredMessageAsync))
            {
                Volatile.Write(ref m_messageCleanupPending, 0);
            }
        }

        private async ValueTask CleanupExpiredMessageAsync(CancellationToken ct)
        {
            try
            {
                using (await Gate.EnterAsync(ct).ConfigureAwait(false))
                {
                    if (Volatile.Read(ref m_disposed) != 0 || !HasExpiredPartialMessage)
                    {
                        return;
                    }
                    var reason = new ServiceResult(
                        StatusCodes.BadTimeout,
                        LocalizedText.From("Incomplete message exceeded its assembly deadline."));
                    try
                    {
                        if (Transport != null)
                        {
                            SendErrorMessage(reason);
                        }
                    }
                    catch (Exception ex)
                    {
                        m_logger.UaSCChannelTerminalWriteFailed(ex, ChannelId);
                    }
                    finally
                    {
                        if (State is TcpChannelState.Open or TcpChannelState.Connecting)
                        {
                            State = TcpChannelState.Closing;
                        }
                        CleanupCore(reason);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref m_messageCleanupPending, 0);
            }
        }

        /// <summary>
        /// Called when the channel needs to be cleaned up.
        /// </summary>
        private void OnCleanup(object state)
        {
            using (Gate.Enter())
            {
                CleanupCore(state is ServiceResult reason ? reason : new ServiceResult(StatusCodes.BadTimeout));
            }
        }

        private void CleanupCore(ServiceResult reason)
        {
            if (State is TcpChannelState.Closed or TcpChannelState.Open)
            {
                return;
            }
            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.TcpListenChannelLog5(
                    ChannelName,
                    Transport?.RemoteEndpoint,
                    CurrentToken != null ? CurrentToken.ChannelId : 0,
                    CurrentToken != null ? CurrentToken.TokenId : 0,
                    reason.ToString());
            }
            ChannelClosed();
        }

        /// <summary>
        /// Closes the channel and releases resources.
        /// Sets state to Closed and notifies monitors.
        /// </summary>
        protected void ChannelClosed()
        {
            try
            {
                CloseTransport(Transport);
            }
            finally
            {
                State = TcpChannelState.Closed;
                ClosePartialMessage();
                Quotas.MessageAssemblyScheduler.Unregister(this, TimeProvider);
                CancelPendingRequests();
                Listener.ChannelClosed(ChannelId);

                // notify any monitors.
                NotifyMonitors(new ServiceResult(StatusCodes.BadConnectionClosed), true);
            }
        }

        /// <summary>
        /// Closes the channel and releases resources.
        /// Sets state to Faulted.
        /// </summary>
        protected void ChannelFaulted()
        {
            ChannelFaulted(TcpChannelState.Faulted);
        }

        private void ChannelFaulted(TcpChannelState finalState)
        {
            try
            {
                CloseTransport(Transport);
            }
            finally
            {
                State = finalState;
                ClosePartialMessage();
                Quotas.MessageAssemblyScheduler.Unregister(this, TimeProvider);
                CancelPendingRequests();
                Listener.ChannelClosed(ChannelId);
            }
        }

        /// <summary>
        /// Sends an error message over the socket.
        /// </summary>
        protected void SendErrorMessage(ServiceResult error)
        {
            m_logger.TcpListenChannelLog6(ChannelId, error.StatusCode);

            byte[]? buffer = BufferManager.TakeBuffer(SendBufferSize, "SendErrorMessage");

            try
            {
                using var encoder = new BinaryEncoder(
                    buffer,
                    0,
                    SendBufferSize,
                    Quotas.MessageContext);
                encoder.WriteUInt32(null, TcpMessageType.Error);
                encoder.WriteUInt32(null, 0);

                // the reason is cut to what the peer's receive buffer holds after
                // the message header, status code and reason length.
                WriteErrorMessageBody(
                    encoder,
                    error,
                    SendBufferSize - TcpMessageLimits.MessageTypeAndSize - 8);

                int size = encoder.Close();
                UpdateMessageSize(buffer, 0, size);

                // Written on this stack rather than queued: the caller closes the
                // transport as its next step, and a queued write would be
                // discarded before the peer ever saw why the channel faulted.
                WriteMessageInline(new ArraySegment<byte>(buffer, 0, size));
                buffer = null;
            }
            finally
            {
                if (buffer != null)
                {
                    BufferManager.ReturnBuffer(buffer, "SendErrorMessage");
                }
            }
        }

        /// <summary>
        /// Sends a fault response secured with the symmetric keys.
        /// </summary>
        protected void SendServiceFault(ChannelToken token, uint requestId, ServiceResult fault)
        {
            SendServiceFault(token, requestId, fault, requestHandle: 0);
        }

        /// <summary>
        /// Sends a fault response secured with the symmetric keys.
        /// </summary>
        /// <param name="token">The token of the failed request. The fault is
        /// secured with the token that is current when the writer sends it, which
        /// is this one or the one the client activated after it.</param>
        /// <param name="requestId">The request id of the failed request.</param>
        /// <param name="fault">The fault to report.</param>
        /// <param name="requestHandle">The RequestHandle of the failed request, echoed in
        /// the ResponseHeader as OPC 10000-4 §7.33 recommends; 0 if it is unknown.</param>
        /// <remarks>
        /// Needs no lock: the fault is encoded here and queued for the writer, which
        /// numbers and secures it (see <see cref="UaSCUaBinaryChannel.SendOrder"/>).
        /// </remarks>
        protected void SendServiceFault(
            ChannelToken token,
            uint requestId,
            ServiceResult fault,
            uint requestHandle)
        {
            m_logger.TcpListenChannelLog7(ChannelId, requestId, fault.StatusCode);

            _ = token;
            EncodedSymmetricMessage? encoded = null;

            try
            {
                // construct fault.
                var response = new ServiceFault();

                response.ResponseHeader.ServiceResult = fault.Code;
                response.ResponseHeader.RequestHandle = requestHandle;
                response.ResponseHeader.Timestamp = DateTime.UtcNow;

                var stringTable = new StringTable();

                response.ResponseHeader.ServiceDiagnostics = new DiagnosticInfo(
                    fault,
                    DiagnosticsMasks.NoInnerStatus,
                    true,
                    stringTable,
                    m_logger);

                response.ResponseHeader.StringTable = stringTable.ToArray();

                // the limits should never be exceeded when sending a fault.

                EncodedSymmetricMessage message = EncodeSymmetricMessage(
                    TcpMessageType.Message,
                    requestId,
                    response,
                    false,
                    out _);
                encoded = message;

                // queue for the writer, which secures it. Without a transport the
                // fault is dropped, as a write to a closed transport would be.
                if (BeginWriteSymmetricMessage(message, null))
                {
                    encoded = null;
                }
            }
            catch (Exception e)
            {
                encoded?.Chunks.Release(BufferManager, "SendServiceFault");
                encoded = null;

                m_logger.TcpListenChannelLog8(e, ChannelId, requestId, fault.StatusCode);

                ForceChannelFaultCore(
                    ServiceResult.Create(
                        e,
                        StatusCodes.BadTcpInternalError,
                        "Unexpected error sending a service fault."));
            }
            finally
            {
                encoded?.Chunks.Release(BufferManager, "SendServiceFault");
            }
        }

        /// <summary>
        /// Notify if the channel status changed.
        /// </summary>
        protected virtual void NotifyMonitors(ServiceResult status, bool closed)
        {
            // intentionally left empty
        }

        /// <summary>
        /// Called to indicate an error or success if the listener
        /// channel initiated a reverse hello connection.
        /// </summary>
        /// <remarks>
        /// The callback is only used by the server channel.
        /// The listener channel uses the callback to indicate
        /// an error condition to the server channel.
        /// </remarks>
        protected virtual void CompleteReverseHello(Exception e)
        {
            // intentionally left empty
        }

        /// <summary>
        /// Handles a reconnect request.
        /// </summary>
        /// <exception cref="NotImplementedException"></exception>
        public virtual void Reconnect(
            IUaSCByteTransport transport,
            uint requestId,
            uint sequenceNumber,
            Certificate clientCertificate,
            ChannelToken token,
            OpenSecureChannelRequest request)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Validates that this channel can accept a reconnect handoff from the
        /// supplied source channel.
        /// </summary>
        /// <param name="reconnectingChannel">The channel offering the transport.</param>
        /// <param name="requestedChannelId">The target id named by the request.</param>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="ArgumentNullException"><paramref name="reconnectingChannel"/> is <c>null</c>.</exception>
        internal void ValidateReconnectTarget(
            TcpListenerChannel reconnectingChannel,
            uint requestedChannelId)
        {
            if (reconnectingChannel == null)
            {
                throw new ArgumentNullException(nameof(reconnectingChannel));
            }

            if (requestedChannelId == 0 ||
                ReferenceEquals(this, reconnectingChannel))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTcpSecureChannelUnknown,
                    "Could not find secure channel referenced in the OpenSecureChannel request.");
            }

            if (State is not TcpChannelState.Open and not TcpChannelState.Faulted)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTcpSecureChannelUnknown,
                    "The secure channel referenced in the OpenSecureChannel request cannot accept a reconnect.");
            }

            if (SecurityMode == MessageSecurityMode.None ||
                reconnectingChannel.DiscoveryOnly ||
                reconnectingChannel.SecurityMode != SecurityMode ||
                !string.Equals(
                    reconnectingChannel.SecurityPolicyUri,
                    SecurityPolicyUri,
                    StringComparison.Ordinal))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTcpSecureChannelUnknown,
                    "The secure channel referenced in the OpenSecureChannel request does not match the reconnecting channel security.");
            }
        }

        /// <summary>
        /// Set the flag if a response is required for the use case of reverse connect.
        /// </summary>
        protected void SetResponseRequired(bool responseRequired)
        {
            m_responseRequired = responseRequired;
        }

        /// <summary>
        /// Returns a new token id.
        /// </summary>
        protected uint GetNewTokenId()
        {
            return Utils.IncrementIdentifier(ref m_lastTokenId);
        }

        /// <summary>
        /// The channel request event handler.
        /// </summary>
        protected TcpChannelRequestEventHandler? RequestReceived
        {
            get => m_requestReceived;
            private set => m_requestReceived = value;
        }

        /// <summary>
        /// The report open secure channel audit event handler.
        /// </summary>
        protected ReportAuditOpenSecureChannelEventHandler? ReportAuditOpenSecureChannelEvent
        {
            get => m_reportAuditOpenSecureChannelEvent;
            private set => m_reportAuditOpenSecureChannelEvent = value;
        }

        /// <summary>
        /// The report close secure channel audit event handler.
        /// </summary>
        protected ReportAuditCloseSecureChannelEventHandler? ReportAuditCloseSecureChannelEvent
        {
            get => m_reportAuditCloseSecureChannelEvent;
            private set => m_reportAuditCloseSecureChannelEvent = value;
        }

        /// <summary>
        /// The report certificate audit event handler.
        /// </summary>
        protected ReportAuditCertificateEventHandler? ReportAuditCertificateEvent
        {
            get => m_reportAuditCertificateEvent;
            private set => m_reportAuditCertificateEvent = value;
        }

        /// <summary>
        /// Keeps a decoded request in use until its owner releases the pending-request count.
        /// </summary>
        /// <remarks>
        /// A struct, so tracking a request allocates nothing. Every use is a
        /// <see langword="using"/> declaration over the value returned by
        /// <see cref="TrackPendingRequest"/>, which disposes it exactly once.
        /// </remarks>
        internal readonly struct PendingRequestScope : IDisposable
        {
            internal PendingRequestScope(TcpListenerChannel channel)
            {
                m_channel = channel;
            }

            /// <summary>
            /// Returns the pending-request count.
            /// </summary>
            public void Dispose()
            {
                if (m_channel != null)
                {
                    lock (m_channel.m_pendingRequestLock)
                    {
                        m_channel.m_pendingServiceRequests--;
                    }
                }
            }

            private readonly TcpListenerChannel? m_channel;
        }

        private readonly ILogger m_logger;
        private readonly System.Threading.Lock m_pendingRequestLock = new();
        private int m_pendingServiceRequests;

        /// <summary>
        /// Prevents new transport attachment or admission cleanup after disposal begins.
        /// </summary>
        private int m_disposed;
        // Cancelled, never disposed: requests of the channel may still register on its token
        // after the channel was disposed, and a source without a timer holds no resources.
#pragma warning disable CA2213 // Disposable fields should be disposed
        private volatile CancellationTokenSource m_requestCancellation = new();
#pragma warning restore CA2213 // Disposable fields should be disposed
        private int m_requestsCancelled;
        private ITimer? m_faultedRequestTimer;
        private long m_faultedRequestGeneration;
        private byte[]? m_peerCertificateChain;
        private int m_messageCleanupPending;
        private volatile TcpChannelRequestEventHandler? m_requestReceived;
        private volatile ReportAuditOpenSecureChannelEventHandler? m_reportAuditOpenSecureChannelEvent;
        private volatile ReportAuditCloseSecureChannelEventHandler? m_reportAuditCloseSecureChannelEvent;
        private volatile ReportAuditCertificateEventHandler? m_reportAuditCertificateEvent;
        private bool m_responseRequired;
        private uint m_lastTokenId;
        private int m_sessionCount;
        private event ListenerChannelTokenActivatedEventHandler? m_tokenActivated;
    }

    /// <summary>
    /// Used to report an incoming request.
    /// </summary>
    public delegate void TcpChannelRequestEventHandler(
        TcpListenerChannel channel,
        uint requestId,
        IServiceRequest request);

    /// <summary>
    /// Used to report the status of the channel.
    /// </summary>
    public delegate void TcpChannelStatusEventHandler(
        TcpServerChannel channel,
        ServiceResult status,
        bool closed);

    /// <summary>
    /// Used to report an open secure channel audit event.
    /// </summary>
    public delegate void ReportAuditOpenSecureChannelEventHandler(
        TcpServerChannel channel,
        OpenSecureChannelRequest request,
        Certificate? clientCertificate,
        Exception? exception);

    /// <summary>
    /// Used to report a close secure channel audit event
    /// </summary>
    public delegate void ReportAuditCloseSecureChannelEventHandler(
        TcpServerChannel channel,
        Exception exception);

    /// <summary>
    /// Used to report an open secure channel audit event.
    /// </summary>
    public delegate void ReportAuditCertificateEventHandler(
        Certificate clientCertificate,
        Exception exception);

    /// <summary>
    /// Source-generated log messages for TcpListenerChannel.
    /// </summary>
    internal static partial class TcpListenerChannelLog
    {
#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 0, Level = LogLevel.Debug,
            Message = "{Channel} TRANSPORT ATTACHED: {RemoteEndpoint}, ChannelId={ChannelId}")]
        public static partial void TcpListenChannelLog0(
            this ILogger logger,
            string channel,
            [NetworkAddress] EndPoint? remoteEndpoint,
            uint channelId);
#pragma warning restore LOGGEN036

        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 1, Level = LogLevel.Information,
            Message = "{Channel} ChannelId={ChannelId}: closing for certificate rotation (thumbprint {Thumbprint}).")]
        public static partial void TcpListenChannelLog1(
            this ILogger logger,
            string channel,
            uint channelId,
            [ApplicationIdentity] string thumbprint);

        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 2, Level = LogLevel.Error,
            Message = "ChannelId {Id}: ForceChannelFault due to {Message}.")]
        public static partial void TcpListenChannelLog2(
            this ILogger logger,
            uint id,
            [SensitiveText] string message);

        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 3, Level = LogLevel.Error,
            Message = "ChannelId {Id}: ForceChannelFault due to {Message}.")]
        public static partial void TcpListenChannelLog3(
            this ILogger logger,
            Exception? exception,
            uint id,
            [SensitiveText] string message);

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 4, Level = LogLevel.Error,
            Message = "{Channel} ForceChannelFault Transport={RemoteEndpoint}, ChannelId={ChannelId}, " +
                "TokenId={TokenId}, Reason={Reason}")]
        public static partial void TcpListenChannelLog4(
            this ILogger logger,
            string channel,
            [NetworkAddress] EndPoint? remoteEndpoint,
            uint channelId,
            uint tokenId,
            ServiceResult reason);
#pragma warning restore LOGGEN036

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 5, Level = LogLevel.Information,
            Message = "{Channel} Cleanup Transport={RemoteEndpoint}, ChannelId={ChannelId}, " +
                "TokenId={TokenId}, Reason={Reason}")]
        public static partial void TcpListenChannelLog5(
            this ILogger logger,
            string channel,
            [NetworkAddress] EndPoint? remoteEndpoint,
            uint channelId,
            uint tokenId,
            [SensitiveText] string reason);
#pragma warning restore LOGGEN036

        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 6, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: SendErrorMessage={Status}")]
        public static partial void TcpListenChannelLog6(
            this ILogger logger,
            uint channelId,
            StatusCode status);

        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 7, Level = LogLevel.Debug,
            Message = "ChannelId {Id}: Request {RequestId}: SendServiceFault={ServiceFault}")]
        public static partial void TcpListenChannelLog7(
            this ILogger logger,
            uint id,
            uint requestId,
            StatusCode serviceFault);

        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 8, Level = LogLevel.Error,
            Message = "ChannelId {Id}: Request {RequestId}: SendServiceFault={ServiceFault}: Unexpected error.")]
        public static partial void TcpListenChannelLog8(
            this ILogger logger,
            Exception? exception,
            uint id,
            uint requestId,
            StatusCode serviceFault);

        [LoggerMessage(EventId = CoreEventIds.TcpListenerChannel + 9, Level = LogLevel.Information,
            Message = "{Channel} ChannelId={ChannelId}: closing because the peer certificate is no longer trusted.")]
        public static partial void TcpListenChannelLog9(
            this ILogger logger,
            string channel,
            uint channelId);
    }
}
