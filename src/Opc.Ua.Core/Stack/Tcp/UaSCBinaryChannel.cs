// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Manages the server side of a UA TCP channel.
    /// </summary>
    public partial class UaSCUaBinaryChannel : IDisposable
    {
        /// <summary>
        /// Attaches the object to an existing socket.
        /// </summary>
        public UaSCUaBinaryChannel(
            string contextId,
            BufferManager bufferManager,
            ChannelQuotas quotas,
            Certificate? serverCertificate,
            List<EndpointDescription>? endpoints,
            MessageSecurityMode securityMode,
            string? securityPolicyUri,
            ITelemetryContext telemetry)
            : this(
                contextId,
                bufferManager,
                quotas,
                null,
                serverCertificate,
                endpoints,
                securityMode,
                securityPolicyUri,
                telemetry,
                null)
        {
        }

        /// <summary>
        /// Attaches the object to an existing socket using the supplied
        /// <see cref="TimeProvider"/> for token-lifetime tracking.
        /// </summary>
        public UaSCUaBinaryChannel(
            string contextId,
            BufferManager bufferManager,
            ChannelQuotas quotas,
            Certificate? serverCertificate,
            List<EndpointDescription>? endpoints,
            MessageSecurityMode securityMode,
            string? securityPolicyUri,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider)
            : this(
                contextId,
                bufferManager,
                quotas,
                null,
                serverCertificate,
                endpoints,
                securityMode,
                securityPolicyUri,
                telemetry,
                timeProvider)
        {
        }

        /// <summary>
        /// Attaches the object to an existing socket.
        /// </summary>
        public UaSCUaBinaryChannel(
            string contextId,
            BufferManager bufferManager,
            ChannelQuotas quotas,
            ICertificateRegistry? serverCertificates,
            List<EndpointDescription>? endpoints,
            MessageSecurityMode securityMode,
            string? securityPolicyUri,
            ITelemetryContext telemetry)
            : this(
                contextId,
                bufferManager,
                quotas,
                serverCertificates,
                null,
                endpoints,
                securityMode,
                securityPolicyUri,
                telemetry,
                null)
        {
        }

        /// <summary>
        /// Attaches the object to an existing socket using the supplied
        /// <see cref="TimeProvider"/> for token-lifetime tracking.
        /// </summary>
        public UaSCUaBinaryChannel(
            string contextId,
            BufferManager bufferManager,
            ChannelQuotas quotas,
            ICertificateRegistry? serverCertificates,
            List<EndpointDescription>? endpoints,
            MessageSecurityMode securityMode,
            string? securityPolicyUri,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider)
            : this(
                contextId,
                bufferManager,
                quotas,
                serverCertificates,
                null,
                endpoints,
                securityMode,
                securityPolicyUri,
                telemetry,
                timeProvider)
        {
        }

        /// <summary>
        /// Attaches the object to an existing socket.
        /// </summary>
        private UaSCUaBinaryChannel(
            string contextId,
            BufferManager bufferManager,
            ChannelQuotas quotas,
            ICertificateRegistry? serverCertificates,
            Certificate? serverCertificate,
            List<EndpointDescription>? endpoints,
            MessageSecurityMode securityMode,
            string? securityPolicyUri,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider)
        {
            // create a unique contex if none provided.
            m_contextId = contextId;
            Telemetry = telemetry;
            m_backgroundWork = new BackgroundTaskScope(nameof(UaSCUaBinaryChannel), telemetry);
            m_logger = telemetry.CreateLogger<UaSCUaBinaryChannel>();
            TimeProvider = timeProvider ?? TimeProvider.System;
            m_lastActiveTimestamp = TimeProvider.GetTimestamp();

            if (string.IsNullOrEmpty(m_contextId))
            {
                m_contextId = Guid.NewGuid().ToString();
            }

            // secuirty turned off if message security mode is set to none.
            if (securityMode == MessageSecurityMode.None || securityPolicyUri == null)
            {
                securityPolicyUri = SecurityPolicies.None;
            }

            CertificateCollection? serverCertificateChain = null;
            if (serverCertificates != null && securityMode != MessageSecurityMode.None)
            {
                // Acquire a caller-owned entry (certificate + issuer chain),
                // validate it, then keep independent ref-counted handles so the
                // channel stays valid even if the registry later hot-swaps its
                // certificates.
                using CertificateEntry instanceEntry =
                    serverCertificates.AcquireApplicationCertificateBySecurityPolicy(securityPolicyUri)
                    ?? throw new ArgumentException(
                        Utils.Format(
                            "The certificate registry has no instance certificate for security policy {0}.",
                            securityPolicyUri),
                        nameof(securityPolicyUri));

                Certificate borrowed = instanceEntry.Certificate;
                int maxCertificateSize = TcpMessageLimits.GetMaxCertificateSize(borrowed);
                if (borrowed.RawData.Length > maxCertificateSize)
                {
                    throw new ArgumentException(
                        Utils.Format(
                            "The DER encoded certificate may not be more than {0} bytes.",
                            maxCertificateSize
                        ),
                        nameof(serverCertificate));
                }

                serverCertificate = borrowed.AddRef();
                // The entry already carries the issuer chain; build the
                // [leaf, ...issuers] collection without a second registry lookup.
                serverCertificateChain = BuildServerCertificateChain(instanceEntry);
            }

            if (Encoding.UTF8.GetByteCount(securityPolicyUri) > TcpMessageLimits
                .MaxSecurityPolicyUriSize)
            {
                throw new ArgumentException(
                    Utils.Format(
                        "UTF-8 form of the security policy URI may not be more than {0} bytes.",
                        TcpMessageLimits.MaxSecurityPolicyUriSize
                    ),
                    nameof(securityPolicyUri));
            }

            BufferManager = bufferManager ?? throw new ArgumentNullException(nameof(bufferManager));
            Quotas = quotas ?? throw new ArgumentNullException(nameof(quotas));
            m_chunkReassemblyBudget = quotas.ChunkReassemblyBudget;
            m_serverCertificates = serverCertificates;
            ServerCertificate = serverCertificate;
            ServerCertificateChain = serverCertificateChain;
            m_endpoints = endpoints ?? [];
            SecurityMode = securityMode;
            SecurityPolicyUri = securityPolicyUri;
            DiscoveryOnly = false;
            m_uninitialized = true;

            m_state = (int)TcpChannelState.Closed;
            ReceiveBufferSize = quotas.MaxBufferSize;
            SendBufferSize = quotas.MaxBufferSize;
            m_activeWriteRequests = 0;

            if (ReceiveBufferSize < TcpMessageLimits.MinBufferSize)
            {
                ReceiveBufferSize = TcpMessageLimits.MinBufferSize;
            }

            if (ReceiveBufferSize > TcpMessageLimits.MaxBufferSize)
            {
                ReceiveBufferSize = TcpMessageLimits.MaxBufferSize;
            }

            if (SendBufferSize < TcpMessageLimits.MinBufferSize)
            {
                SendBufferSize = TcpMessageLimits.MinBufferSize;
            }

            if (SendBufferSize > TcpMessageLimits.MaxBufferSize)
            {
                SendBufferSize = TcpMessageLimits.MaxBufferSize;
            }

            ReceiveBufferSize = Math.Max(
                TcpMessageLimits.MinBufferSize,
                bufferManager.GetSuggestedBufferSize(
                    Math.Min(ReceiveBufferSize, bufferManager.MaxSuggestedBufferSize)));
            SendBufferSize = Math.Max(
                TcpMessageLimits.MinBufferSize,
                bufferManager.GetSuggestedBufferSize(
                    Math.Min(SendBufferSize, bufferManager.MaxSuggestedBufferSize)));

            MaxRequestMessageSize = quotas.MaxMessageSize;
            MaxResponseMessageSize = quotas.MaxMessageSize;

            MaxRequestChunkCount = CalculateChunkCount(
                MaxRequestMessageSize,
                TcpMessageLimits.MinBufferSize);
            MaxResponseChunkCount = CalculateChunkCount(
                MaxResponseMessageSize,
                TcpMessageLimits.MinBufferSize);

            CalculateSymmetricKeySizes();
        }

        /// <summary>
        /// Frees any unmanaged resources.
        /// </summary>
        /// <remarks>
        /// Runs once: the listener's own Dispose and ChannelClosed on the
        /// receive thread can dispose the same channel concurrently, and the
        /// overrides release certificates that must not be released twice.
        /// </remarks>
        [SuppressMessage("Design", "CA1063:Implement IDisposable Correctly",
            Justification = "The once-guard must precede Dispose(bool): the overrides release " +
                "certificates before chaining to the base, so a guard in Dispose(bool) is too late.")]
        public void Dispose()
        {
            if (Interlocked.Exchange(ref m_disposeStarted, 1) != 0)
            {
                return;
            }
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
                // Signal only: Dispose is synchronous, so it cannot await the
                // drain without blocking. State-change notifications stop being
                // accepted immediately and any in flight are cancelled.
                m_backgroundWork.Dispose();

                CloseTransport(DetachTransport());
                DiscardTokens();

                ClosePartialMessage();

                ServerCertificateChain?.Dispose();
                ServerCertificateChain = null;
                // The channel always owns an independent handle on
                // ServerCertificate (the server side AddRef's it from the
                // registry; the client side receives an owned handle), so
                // always release it.
                ServerCertificate?.Dispose();
                ServerCertificate = null;

                ClientCertificateChain?.Dispose();
                ClientCertificateChain = null;
                ClientCertificate?.Dispose();
                ClientCertificate = null;

                lock (m_nonceLock)
                {
                    m_noncesDisposed = true;
                    m_localNonce?.Dispose();
                    m_localNonce = null;
                    m_remoteNonce?.Dispose();
                    m_remoteNonce = null;
                }
            }
        }

        /// <summary>
        /// Telemetry context for the channel
        /// </summary>
        protected ITelemetryContext Telemetry { get; }

        /// <summary>
        /// Owns the work the channel schedules off its own threads, so a faulting
        /// subscriber is reported and nothing is scheduled after disposal.
        /// </summary>
        private protected BackgroundTaskScope BackgroundWork => m_backgroundWork;

        /// <summary>
        /// The <see cref="System.TimeProvider"/> used by this channel for
        /// time and duration calculations.
        /// </summary>
        protected TimeProvider TimeProvider { get; }

        /// <summary>
        /// The identifier assigned to the channel by the server.
        /// </summary>
        public uint Id { get; private set; }

        /// <summary>
        /// The globally unique identifier assigned to the channel by the server.
        /// </summary>
        public string GlobalChannelId { get; private set; } = string.Empty;

        /// <inheritdoc/>
        internal byte[]? ChannelThumbprint { get; set; }

        /// <inheritdoc/>
        public byte[]? ClientChannelCertificate { get; protected set; }

        /// <inheritdoc/>
        public byte[]? ServerChannelCertificate { get; protected set; }

        /// <summary>
        /// Raised when the state of the channel changes.
        /// </summary>
        /// <remarks>
        /// Deliberately takes no lock, for the same reason as
        /// <c>TcpListenerChannel.SetRequestReceivedCallback</c>: a single
        /// delegate field needs no more than a volatile write, and the gate is
        /// not re-entrant.
        /// </remarks>
        public void SetStateChangedCallback(TcpChannelStateEventHandler callback)
        {
            m_stateChanged = callback;
        }

        /// <summary>
        /// Returns the monotonic elapsed time since the channel last
        /// received or sent a message, measured against the channel's
        /// <see cref="TimeProvider"/>.
        /// </summary>
        internal TimeSpan GetElapsedSinceLastActive()
        {
            return TimeProvider.GetElapsedTime(m_lastActiveTimestamp);
        }

        /// <summary>
        /// Reports that the channel state has changed (in another thread).
        /// </summary>
        protected void ChannelStateChanged(TcpChannelState state, ServiceResult reason)
        {
            TcpChannelStateEventHandler? stateChanged = m_stateChanged;
            if (stateChanged != null)
            {
                // Off the caller's thread because a subscriber must not be able to
                // stall the channel, but owned so a throwing subscriber is reported
                // rather than silently dropped, and so notifications stop once the
                // channel is disposed.
                m_backgroundWork.Run(
                    nameof(ChannelStateChanged),
                    _ =>
                    {
                        stateChanged.Invoke(this, state, reason);
                        return default;
                    });
            }
        }

        /// <summary>
        /// Returns a new sequence number.
        /// </summary>
        protected uint GetNewSequenceNumber()
        {
            bool isLegacy = SecurityPolicy!.LegacySequenceNumbers;

            long newSeqNumber = Interlocked.Increment(ref m_sequenceNumber);
            bool maxValueOverflow = newSeqNumber > uint.MaxValue;

            // LegacySequenceNumbers are TRUE for non ECC profiles
            // https://reference.opcfoundation.org/Core/Part6/v105/docs/6.7.2.4
            if (isLegacy)
            {
                if (maxValueOverflow)
                {
                    // First number after wrap around shall be less than 1024
                    // 1 for legaccy reasons
                    Interlocked.Exchange(ref m_sequenceNumber, 1);
                    return 1;
                }
                return (uint)newSeqNumber;
            }
            uint retVal = (uint)newSeqNumber - 1;
            if (maxValueOverflow)
            {
                // First number after wrap around and as initial value shall be 0
                Interlocked.Exchange(ref m_sequenceNumber, 0);
            }
            // Track the number actually sent so the next AEAD nonce uses it as LastSequenceNumber,
            // including across the wrap (OPC 10000-6 6.8.1).
            Interlocked.Exchange(ref m_localSequenceNumber, retVal);

            return retVal;
        }

        /// <summary>
        /// The sequence number of the chunk sent before the one being secured, used as the
        /// LastSequenceNumber input of the AEAD nonce (OPC 10000-6 6.8.1).
        /// </summary>
        internal uint LastSentSequenceNumber => (uint)(Interlocked.Read(ref m_localSequenceNumber) - 1);

        /// <summary>
        /// Resets the sequence number after a connect.
        /// </summary>
        protected void ResetSequenceNumber(uint sequenceNumber)
        {
            m_remoteSequenceNumber = sequenceNumber;
        }

        /// <summary>
        /// Checks if the sequence number is valid.
        /// </summary>
        protected bool VerifySequenceNumber(uint sequenceNumber, string context)
        {
            return VerifySequenceNumberCore(sequenceNumber, context, false);
        }

        /// <summary>
        /// Checks if the sequence number is valid.
        /// </summary>
        /// <remarks>
        /// Every chunk must carry exactly the next sequence number (OPC 10000-6 6.7.2.4):
        /// a SecureChannel is closed if a SequenceNumber is missed (OPC 10000-2 5.1.14).
        /// Only a reconnect on a new socket may skip numbers, because the chunks sent on the
        /// dropped connection are lost; it may still not go back.
        /// </remarks>
        /// <param name="sequenceNumber">The received sequence number.</param>
        /// <param name="context">The context to log a rejected number with.</param>
        /// <param name="reconnecting">
        /// Whether the chunk is the OpenSecureChannel of a reconnect on a new socket.
        /// </param>
        private protected bool VerifySequenceNumberCore(uint sequenceNumber, string context, bool reconnecting)
        {
            // Accept the first sequence number depending on security policy
            bool usesLegacySequenceNumbers = SecurityPolicy?.LegacySequenceNumbers ?? true;
            if (m_firstReceivedSequenceNumber)
            {
                if (usesLegacySequenceNumbers || sequenceNumber == 0 || reconnecting)
                {
                    m_remoteSequenceNumber = sequenceNumber;
                    m_firstReceivedSequenceNumber = false;
                    return true;
                }
            }
            else if (IsNextSequenceNumber(sequenceNumber, usesLegacySequenceNumbers) ||
                (reconnecting && IsLaterSequenceNumber(sequenceNumber)))
            {
                m_remoteSequenceNumber = sequenceNumber;
                return true;
            }

            if (m_logger.IsEnabled(LogLevel.Error))
            {
                m_logger.UaSCChannelLog3(
                    ChannelId,
                    context,
                    sequenceNumber,
                    m_remoteSequenceNumber);
            }
            return false;
        }

        /// <summary>
        /// Whether the number directly follows the last received one, including a valid wrap
        /// around (OPC 10000-6 6.7.2.4).
        /// </summary>
        private bool IsNextSequenceNumber(uint sequenceNumber, bool usesLegacySequenceNumbers)
        {
            if (m_remoteSequenceNumber != uint.MaxValue && sequenceNumber == m_remoteSequenceNumber + 1)
            {
                return true;
            }

            if (usesLegacySequenceNumbers)
            {
                // the counter wraps before it exceeds UInt32.MaxValue - 1024 and the first
                // number after the wrap around is less than 1024.
                return m_remoteSequenceNumber >= TcpMessageLimits.MinSequenceNumber &&
                    sequenceNumber < TcpMessageLimits.MaxRolloverSequenceNumber;
            }

            // the first number after UInt32.MaxValue is 0.
            return m_remoteSequenceNumber == uint.MaxValue && sequenceNumber == 0;
        }

        /// <summary>
        /// Whether the number lies ahead of the last received one, allowing for a wrap around.
        /// </summary>
        /// <remarks>
        /// Serial number arithmetic (RFC 1982): the number is ahead when its forward
        /// distance from the last one is less than half the range, so a number from
        /// before a wrap around is not accepted again after the counter wrapped.
        /// </remarks>
        private bool IsLaterSequenceNumber(uint sequenceNumber)
        {
            uint distance = unchecked(sequenceNumber - m_remoteSequenceNumber);
            return distance != 0 && distance < 0x80000000u;
        }

        /// <summary>
        /// Saves an intermediate chunk for an incoming message.
        /// </summary>
        /// <param name="requestId">The request the chunk belongs to.</param>
        /// <param name="chunk">The chunk to save.</param>
        /// <param name="isServerContext">Whether this is a server channel.</param>
        /// <param name="gateHeld">
        /// Whether the caller already holds the channel gate. Passed on to
        /// <see cref="DoMessageLimitsExceeded(bool)"/>, which tears the channel
        /// down and must know whether it may take the gate.
        /// </param>
        /// <remarks>
        /// Always takes ownership of <paramref name="chunk"/>: it is either added
        /// to the partial message, or returned to the <see cref="BufferManager"/>
        /// straight away. A caller must therefore never pass a chunk it has
        /// already handed over — use <see cref="TakeSavedChunks"/> when the body
        /// is saved and only the collection is wanted.
        /// </remarks>
        protected bool SaveIntermediateChunk(
            uint requestId,
            ArraySegment<byte> chunk,
            bool isServerContext,
            bool gateHeld)
        {
            return SaveChunk(requestId, chunk, isServerContext, gateHeld, isFinal: false);
        }

        private bool SaveChunk(
            uint requestId,
            ArraySegment<byte> chunk,
            bool isServerContext,
            bool gateHeld,
            bool isFinal)
        {
            bool firstChunk = false;
            bool chunkOrSizeLimitsExceeded = false;
            bool budgetExceeded = false;
            bool hasSession = true;
            IServerResourceIsolationProvider? isolation = isServerContext ? Quotas.ResourceIsolationProvider : null;
            ResourceIsolationOwner? owner = null;
            IDisposable? incomingLease = null;
            List<IDisposable>? releasedLeases = null;
            bool chunkOwned = true;
            try
            {
                lock (m_partialMessageLock)
                {
                    if (m_partialMessageClosed)
                    {
                        return false;
                    }
                    if (m_partialRequestId != requestId && m_partialMessageChunks != null)
                    {
                        m_logger.UaSCChannelLog4(m_partialRequestId);
                        // The abandoned message started the channel's assembly deadline. A
                        // channel without a session keeps it, so a peer cannot restart the
                        // deadline by abandoning a message for a new request id.
                        if (m_abandonedPartialMessageStartedAt == 0)
                        {
                            m_abandonedPartialMessageStartedAt = m_partialMessageStartedAt;
                        }
                        m_partialMessageChunks.Release(BufferManager, "SaveIntermediateChunk");
                        m_partialMessageChunks = null;
                        ReleasePartialMessageReservation();
                        releasedLeases = DetachIsolationLeases();
                    }
                    owner = m_partialMessageOwner;
                }
                DisposeIsolationLeases(releasedLeases);
                releasedLeases = null;

                if (!isFinal && requestId != 0 && chunk.Array != null)
                {
                    hasSession = ServesActivatedSession;
                    if (isolation != null)
                    {
                        if (owner == null)
                        {
                            var context = new SecureChannelContext(
                                GlobalChannelId, EndpointDescription, RequestEncoding.Binary,
                                ClientCertificateRawData, ServerCertificateRawData, ChannelThumbprint,
                                (Transport?.RemoteEndpoint as System.Net.IPEndPoint)?.Address);
                            owner = isolation is IResourceIsolationReassemblyProvider reassembly
                                ? reassembly.ClassifyReassembly(context) : isolation.Classify(context);
                        }
                        budgetExceeded = !isolation.TryAcquire(
                            ResourceIsolationStage.ReassemblyBytes, owner, chunk.Array.Length,
                            out incomingLease, out _);
                    }
                }

                lock (m_partialMessageLock)
                {
                    if (m_partialMessageClosed)
                    {
                        return false;
                    }
                    firstChunk = m_partialMessageChunks == null;
                    int savedSize = m_partialMessageChunks?.TotalSize ?? 0;
                    int savedCount = m_partialMessageChunks?.Count ?? 0;
                    int incomingCount = chunk.Array != null ? 1 : 0;
                    chunkOrSizeLimitsExceeded =
                        chunk.Count > int.MaxValue - savedSize ||
                        incomingCount > int.MaxValue - savedCount ||
                        MessageLimitsExceeded(
                            isServerContext, savedSize + chunk.Count, savedCount + incomingCount);

                    if (!chunkOrSizeLimitsExceeded && !budgetExceeded && requestId != 0 && chunk.Array != null)
                    {
                        if (isFinal || TryReservePartialMessageChunk(
                            chunk.Array.Length,
                            isolation is IResourceIsolationReassemblyProvider || hasSession))
                        {
                            if (m_partialMessageChunks == null)
                            {
                                // most messages are a single, final chunk
                                m_partialMessageChunks = isFinal
                                    ? Interlocked.Exchange(ref m_spareMessageChunks, null) ?? new BufferCollection(1)
                                    : [];
                                m_partialMessageStartedAt =
                                    !isFinal && !hasSession && m_abandonedPartialMessageStartedAt != 0
                                        ? m_abandonedPartialMessageStartedAt
                                        : TimeProvider.GetTimestamp();
                                m_partialMessageOwner = owner;
                            }
                            m_partialRequestId = requestId;
                            m_partialMessageChunks.Add(chunk);
                            chunkOwned = false;
                            if (incomingLease != null)
                            {
                                (m_partialIsolationLeases ??= []).Add(incomingLease);
                                incomingLease = null;
                            }
                        }
                        else
                        {
                            budgetExceeded = true;
                        }
                    }
                    if (chunkOrSizeLimitsExceeded || budgetExceeded)
                    {
                        m_partialMessageChunks?.Release(BufferManager, "SaveIntermediateChunk");
                        m_partialMessageChunks = null;
                        ReleasePartialMessageReservation();
                        releasedLeases = DetachIsolationLeases();
                    }
                }
            }
            finally
            {
                try
                {
                    if (chunkOwned)
                    {
                        ReturnBuffer(chunk, "SaveIntermediateChunk");
                    }
                }
                finally
                {
                    incomingLease?.Dispose();
                    DisposeIsolationLeases(releasedLeases);
                }
            }

            // Outside the lock: tearing the channel down can take the gate, and
            // the partial message lock must stay a leaf.
            if (chunkOrSizeLimitsExceeded)
            {
                DoMessageLimitsExceeded(gateHeld);
            }
            else if (budgetExceeded)
            {
                m_logger.UaSCChannelChunkReassemblyBudgetExceeded(
                    ChannelId,
                    hasSession ? m_chunkReassemblyBudget?.MaxBytes ?? 0 :
                        m_chunkReassemblyBudget?.MaxBytesWithoutSession ?? 0,
                    hasSession);
                try
                {
                    ReportChunkReassemblyBudgetExceeded();
                }
                finally
                {
                    DoMessageLimitsExceeded(gateHeld);
                }
            }

            return firstChunk;
        }

        /// <summary>
        /// Whether chunks of a message are already waiting for the rest of it,
        /// so that the next chunk continues a message rather than starting one.
        /// </summary>
        /// <remarks>
        /// A caller that has to inspect the first chunk of a message checks this
        /// before handing the chunk to <see cref="SaveIntermediateChunk"/>: that
        /// call takes ownership and can return the buffer to the pool at once,
        /// so the body is only safe to read beforehand.
        /// </remarks>
        protected bool HasPartialMessage
        {
            get
            {
                lock (m_partialMessageLock)
                {
                    return m_partialMessageChunks != null;
                }
            }
        }

        /// <summary>
        /// Whether chunks of the message with the request id are already waiting
        /// for the rest of it. A chunk with another request id starts a new message
        /// and abandons the saved one.
        /// </summary>
        protected bool HasPartialMessageFor(uint requestId)
        {
            lock (m_partialMessageLock)
            {
                return m_partialMessageChunks != null && m_partialRequestId == requestId;
            }
        }

        /// <summary>
        /// Whether an unfinished message has exhausted its fixed assembly lifetime.
        /// </summary>
        internal bool HasExpiredPartialMessage
        {
            get
            {
                if (Volatile.Read(ref m_partialMessageChunks) == null)
                {
                    return false;
                }
                lock (m_partialMessageLock)
                {
                    return m_partialMessageChunks != null &&
                        TimeProvider.GetElapsedTime(m_partialMessageStartedAt).TotalMilliseconds >=
                            Quotas.MessageAssemblyLifetime;
                }
            }
        }

        /// <summary>
        /// Returns a pooled buffer nothing downstream took ownership of.
        /// </summary>
        /// <param name="buffer">The segment whose array goes back to the pool.</param>
        /// <param name="owner">The owner name the buffer manager tracks it under.</param>
        protected void ReturnBuffer(ArraySegment<byte> buffer, string owner)
        {
            if (buffer.Array != null)
            {
                BufferManager.ReturnBuffer(buffer.Array, owner);
            }
        }

        /// <summary>
        /// Returns the chunks saved for message.
        /// </summary>
        /// <inheritdoc cref="SaveIntermediateChunk" path="/param"/>
        protected BufferCollection GetSavedChunks(
            uint requestId,
            ArraySegment<byte> chunk,
            bool isServerContext,
            bool gateHeld)
        {
            SaveChunk(requestId, chunk, isServerContext, gateHeld, isFinal: true);
            return TakeSavedChunks();
        }

        /// <summary>
        /// Whether a final chunk is a whole message by itself, which most are: no
        /// chunks of the message are saved, the partial message is not closed and
        /// the chunk is within the message limits. The caller then processes the
        /// chunk directly instead of passing it to <see cref="GetSavedChunks"/>,
        /// and keeps owning its buffer.
        /// </summary>
        /// <param name="chunk">The body of the final chunk.</param>
        /// <param name="isServerContext">Whether the chunk is part of a request.</param>
        protected bool IsSingleChunkMessage(ArraySegment<byte> chunk, bool isServerContext)
        {
            if (chunk.Array == null)
            {
                return false;
            }
            lock (m_partialMessageLock)
            {
                if (m_partialMessageClosed || m_partialMessageChunks != null)
                {
                    return false;
                }
            }
            // a chunk over the limits takes the path that reports them.
            return !MessageLimitsExceeded(isServerContext, chunk.Count, 1);
        }

        /// <summary>
        /// Keeps the collection of a processed message, after its chunks were released, to
        /// assemble the next message in. The caller holds no other reference to it.
        /// </summary>
        private protected void ReuseMessageChunks(BufferCollection chunks)
        {
            if (chunks.Count == 0)
            {
                Volatile.Write(ref m_spareMessageChunks, chunks);
            }
        }

        /// <summary>
        /// Detaches the chunks saved so far without offering another one. Used
        /// where the final chunk has already been saved and only the collection
        /// is needed; passing it to <see cref="GetSavedChunks"/> a second time
        /// would either queue the same buffer twice or release it early.
        /// </summary>
        protected BufferCollection TakeSavedChunks()
        {
            BufferCollection savedChunks;
            List<IDisposable>? leases;
            lock (m_partialMessageLock)
            {
                savedChunks = m_partialMessageChunks ?? [];
                m_partialMessageChunks = null;
                // A completed message ends the history of abandoned ones: the next
                // message starts its own assembly deadline.
                m_abandonedPartialMessageStartedAt = 0;
                ReleasePartialMessageReservation();
                leases = DetachIsolationLeases();
            }
            try
            {
                DisposeIsolationLeases(leases);
                return savedChunks;
            }
            catch
            {
                savedChunks.Release(BufferManager, nameof(TakeSavedChunks));
                throw;
            }
        }

        /// <summary>
        /// Releases an unfinished message and prevents late receive callbacks from retaining more chunks.
        /// </summary>
        private protected void ClosePartialMessage()
        {
            BufferCollection? chunks;
            List<IDisposable>? leases;
            lock (m_partialMessageLock)
            {
                m_partialMessageClosed = true;
                chunks = m_partialMessageChunks;
                m_partialMessageChunks = null;
                ReleasePartialMessageReservation();
                leases = DetachIsolationLeases();
            }
            try
            {
                chunks?.Release(BufferManager, nameof(ClosePartialMessage));
            }
            finally
            {
                DisposeIsolationLeases(leases);
            }
        }

        /// <summary>
        /// Returns total length of the chunks saved for message.
        /// </summary>
        protected int GetSavedChunksTotalSize()
        {
            lock (m_partialMessageLock)
            {
                return m_partialMessageChunks?.TotalSize ?? 0;
            }
        }

        /// <summary>
        /// Code executed when the message limits are exceeded.
        /// </summary>
        /// <param name="gateHeld">
        /// Whether the caller already holds the channel gate. The gate is not
        /// re-entrant, so an override that tears the channel down must call the
        /// lock-free core of that teardown when this is <c>true</c>.
        /// </param>
        protected virtual void DoMessageLimitsExceeded(bool gateHeld)
        {
            m_logger.UaSCChannelLog5(ChannelId);
        }

        /// <summary>
        /// Whether retained chunks may use the headroom reserved for activated sessions.
        /// </summary>
        private protected virtual bool ServesActivatedSession => true;

        /// <summary>
        /// Reports a reassembly-budget rejection before the existing message-limit cleanup closes the channel.
        /// </summary>
        private protected virtual void ReportChunkReassemblyBudgetExceeded()
        {
        }

        private bool TryReservePartialMessageChunk(int byteCount, bool hasSession)
        {
            if (m_chunkReassemblyBudget == null)
            {
                return true;
            }
            if (!m_chunkReassemblyBudget.TryReserve(byteCount, hasSession))
            {
                return false;
            }
            m_partialMessageReservedBytes += byteCount;
            return true;
        }

        private void ReleasePartialMessageReservation()
        {
            long reservedBytes = m_partialMessageReservedBytes;
            m_partialMessageReservedBytes = 0;
            if (reservedBytes > 0)
            {
                m_chunkReassemblyBudget!.Release(reservedBytes);
            }
        }

        private List<IDisposable>? DetachIsolationLeases()
        {
            List<IDisposable>? leases = m_partialIsolationLeases;
            m_partialIsolationLeases = null;
            m_partialMessageOwner = null;
            return leases;
        }

        private static void DisposeIsolationLeases(List<IDisposable>? leases)
        {
            if (leases == null)
            {
                return;
            }
            List<Exception>? failures = null;
            foreach (IDisposable lease in leases)
            {
                try
                {
                    lease.Dispose();
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }
            if (failures != null)
            {
                throw new AggregateException("Reassembly resource release failed.", failures);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Full at more than 100 queued writes, or once the queued writes and the batch
        /// the writer is sending retain more than <see cref="WriteQueueByteLimit"/>
        /// bytes of buffers: counting messages alone let a peer that stops reading pin
        /// 100 maximum-size responses per channel.
        /// </remarks>
        public virtual bool ChannelFull =>
            Volatile.Read(ref m_activeWriteRequests) > 100 ||
            Volatile.Read(ref m_queuedWriteBytes) > WriteQueueByteLimit;

        /// <summary>
        /// The buffer bytes the queued writes may retain before the channel is full:
        /// four of the largest messages the channel exchanges, and at least four send
        /// buffers.
        /// </summary>
        internal long WriteQueueByteLimit
        {
            get
            {
                long largest = Math.Max(MaxRequestMessageSize, MaxResponseMessageSize);
                if (largest <= 0)
                {
                    largest = TcpMessageLimits.DefaultMaxMessageSize;
                }
                return 4L * Math.Max(largest, SendBufferSize);
            }
        }

        /// <summary>
        /// The buffer bytes retained by queued writes and by the batch the writer is
        /// sending, as a snapshot.
        /// </summary>
        internal long QueuedWriteBytes => Volatile.Read(ref m_queuedWriteBytes);

        /// <summary>
        /// How long the writer has been waiting for the transport to accept a send,
        /// or zero when it is not waiting.
        /// </summary>
        /// <remarks>
        /// A peer that stops reading (a TCP window of zero) keeps a send waiting
        /// indefinitely, and with it every queued response. The listener closes a
        /// channel whose send waited longer than the channel lifetime, also when a
        /// Session keeps the channel active otherwise.
        /// </remarks>
        internal TimeSpan GetWriteStallTime()
        {
            if (Volatile.Read(ref m_sendWaiting) == 0)
            {
                return TimeSpan.Zero;
            }
            TimeSpan elapsed = TimeProvider.GetElapsedTime(Volatile.Read(ref m_sendWaitStarted));
            return elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
        }

        /// <summary>
        /// Whether the receive loop stops reading while the write queue is full.
        /// </summary>
        /// <remarks>
        /// A server channel only writes responses to requests it read, so not reading
        /// lets TCP flow control slow a client that pipelines more requests than the
        /// responses it consumes. A client channel must keep reading: its writes are
        /// requests, and responses are what drains them.
        /// </remarks>
        protected virtual bool AppliesReceiveBackpressure => false;

        /// <summary>
        /// Completes when the write queue has room again, or right away when it has.
        /// </summary>
        private ValueTask WaitForWriteCapacityAsync(CancellationToken ct)
        {
            return AppliesReceiveBackpressure && ChannelFull
                ? WaitForWriteCapacitySlowAsync(ct)
                : default;
        }

        private async ValueTask WaitForWriteCapacitySlowAsync(CancellationToken ct)
        {
            // resume only once the queue has drained to the low-water mark, so the loop
            // reads a batch per wake-up instead of one request per completed write.
            while (!HasWriteCapacityToResume)
            {
                TaskCompletionSource<bool> waiter;
                lock (m_writeCapacityLock)
                {
                    waiter = m_writeCapacityWaiter ??=
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                // re-checked after publishing the waiter: a write that completed in
                // between saw no waiter and did not signal.
                if (HasWriteCapacityToResume)
                {
                    return;
                }

                using (ct.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetCanceled(), waiter))
                {
                    await waiter.Task.ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Whether a receive loop paused by a full write queue may read again.
        /// </summary>
        private bool HasWriteCapacityToResume =>
            !ChannelFull && Volatile.Read(ref m_activeWriteRequests) <= kResumeWriteCount &&
            Volatile.Read(ref m_queuedWriteBytes) <= WriteQueueByteLimit / 2;

        /// <summary>
        /// The queued-write count a paused receive loop resumes at (half the full mark).
        /// </summary>
        private const int kResumeWriteCount = 50;

        /// <summary>
        /// Releases a receive loop that waits for write capacity once the queue has room.
        /// </summary>
        private void SignalWriteCapacity()
        {
            if (Volatile.Read(ref m_writeCapacityWaiter) == null || !HasWriteCapacityToResume)
            {
                return;
            }
            TaskCompletionSource<bool>? waiter;
            lock (m_writeCapacityLock)
            {
                waiter = m_writeCapacityWaiter;
                m_writeCapacityWaiter = null;
            }
            waiter?.TrySetResult(true);
        }

        /// <summary>
        /// Indicates that admission cleanup must preserve the channel until outstanding writes finish.
        /// </summary>
        internal bool HasPendingWrites => Volatile.Read(ref m_activeWriteRequests) != 0;

        /// <summary>
        /// How long writes have been outstanding without the queue running empty,
        /// or zero when no write is outstanding.
        /// </summary>
        /// <remarks>
        /// Unlike <see cref="GetWriteStallTime"/>, which restarts with every batch the
        /// transport takes, this keeps growing while a peer reads slowly enough that a
        /// response is always queued or in the socket.
        /// </remarks>
        internal TimeSpan GetPendingWriteAge()
        {
            long since;
            lock (m_writeBacklogLock)
            {
                if (m_activeWriteRequests == 0)
                {
                    return TimeSpan.Zero;
                }
                since = m_writesPendingSince;
            }
            TimeSpan elapsed = TimeProvider.GetElapsedTime(since);
            return elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
        }

        /// <summary>
        /// Counts a write that <see cref="HandleWriteComplete"/> will complete.
        /// </summary>
        private void NoteWriteQueued()
        {
            // The count and the start of the backlog change together: writes
            // complete on other threads, several at a time when the transport
            // fails, and a write queued while the last ones complete must not
            // inherit the start of the backlog that just ended.
            lock (m_writeBacklogLock)
            {
                if (m_activeWriteRequests == 0)
                {
                    m_writesPendingSince = TimeProvider.GetTimestamp();
                }
                Interlocked.Increment(ref m_activeWriteRequests);
            }
        }

        /// <summary>
        /// Completes a write counted by <see cref="NoteWriteQueued"/>.
        /// </summary>
        private void NoteWriteCompleted()
        {
            lock (m_writeBacklogLock)
            {
                Interlocked.Decrement(ref m_activeWriteRequests);
            }
        }

        /// <summary>
        /// Dispatches a complete UASC <c>MessageChunk</c> pulled from the
        /// transport's receive loop into the channel pipeline.
        /// </summary>
        /// <param name="message">The chunk to dispatch.</param>
        /// <param name="ct">Cancels the dispatch.</param>
        /// <remarks>
        /// This is the path the receive loop takes. It exists so that the secure
        /// channel open path can await a private key served over a network; with
        /// a software key nothing suspends and the sequencing is the same as the
        /// synchronous path this replaces.
        /// </remarks>
        protected virtual async ValueTask OnChunkReceivedAsync(
            ArraySegment<byte> message,
            CancellationToken ct)
        {
            try
            {
                // a connection negotiated with Hello2 has its own chunk size
                // for the OpenSecureChannel messages.
                int receiveLimit = ReceiveBufferSize;
                if (ConnectionChunkSize > 0 &&
                    message.Count >= TcpMessageLimits.MessageTypeAndSize &&
                    TcpMessageType.IsType(
                        BitConverter.ToUInt32(message.GetArray(), message.Offset),
                        TcpMessageType.Open))
                {
                    receiveLimit = ConnectionChunkSize;
                }

                if (message.Count > receiveLimit)
                {
                    var result = ServiceResult.Create(
                        StatusCodes.BadTcpMessageTooLarge,
                        "Message size {0} bytes exceeds the negotiated receive buffer size of {1} bytes.",
                        message.Count,
                        receiveLimit);
                    BufferManager.ReturnBuffer(message.GetArray(), "OnChunkReceived");
                    OnTransportError(result);
                    return;
                }

                uint messageType = BitConverter.ToUInt32(message.GetArray(), message.Offset);

                if (!await HandleIncomingMessageAsync(messageType, message, ct)
                        .ConfigureAwait(false))
                {
                    BufferManager.ReturnBuffer(message.GetArray(), "OnChunkReceived");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                BufferManager.ReturnBuffer(message.Array, "OnChunkReceived");
            }
            catch (Exception e)
            {
                HandleMessageProcessingError(
                    e,
                    StatusCodes.BadTcpInternalError,
                    "An error occurred receiving a message.");
                BufferManager.ReturnBuffer(message.Array, "OnChunkReceived");
            }
        }

        /// <summary>
        /// Processes an incoming message.
        /// </summary>
        /// <param name="messageType">The UA TCP message type.</param>
        /// <param name="messageChunk">The chunk to process.</param>
        /// <param name="ct">Cancels the processing.</param>
        /// <returns>True if the implementor takes ownership of the buffer.</returns>
        protected virtual ValueTask<bool> HandleIncomingMessageAsync(
            uint messageType,
            ArraySegment<byte> messageChunk,
            CancellationToken ct)
        {
            return new ValueTask<bool>(false);
        }

        /// <summary>
        /// Handles an error parsing or verifying a message.
        /// </summary>
        protected void HandleMessageProcessingError(
            Exception e,
            StatusCode defaultCode,
            string format,
            params object[] args)
        {
            HandleMessageProcessingError(ServiceResult.Create(e, defaultCode, format, args));
        }

        /// <summary>
        /// Handles an error parsing or verifying a message.
        /// </summary>
        protected void HandleMessageProcessingError(
            StatusCode statusCode,
            string format,
            params object[] args)
        {
            HandleMessageProcessingError(ServiceResult.Create(statusCode, format, args));
        }

        /// <summary>
        /// Handles an error parsing or verifying a message.
        /// </summary>
        /// <remarks>
        /// The default reports the error to the log. A channel that has to act
        /// on it — fault, reconnect, fail the pending operation — does so at the
        /// point the error is detected rather than relying on this.
        /// </remarks>
        protected virtual void HandleMessageProcessingError(ServiceResult result)
        {
            m_logger.UaSCChannelMessageProcessingError(ChannelId, result);
        }

        /// <summary>
        /// Reports a fatal transport-level error (connection closed, framing
        /// error, etc.) from the receive loop into the channel pipeline.
        /// </summary>
        /// <remarks>
        /// Deliberately does not hold the gate. <see cref="HandleSocketError"/>
        /// tears the channel down, which notifies the listener, which disposes
        /// the channel — and disposal takes the gate. Each override takes the
        /// gate for the state it actually mutates instead.
        /// </remarks>
        protected virtual void OnTransportError(ServiceResult result)
        {
            HandleSocketError(result);
        }

        /// <summary>
        /// Reports a receive failure only if its transport and cancellation lifetime still belong to this channel.
        /// </summary>
        private protected virtual void OnTransportError(
            IUaSCByteTransport transport,
            ServiceResult result,
            CancellationToken ct)
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(Transport, transport))
            {
                OnTransportError(result);
            }
        }

        /// <summary>
        /// Handles a socket error.
        /// </summary>
        protected virtual void HandleSocketError(ServiceResult result)
        {
        }

        /// <summary>
        /// Starts the long-running receive loop that pulls UASC chunks from
        /// the current <see cref="Transport"/> and dispatches them into the
        /// channel via <see cref="OnChunkReceivedAsync"/>. Idempotent: subsequent
        /// calls are no-ops while a loop is already running on the current
        /// transport.
        /// </summary>
        protected internal virtual void StartReceiveLoop()
        {
            StartReceiveLoopWithBody(RunReceiveLoopAsync);
        }

        /// <summary>
        /// Installs the transport and its cancellation lifetime together and
        /// runs the supplied <paramref name="loopBody"/> on a background
        /// task. Used by <see cref="StartReceiveLoop"/> for the default
        /// long-running loop and by derived classes (e.g.
        /// <c>TcpReverseConnectChannel</c>) that need a one-shot variant
        /// (read a single ReverseHello chunk then exit so the transport
        /// can be handed off without aborting the underlying connection
        /// on cancellation - critical for WebSocket transports where
        /// <c>CancellationToken</c> on <c>WebSocket.ReceiveAsync</c>
        /// aborts the whole connection).
        /// </summary>
        protected void StartReceiveLoopWithBody(
            Func<IUaSCByteTransport, CancellationToken, Task> loopBody)
        {
            ReceiveLoop? previous;
            lock (m_receiveLoopLock)
            {
                IUaSCByteTransport? transport = Transport;
                if (transport == null ||
                    (m_receiveLoop is { IsCompleted: false } current &&
                        ReferenceEquals(current.Transport, transport)))
                {
                    return;
                }
                previous = m_receiveLoop;
                var loop = new ReceiveLoop(transport);
                m_receiveLoop = loop;
                if (!m_backgroundWork.Run(
                    nameof(StartReceiveLoop),
                    async shutdown =>
                    {
                        using CancellationTokenRegistration registration = shutdown.Register(loop.Cancel);
                        try
                        {
                            await loopBody(transport, loop.Token).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (m_receiveLoopLock)
                            {
                                if (ReferenceEquals(m_receiveLoop, loop))
                                {
                                    m_receiveLoop = null;
                                }
                            }
                            loop.Complete();
                        }
                    }))
                {
                    m_receiveLoop = null;
                    loop.Complete();
                }
            }
            previous?.Cancel();
        }

        /// <summary>
        /// Detaches the current <see cref="Transport"/> and signals the receive
        /// loop reading from it to stop, without waiting for it to finish. The
        /// returned transport is the caller's responsibility — the channel's own
        /// <see cref="Dispose(bool)"/> will no longer close it.
        /// </summary>
        /// <remarks>
        /// The synchronous counterpart to <see cref="DetachTransportAsync"/>,
        /// for the handover in <c>TcpServerChannel</c> that runs on the very
        /// receive loop being stopped and so cannot await it.
        /// </remarks>
        protected internal IUaSCByteTransport? DetachTransport()
        {
            return DetachTransport(out _);
        }

        /// <summary>
        /// Stops the channel's receive loop (if running), detaches the current
        /// <see cref="Transport"/> from the channel, and returns it. The
        /// returned transport is the caller's responsibility — the channel's
        /// own <see cref="Dispose(bool)"/> will no longer close it.
        /// </summary>
        /// <remarks>
        /// Used by the reverse-connect handoff in
        /// <c>TcpTransportListener.TransferListenerChannelAsync</c> so that
        /// the listener-side channel releases the socket cleanly before the
        /// client side starts its own receive loop on the same transport.
        /// </remarks>
        internal async ValueTask<IUaSCByteTransport?> DetachTransportAsync()
        {
            IUaSCByteTransport? transport = DetachTransport(out ReceiveLoop? loop);
            if (loop != null)
            {
                await loop.Completion.ConfigureAwait(false);
            }

            return transport;
        }

        /// <summary>
        /// Detaches the transport and cancels its receive loop without waiting for that loop to finish.
        /// </summary>
        internal IUaSCByteTransport? DetachTransportForHandoff()
        {
            return DetachTransport(out _);
        }

        /// <summary>
        /// Removes the transport and its receive-loop registration together, then requests loop cancellation.
        /// </summary>
        private IUaSCByteTransport? DetachTransport(out ReceiveLoop? loop)
        {
            IUaSCByteTransport? transport;
            lock (m_receiveLoopLock)
            {
                transport = Interlocked.Exchange(ref m_transport, null);
                loop = m_receiveLoop;
                m_receiveLoop = null;
            }
            loop?.Dispose();
            return transport;
        }

        /// <summary>
        /// Receives and dispatches chunks while the transport remains current, reporting receive and dispatch failures.
        /// </summary>
        /// <remarks>
        /// The requests that the received responses complete continue once the loop waits:
        /// every wait of the loop that goes pending runs them on the loop's thread (see
        /// <see cref="ResponseContinuationDeferral"/>).
        /// </remarks>
        private async Task RunReceiveLoopAsync(IUaSCByteTransport transport, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested && ReferenceEquals(Transport, transport))
                {
                    ArraySegment<byte> chunk;
                    try
                    {
                        // backpressure: do not read more requests while their responses
                        // cannot be written; the peer's sends block in TCP flow control.
                        await ResponseContinuationDeferral.AwaitAndComplete(WaitForWriteCapacityAsync(ct));
                        chunk = await ResponseContinuationDeferral.AwaitAndComplete(transport.ReceiveChunkAsync(ct));
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (ServiceResultException sre)
                    {
                        OnTransportError(transport, sre.Result, ct);
                        return;
                    }
                    catch (Exception ex)
                    {
                        OnTransportError(transport, ServiceResult.Create(
                            ex,
                            StatusCodes.BadTcpInternalError,
                            ex.Message), ct);
                        return;
                    }

                    if (ct.IsCancellationRequested || !ReferenceEquals(Transport, transport))
                    {
                        BufferManager.ReturnBuffer(chunk.Array, nameof(RunReceiveLoopAsync));
                        return;
                    }

                    try
                    {
                        // the responses in the chunk defer the continuations of their requests
                        ValueTask dispatch;
                        ResponseContinuationDeferral.Enter();
                        try
                        {
                            dispatch = OnChunkReceivedAsync(chunk, ct);
                        }
                        finally
                        {
                            ResponseContinuationDeferral.Exit();
                        }
                        await ResponseContinuationDeferral.AwaitAndComplete(dispatch);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        // Dispatching a chunk must never end the loop silently. The
                        // task this runs on is fire-and-forget, so an escaping
                        // exception would otherwise stop the channel receiving with no
                        // report at all, and the peer would simply time out.
                        OnTransportError(transport, ServiceResult.Create(
                            ex,
                            StatusCodes.BadTcpInternalError,
                            "An error occurred dispatching a received message."), ct);
                        return;
                    }
                }
            }
            finally
            {
                // A completion deferred by the last chunk goes to the pool. The loop ends
                // on the thread that dispatched that chunk, which holds the completion.
                ResponseContinuationDeferral.CompletePending(inline: false);
            }
        }

        /// <summary>
        /// Sends one complete UASC <c>MessageChunk</c> as a contiguous buffer
        /// through the current <see cref="Transport"/>. Returns to the caller
        /// immediately; the write completes asynchronously and reports its
        /// result via <see cref="HandleWriteComplete"/>.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// Thrown synchronously if no transport is attached.
        /// </exception>
        protected void BeginWriteMessage(ArraySegment<byte> buffer, object? state)
        {
            IUaSCByteTransport transport = m_transport
                ?? throw ServiceResultException.Create(
                    StatusCodes.BadConnectionClosed,
                    "The transport was closed by the remote application.");

            NoteWriteQueued();
            var chunk = new ArraySegment<byte>(buffer.GetArray(), buffer.Offset, buffer.Count);

            // Queued rather than started inline. The write completes by calling
            // HandleWriteComplete, which enters the gate, and the caller may be
            // holding it: started inline, the synchronous prologue would run on
            // the caller's stack, disclaim the caller's own entitlement and then
            // block on a gate that this very thread holds.
            QueueWrite(new PendingWrite(transport, chunk, state));
        }

        /// <summary>
        /// Sends one complete UASC <c>MessageChunk</c> gathered from multiple
        /// buffer segments through the current <see cref="Transport"/>.
        /// Returns to the caller immediately; the write completes
        /// asynchronously and reports its result via
        /// <see cref="HandleWriteComplete"/>.
        /// </summary>
        /// <remarks>
        /// The write takes the buffers over. A collection with a single buffer is
        /// written as that buffer: the collection is cleared and recycled before this
        /// method returns, and <see cref="HandleWriteComplete"/> reports the write with
        /// no buffers. Do not use the collection after the call.
        /// </remarks>
        protected void BeginWriteMessage(BufferCollection buffers, object? state)
        {
            NoteWriteQueued();

            IUaSCByteTransport? transport = m_transport;
            if (transport == null)
            {
                // The caller can hold the channel gate. Report asynchronously
                // because client write completion enters the same non-reentrant gate.
                ReportWriteComplete(
                    buffers,
                    state,
                    0,
                    ServiceResult.Create(
                        StatusCodes.BadConnectionClosed,
                        "The transport was closed by the remote application."));
                return;
            }

            // Queued rather than started inline, for the reason given in
            // BeginWriteMessage(ArraySegment{byte}, object).
            QueueWrite(CreateSealedWrite(transport, buffers, state));
        }

        /// <summary>
        /// Creates the write of a sealed message. A message in one chunk, which most are,
        /// is written as that chunk, and its collection is recycled for the chunks of a
        /// later message.
        /// </summary>
        /// <param name="transport">The transport.</param>
        /// <param name="buffers">The chunks. The write takes them over: the caller
        /// must not use the collection afterwards.</param>
        /// <param name="state">The state reported with the completed write.</param>
        private static PendingWrite CreateSealedWrite(
            IUaSCByteTransport transport,
            BufferCollection buffers,
            object? state)
        {
            if (buffers.Count == 1 && buffers[0].Array != null)
            {
                var write = new PendingWrite(transport, buffers[0], state);
                BufferCollection.Recycle(buffers);
                return write;
            }
            return new PendingWrite(transport, buffers, state);
        }

        /// <summary>
        /// Queues a message like <see cref="BeginWriteMessage(BufferCollection, object)"/> but
        /// leaves starting the writer to a caller that holds the gate: it starts the writer
        /// with <see cref="StartWriterInline"/> after it released the gate.
        /// </summary>
        /// <returns>True if the caller must start the writer.</returns>
        private protected bool BeginWriteMessageDeferred(BufferCollection buffers, object? state)
        {
            IUaSCByteTransport? transport = m_transport;
            if (transport == null)
            {
                BeginWriteMessage(buffers, state);
                return false;
            }
            NoteWriteQueued();
            return TryQueueWrite(CreateSealedWrite(transport, buffers, state));
        }

        /// <summary>
        /// Queues a write so that it runs off the caller's stack but still in
        /// the order the caller issued it.
        /// </summary>
        /// <remarks>
        /// Both matter. Running off the caller's stack is required because the
        /// write reports completion through <see cref="HandleWriteComplete"/>,
        /// which enters the gate the caller may be holding. Preserving order is
        /// required because sequence numbers are assigned in queue order (see
        /// <see cref="SendOrder"/>), and a peer rejects a chunk whose sequence
        /// number does not follow its predecessor. Independently queued work items
        /// carry no such guarantee,
        /// so the writes are queued and a single writer on the thread pool sends
        /// them one after the other; a write cannot start before the one issued
        /// before it has finished.
        /// </remarks>
        private void QueueWrite(PendingWrite write)
        {
            if (TryQueueWrite(write))
            {
                ScheduleWriter();
            }
        }

        /// <summary>
        /// Queues a write like <see cref="QueueWrite"/> but leaves starting the writer to the
        /// caller.
        /// </summary>
        /// <returns>True if the writer is not running and the caller must start it, with
        /// <see cref="StartWriterInline"/> once it holds neither the gate nor
        /// <see cref="SendOrder"/>, or with <see cref="ScheduleWriter"/>.</returns>
        private bool TryQueueWrite(PendingWrite write)
        {
            long retained = write.RetainedBytes;
            lock (m_writeQueueLock)
            {
                m_writeQueue.Enqueue(write);
                Volatile.Write(ref m_queuedWriteBytes, m_queuedWriteBytes + retained);
                if (m_writerRunning)
                {
                    return false;
                }
                m_writerRunning = true;
                return true;
            }
        }

        /// <summary>
        /// Queues a message encoded by <see cref="EncodeSymmetricMessage"/> for the
        /// writer, which seals it in queue order and sends it.
        /// </summary>
        /// <param name="message">The message. Ownership transfers when this
        /// returns <see langword="true"/>.</param>
        /// <param name="state">Reported to <see cref="HandleWriteComplete"/>.</param>
        /// <returns><see langword="false"/> when no transport is attached; the
        /// caller still owns the message.</returns>
        /// <remarks>
        /// The caller needs no lock: nothing ordered per channel is decided until
        /// the writer seals the message. See <see cref="SendOrder"/>.
        /// <para>
        /// The writer always starts on the pool, never on the caller's thread. Run
        /// on the thread that produced the first response, it sealed and sent
        /// batches of one message, which cost more send calls and serialised the
        /// signing on the producers; on four cores, encrypted, it lost 30 % of the
        /// throughput a pool-scheduled writer reaches with larger coalesced batches.
        /// </para>
        /// </remarks>
        private protected bool BeginWriteSymmetricMessage(
            in EncodedSymmetricMessage message,
            object? state)
        {
            IUaSCByteTransport? transport = m_transport;
            if (transport == null)
            {
                return false;
            }

            NoteWriteQueued();
            var write = new PendingWrite(transport, in message, state);
            long retained = write.RetainedBytes;

            long queued;
            bool startWriter;
            lock (m_writeQueueLock)
            {
                m_unsealedWriteQueue.Enqueue(write);
                queued = m_queuedWriteBytes + retained;
                Volatile.Write(ref m_queuedWriteBytes, queued);
                startWriter = !m_writerRunning;
                m_writerRunning = true;
            }

            if (startWriter)
            {
                ScheduleWriter();
            }
            if (AppliesReceiveBackpressure && queued > kWriteQueueHardLimitFactor * WriteQueueByteLimit)
            {
                ReportWriteQueueOverflow(transport, queued);
            }
            return true;
        }

        /// <summary>
        /// How many times <see cref="WriteQueueByteLimit"/> the queued responses of a server
        /// channel may retain before the channel is faulted.
        /// </summary>
        /// <remarks>
        /// Pausing the receive loop stops new requests, but handlers of requests read
        /// before the pause (held Publish requests, slow reads) still queue their responses.
        /// A peer that pipelines such requests and stops reading would otherwise grow the
        /// queue with every response that completes.
        /// </remarks>
        private const long kWriteQueueHardLimitFactor = 4;

        /// <summary>
        /// Faults the channel once its queued responses exceed the hard limit. The fault
        /// takes the gate, so it runs on the pool, as a failed write is reported.
        /// </summary>
        private void ReportWriteQueueOverflow(IUaSCByteTransport transport, long queued)
        {
            if (ReferenceEquals(Interlocked.Exchange(ref m_writeQueueOverflowTransport, transport), transport))
            {
                return;
            }
            m_logger.UaSCChannelWriteQueueOverflow(ChannelId, queued, WriteQueueByteLimit);
            var failure = ServiceResult.Create(
                StatusCodes.BadTcpNotEnoughResources,
                "The peer does not read the responses queued for it.");
            ReportTransportErrorOnPool(transport, failure);
        }

        /// <summary>
        /// Starts the writer that <see cref="TryQueueWrite"/> left to the caller on the
        /// calling thread. The caller must hold neither the gate (the write completes
        /// through <see cref="HandleWriteComplete"/>, which enters it) nor
        /// <see cref="SendOrder"/>.
        /// </summary>
        /// <remarks>
        /// A work item queued for the writer wakes a pool worker even when the issuing
        /// thread runs the item itself as it returns to the pool. That woken worker finds no
        /// work, and since .NET 11 a worker spins much longer before it blocks again
        /// (UnfairSemaphoreSpinLimit 70 to 1024), which cost 40 to 70 % more CPU per
        /// request. A caller that holds nothing sends on its own thread before it awaits the
        /// response, which is where the queued item ran as well.
        /// </remarks>
        private protected void StartWriterInline()
        {
            // the pool item did not flow the execution context either
            if (ExecutionContext.IsFlowSuppressed())
            {
                _ = RunWritesAsync();
                return;
            }
            using (ExecutionContext.SuppressFlow())
            {
                _ = RunWritesAsync();
            }
        }

        /// <summary>
        /// Starts the writer on the thread pool.
        /// </summary>
        private protected void ScheduleWriter()
        {
            // The execution context is not needed by the write and is not flowed.
            // The write goes to the local queue of the issuing thread, which picks
            // it up as soon as it returns to the pool (typically to await the
            // response), like the task continuation this replaces did.
#if NETCOREAPP3_0_OR_GREATER
            // the channel's own work item: queueing a delegate with a state allocates a
            // work item for every batch.
            WriterWorkItem workItem = m_writerWorkItem ??= new WriterWorkItem(this);
            ThreadPool.UnsafeQueueUserWorkItem(workItem, preferLocal: true);
#else
            ThreadPool.UnsafeQueueUserWorkItem(s_runWrites, this);
#endif
        }

#if NETCOREAPP3_0_OR_GREATER
        /// <summary>
        /// Starts the writer of a channel; one per channel, queued again for every batch.
        /// </summary>
        /// <remarks>
        /// At most one is queued at a time, since the writer is started only when it is
        /// not running.
        /// </remarks>
        private sealed class WriterWorkItem(UaSCUaBinaryChannel channel) : IThreadPoolWorkItem
        {
            /// <inheritdoc/>
            public void Execute()
            {
                _ = channel.RunWritesAsync();
            }
        }

        /// <summary>
        /// The work item that starts the writer, created when it is first queued.
        /// </summary>
        private WriterWorkItem? m_writerWorkItem;
#else
        private static readonly WaitCallback s_runWrites =
            static state => _ = ((UaSCUaBinaryChannel)state!).RunWritesAsync();
#endif

        /// <summary>
        /// Seals and sends the queued writes in order until the queue is empty.
        /// </summary>
        private async Task RunWritesAsync()
        {
            List<PendingWrite> batch = m_writeBatch;
            while (true)
            {
                bool numbered;
                bool idle;
                long sentBytes;
                lock (m_writeQueueLock)
                {
                    // the batch sent last no longer retains its buffers
                    sentBytes = m_writerBatchBytes;
                    if (sentBytes != 0)
                    {
                        m_writerBatchBytes = 0;
                        Volatile.Write(ref m_queuedWriteBytes, m_queuedWriteBytes - sentBytes);
                    }

                    idle = m_writeQueue.Count == 0 && m_unsealedWriteQueue.Count == 0;
                    if (idle)
                    {
                        m_writerRunning = false;
                        numbered = false;
                    }
                    else
                    {
                        // Writes numbered by their producers go out without the send
                        // order lock: each was queued under it, after the writes numbered
                        // before it. A client channel only queues such writes.
                        numbered = m_writeQueue.Count > 0 && TakeWriteBatch(batch, includeUnsealed: false);
                    }
                }

                if (sentBytes != 0)
                {
                    // a receive loop paused on the bytes may resume
                    SignalWriteCapacity();
                }
                if (idle)
                {
                    return;
                }

                if (numbered)
                {
                    DiscardWritesNumberedAfterGap(batch);
                }
                else
                {
                    // Sealing takes sequence numbers and the current token, so it runs
                    // under the send order lock, and in queue order. The batch is taken
                    // under the same lock: see SendOrder for why that orders the wire.
                    using (await SendOrder.EnterAsync().ConfigureAwait(false))
                    {
                        lock (m_writeQueueLock)
                        {
                            if (!TakeWriteBatch(batch, includeUnsealed: true))
                            {
                                m_writerRunning = false;
                                return;
                            }
                        }

                        DiscardWritesNumberedAfterGap(batch);
                        SealWriteBatch(batch);
                    }

                    ReportSequenceFailure();
                }

                if (batch.Count == 0)
                {
                    // every message in the batch failed to seal and was reported.
                    continue;
                }

                Task pending;
                if (batch.Count > 1)
                {
                    pending = WriteCoalescedAsync(batch[0].Transport, batch);
                }
                else
                {
                    PendingWrite write = batch[0];
                    batch.Clear();
                    pending = write.Buffers != null
                        ? WriteBuffersAsync(write.Transport, write.Buffers, write.State)
                        : WriteSingleChunkAsync(write.Transport, write.Chunk, write.BackingBuffer!, write.State);
                }
                if (pending.IsCompleted)
                {
                    // Observe a fault that escaped the write's own error handling, so
                    // that it cannot surface later as an unobserved task exception.
                    _ = pending.Exception;
                    continue;
                }
                // the transport did not take the batch right away: the peer may have
                // stopped reading, which the listener detects from how long this waits
                Volatile.Write(ref m_sendWaitStarted, TimeProvider.GetTimestamp());
                Volatile.Write(ref m_sendWaiting, 1);
                try
                {
                    await pending.ConfigureAwait(false);
                }
                catch
                {
                    // Observed only, as above; the write reported its own result.
                }
                Volatile.Write(ref m_sendWaiting, 0);

                // The await resumed on whichever thread completed the write. The
                // next write must start on the pool, not on that thread, which may
                // be one that holds a gate (an in-process peer, for instance).
                await Task.Yield();
            }
        }

        /// <summary>
        /// Takes the next writes to send together, the numbered ones first.
        /// </summary>
        /// <param name="batch">Receives the writes; empty on entry.</param>
        /// <param name="includeUnsealed">Whether unsealed writes may be taken; only
        /// a caller that holds <see cref="SendOrder"/> may number them.</param>
        /// <returns><see langword="false"/> when nothing is queued that may be taken.</returns>
        /// <remarks>
        /// Called under the write queue lock, and under <see cref="SendOrder"/> when
        /// <paramref name="includeUnsealed"/> is set. Every sealed write in the
        /// queue was numbered before the caller took <see cref="SendOrder"/>, so it
        /// goes out before the unsealed writes the caller is about to number. Writes
        /// queued behind the first one for the same transport go out with it in one
        /// vectored send, when the transport is a stream.
        /// </remarks>
        private bool TakeWriteBatch(List<PendingWrite> batch, bool includeUnsealed)
        {
            PendingWrite first;
            if (m_writeQueue.Count > 0)
            {
                first = m_writeQueue.Dequeue();
            }
            else if (includeUnsealed && m_unsealedWriteQueue.Count > 0)
            {
                first = m_unsealedWriteQueue.Dequeue();
            }
            else
            {
                return false;
            }

            batch.Add(first);

            if (first.Transport is IUaSCChunkCoalescing coalescing &&
                coalescing.CanCoalesceChunks)
            {
                while (m_writeQueue.Count > 0 &&
                    batch.Count < kMaxCoalescedWrites &&
                    ReferenceEquals(m_writeQueue.Peek().Transport, first.Transport))
                {
                    batch.Add(m_writeQueue.Dequeue());
                }

                // unsealed writes only once no sealed write is left ahead of them.
                while (includeUnsealed &&
                    m_writeQueue.Count == 0 &&
                    m_unsealedWriteQueue.Count > 0 &&
                    batch.Count < kMaxCoalescedWrites &&
                    ReferenceEquals(m_unsealedWriteQueue.Peek().Transport, first.Transport))
                {
                    batch.Add(m_unsealedWriteQueue.Dequeue());
                }
            }

            // the batch keeps its bytes counted until it is sent (RunWritesAsync)
            long retained = 0;
            for (int ii = 0; ii < batch.Count; ii++)
            {
                retained += batch[ii].RetainedBytes;
            }
            m_writerBatchBytes = retained;
            return true;
        }

        /// <summary>
        /// Seals the unsealed writes of a batch in order, and drops and reports
        /// those that cannot be sealed.
        /// </summary>
        /// <remarks>
        /// Called under <see cref="SendOrder"/>. A write that fails is reported as
        /// a failed write, after its chunks have been returned.
        /// <para>
        /// A message that fails after it took sequence numbers leaves a gap the
        /// peer rejects. The writer then numbers nothing more for that transport,
        /// and <see cref="RunWritesAsync"/> faults the channel once it has left
        /// the lock.
        /// </para>
        /// </remarks>
        private void SealWriteBatch(List<PendingWrite> batch)
        {
            int kept = 0;
            for (int ii = 0; ii < batch.Count; ii++)
            {
                PendingWrite write = batch[ii];
                if (write.TryGetUnsealed(out EncodedSymmetricMessage message))
                {
                    // A message queued for a transport the channel no longer uses (a
                    // reconnect replaced it, or the channel closed) is not numbered:
                    // after a reconnect the peer continues from the OpenSecureChannel
                    // response on the new transport and would see a gap. It is
                    // dropped like a write to the closed transport.
                    // After a message failed once it had taken sequence numbers, nothing
                    // more is numbered for that transport either: the peer would see the gap.
                    ChannelToken? token = CurrentToken;
                    if (token == null ||
                        !ReferenceEquals(write.Transport, m_transport) ||
                        ReferenceEquals(write.Transport, m_sequenceBrokenTransport))
                    {
                        message.Chunks.Release(BufferManager, nameof(SealWriteBatch));
                        ReportWriteComplete(
                            null,
                            write.State,
                            0,
                            ServiceResult.Create(
                                StatusCodes.BadSecureChannelClosed,
                                "The channel was closed before the message was sent."));
                        continue;
                    }

                    long numbered = Interlocked.Read(ref m_sequenceNumber);
                    try
                    {
                        // returns the chunks to the pool when it fails.
                        BufferCollection sealedChunks = SealSymmetricMessage(message, token);
                        write = CreateSealedWrite(write.Transport, sealedChunks, write.State);
                    }
                    catch (Exception ex)
                    {
                        m_logger.UaSCChannelSealFailed(ex, ChannelId, message.RequestId);
                        var failure = ServiceResult.Create(
                            ex,
                            StatusCodes.BadTcpInternalError,
                            "Could not secure the outgoing message.");
                        if (Interlocked.Read(ref m_sequenceNumber) != numbered)
                        {
                            // it failed after taking sequence numbers (its security failed).
                            m_sequenceBrokenTransport = write.Transport;
                            m_sequenceFailure = failure;
                        }
                        ReportWriteComplete(null, write.State, 0, failure);
                        continue;
                    }
                }

                batch[kept++] = write;
            }

            if (kept < batch.Count)
            {
                batch.RemoveRange(kept, batch.Count - kept);
            }
        }

        /// <summary>
        /// Drops the writes of a batch that their producers numbered for a transport
        /// on which a failed seal already left a gap in the sequence numbers.
        /// </summary>
        /// <remarks>
        /// A producer can number a message for that transport (an OpenSecureChannel
        /// response or a fault, or a client request) before the channel faults:
        /// <see cref="ReportSequenceFailure"/> faults it from the pool. Sent, it
        /// would reach the peer after the gap. The writer seals only once no write
        /// numbered by a producer is queued ahead, and producers cannot number while
        /// it holds <see cref="SendOrder"/>, so every such write queued for the
        /// broken transport was numbered after the gap. Unsealed writes are left to
        /// <see cref="SealWriteBatch"/>.
        /// </remarks>
        private void DiscardWritesNumberedAfterGap(List<PendingWrite> batch)
        {
            IUaSCByteTransport? broken = m_sequenceBrokenTransport;
            if (broken == null)
            {
                return;
            }

            int kept = 0;
            for (int ii = 0; ii < batch.Count; ii++)
            {
                PendingWrite write = batch[ii];
                if (!write.IsUnsealed && ReferenceEquals(write.Transport, broken))
                {
                    if (write.Buffers == null && write.BackingBuffer != null)
                    {
                        BufferManager.ReturnBuffer(write.BackingBuffer, nameof(DiscardWritesNumberedAfterGap));
                    }
                    ReportWriteComplete(
                        write.Buffers,
                        write.State,
                        0,
                        ServiceResult.Create(
                            StatusCodes.BadSecureChannelClosed,
                            "The channel was closed before the message was sent."));
                    continue;
                }

                batch[kept++] = write;
            }

            if (kept < batch.Count)
            {
                batch.RemoveRange(kept, batch.Count - kept);
            }
        }

        /// <summary>
        /// Faults the channel on the transport whose sequence numbers a failed seal
        /// left with a gap, once the writer no longer holds <see cref="SendOrder"/>.
        /// </summary>
        /// <remarks>
        /// The fault takes the gate, which comes before <see cref="SendOrder"/> in
        /// the lock order, so it runs on the pool, as a failed write is reported.
        /// It is ignored once a reconnect replaced the transport.
        /// </remarks>
        private void ReportSequenceFailure()
        {
            ServiceResult? failure = m_sequenceFailure;
            if (failure == null)
            {
                return;
            }

            m_sequenceFailure = null;
            ReportTransportErrorOnPool(m_sequenceBrokenTransport!, failure);
        }

        /// <summary>
        /// Reports a transport error on the thread pool.
        /// </summary>
        /// <remarks>
        /// A method of its own: a lambda that captures the locals of its caller makes the
        /// compiler allocate the closure on every call of that caller, also when it
        /// reports nothing. The writer checks for a failure after every batch.
        /// </remarks>
        private void ReportTransportErrorOnPool(IUaSCByteTransport transport, ServiceResult failure)
        {
            _ = Task.Run(() => OnTransportError(transport, failure, CancellationToken.None));
        }

        /// <summary>
        /// A write waiting for its turn: either one contiguous chunk with the
        /// buffer to return, a collection of buffers, or a message the writer
        /// still has to seal.
        /// </summary>
        /// <remarks>
        /// Every response is copied into the write queue, into the writer's batch and
        /// back after sealing, each time into an array on the heap with write barriers.
        /// The three kinds therefore share one payload reference and two integers
        /// (40 bytes on 64-bit, where separate fields for each kind took about 80).
        /// </remarks>
        private readonly struct PendingWrite
        {
            /// <summary>
            /// One contiguous chunk; its array is returned to the buffer manager.
            /// </summary>
            public PendingWrite(IUaSCByteTransport transport, ArraySegment<byte> chunk, object? state)
            {
                Transport = transport;
                State = state;
                m_payload = chunk.Array;
                m_offsetOrMessageType = chunk.Offset;
                m_countOrRequestId = (uint)chunk.Count;
                m_kind = kChunk;
            }

            /// <summary>
            /// A collection of buffers, numbered and secured.
            /// </summary>
            public PendingWrite(IUaSCByteTransport transport, BufferCollection buffers, object? state)
            {
                Transport = transport;
                State = state;
                m_payload = buffers;
                m_offsetOrMessageType = 0;
                m_countOrRequestId = 0;
                m_kind = kBuffers;
            }

            /// <summary>
            /// A message the writer still has to seal.
            /// </summary>
            public PendingWrite(IUaSCByteTransport transport, in EncodedSymmetricMessage message, object? state)
            {
                Transport = transport;
                State = state;
                m_payload = message.Chunks;
                m_offsetOrMessageType = unchecked((int)message.MessageType);
                m_countOrRequestId = message.RequestId;
                m_kind = (byte)(kUnsealed |
                    (message.IsRequest ? kIsRequest : 0) |
                    (message.Aborted ? kAborted : 0));
            }

            public IUaSCByteTransport Transport { get; }
            public object? State { get; }

            /// <summary>
            /// The chunk of a single-chunk write, empty otherwise.
            /// </summary>
            public ReadOnlyMemory<byte> Chunk => m_kind == kChunk
                ? new ReadOnlyMemory<byte>((byte[]?)m_payload, m_offsetOrMessageType, (int)m_countOrRequestId)
                : default;

            /// <summary>
            /// The array of a single-chunk write, to return to the buffer manager.
            /// </summary>
            public byte[]? BackingBuffer => m_kind == kChunk ? (byte[]?)m_payload : null;

            /// <summary>
            /// The buffers of a sealed write of buffers.
            /// </summary>
            public BufferCollection? Buffers => m_kind == kBuffers ? (BufferCollection)m_payload! : null;

            /// <summary>
            /// Whether the message still has to be sealed.
            /// </summary>
            public bool IsUnsealed => (m_kind & kUnsealed) != 0;

            /// <summary>
            /// The bytes of the buffers the write retains until it is sent: the length of
            /// each array, which is what stays allocated, not the bytes in use.
            /// </summary>
            public long RetainedBytes
            {
                get
                {
                    if (m_kind == kChunk)
                    {
                        return ((byte[]?)m_payload)?.Length ?? 0;
                    }
                    var buffers = (BufferCollection?)m_payload;
                    if (buffers == null)
                    {
                        return 0;
                    }
                    long retained = 0;
                    for (int ii = 0; ii < buffers.Count; ii++)
                    {
                        ArraySegment<byte> buffer = buffers[ii];
                        retained += buffer.Array?.Length ?? buffer.Count;
                    }
                    return retained;
                }
            }

            /// <summary>
            /// The message still to seal, if any.
            /// </summary>
            public bool TryGetUnsealed(out EncodedSymmetricMessage message)
            {
                if (!IsUnsealed)
                {
                    message = default;
                    return false;
                }

                message = new EncodedSymmetricMessage(
                    unchecked((uint)m_offsetOrMessageType),
                    m_countOrRequestId,
                    (m_kind & kIsRequest) != 0,
                    (m_kind & kAborted) != 0,
                    (BufferCollection)m_payload!);
                return true;
            }

            private const byte kChunk = 1;
            private const byte kBuffers = 2;
            private const byte kUnsealed = 4;
            private const byte kIsRequest = 8;
            private const byte kAborted = 16;

            /// <summary>
            /// The chunk's array, or the buffers (sealed or not).
            /// </summary>
            private readonly object? m_payload;
            private readonly int m_offsetOrMessageType;
            private readonly uint m_countOrRequestId;
            private readonly byte m_kind;
        }

        /// <summary>
        /// Sends a message on the caller's stack instead of queuing it.
        /// </summary>
        /// <param name="buffer">The encoded message. Ownership transfers.</param>
        /// <exception cref="ServiceResultException">
        /// Thrown synchronously if no transport is attached.
        /// </exception>
        /// <remarks>
        /// Reserved for the terminal error message a faulting channel sends
        /// immediately before closing its transport. A queued write would be
        /// discarded by that close, and the peer would see the connection drop
        /// rather than the reason for it. The send is not awaited: it may wait
        /// for the transport's send lock (a queued write still holds it) or for
        /// the socket, so the caller closes the transport with
        /// <see cref="CloseTransport"/>, which waits for this send first.
        /// <para>
        /// This deliberately does not report through
        /// <see cref="HandleWriteComplete"/>, and touches the gate only to
        /// disclaim what it inherited. Reporting would enter the gate — which
        /// the caller holds — from a continuation that may resume on another
        /// thread, and that is precisely the deadlock queuing exists to avoid.
        /// Nothing is owed to a channel that is already faulted beyond returning
        /// the buffer.
        /// </para>
        /// </remarks>
        protected void WriteMessageInline(ArraySegment<byte> buffer)
        {
            IUaSCByteTransport transport = m_transport
                ?? throw ServiceResultException.Create(
                    StatusCodes.BadConnectionClosed,
                    "The transport was closed by the remote application.");

            ReadOnlyMemory<byte> chunk = new(buffer.GetArray(), buffer.Offset, buffer.Count);

            Volatile.Write(
                ref m_terminalWrite,
                new TerminalWrite(
                    transport,
                    SendInlineAsync(transport, chunk, buffer.GetArray(), GetErrorDelay(transport)?.Elapsed)));
        }

        private Task? GetTerminalWrite(IUaSCByteTransport transport)
        {
            // the send on an earlier transport does not concern the one of a reconnect.
            return Volatile.Read(ref m_terminalWrite) is { } write && ReferenceEquals(write.Transport, transport)
                ? write.Completion
                : null;
        }

        /// <summary>
        /// Holds back the terminal error message and the close of a transport until the delay
        /// elapsed. Neither waits on the caller's stack.
        /// </summary>
        private protected void SetErrorDelay(TransportErrorDelay.Pending? delay)
        {
            Volatile.Write(ref m_errorDelay, delay);
        }

        /// <summary>
        /// Stops holding back the close when no error message is sent, and no longer counts
        /// the connection as waiting for it.
        /// </summary>
        private protected void CancelErrorDelay()
        {
            Interlocked.Exchange(ref m_errorDelay, null)?.End();
        }

        private TransportErrorDelay.Pending? GetErrorDelay(IUaSCByteTransport transport)
        {
            // a delay of an earlier transport does not concern the one of a reconnect.
            return Volatile.Read(ref m_errorDelay) is { } delay && ReferenceEquals(delay.Transport, transport)
                ? delay
                : null;
        }

        /// <summary>
        /// Closes a transport of this channel once the terminal error message
        /// started by <see cref="WriteMessageInline"/> has been sent.
        /// </summary>
        /// <remarks>
        /// Closing cancels a send that still waits for the transport's send lock
        /// and disposes the socket under a send in flight, so the peer would see
        /// the connection drop without the error message (OPC 10000-6 §7.1.5:
        /// the error is sent, then the connection closed). If no terminal send
        /// is pending the transport closes at once; otherwise it closes when the
        /// send completes, after <see cref="s_terminalWriteTimeout"/> at the
        /// latest. A delay set with <see cref="SetErrorDelay"/> elapses first.
        /// </remarks>
        protected void CloseTransport(IUaSCByteTransport? transport)
        {
            if (transport == null)
            {
                // A concurrent dispose can detach and close the transport before the fault set
                // the delay. The connection is counted until the delay ends, so end it here.
                if (Volatile.Read(ref m_errorDelay) is not { Closes: true } detached)
                {
                    return;
                }
                transport = detached.Transport;
                if (GetTerminalWrite(transport) == null)
                {
                    // No Error message waits for the delay.
                    CloseDelayedTransport(transport, detached);
                    return;
                }
            }

            TransportErrorDelay.Pending? delay = GetErrorDelay(transport);
            if (delay is { Closes: false })
            {
                // The channel was kept for a reconnect and is now reclaimed or disposed.
                // Nothing would count its socket while the Error message waits for the delay
                // or is still being sent, so the socket is released at once.
                delay.End();
                transport.Close();
                return;
            }

            Task? pending = GetTerminalWrite(transport);
            if (delay is null or { Elapsed.IsCompleted: true } && pending is null or { IsCompleted: true })
            {
                CloseDelayedTransport(transport, delay);
                return;
            }

            _ = CloseAfterTerminalWriteAsync(transport, pending, delay);
        }

        private static void CloseDelayedTransport(
            IUaSCByteTransport transport,
            TransportErrorDelay.Pending? delay)
        {
            try
            {
                transport.Close();
            }
            finally
            {
                // only now the connection no longer holds a socket of the listener.
                delay?.End();
            }
        }

        private async Task CloseAfterTerminalWriteAsync(
            IUaSCByteTransport transport,
            Task? pending,
            TransportErrorDelay.Pending? delay)
        {
            try
            {
                if (delay != null)
                {
                    // never faults, see TransportErrorDelay.Pending.Elapsed.
                    await delay.Elapsed.ConfigureAwait(false);
                }
                if (pending is { IsCompleted: false })
                {
                    // SendInlineAsync never faults; WhenAny never throws.
                    await Task.WhenAny(pending, TimeProvider.Delay(s_terminalWriteTimeout)).ConfigureAwait(false);
                }
            }
            finally
            {
                CloseDelayedTransport(transport, delay);
            }
        }

        private async Task SendInlineAsync(
            IUaSCByteTransport transport,
            ReadOnlyMemory<byte> chunk,
            byte[] backingBuffer,
            Task<bool>? delay)
        {
            try
            {
                if (delay != null && !await delay.ConfigureAwait(false))
                {
                    // the connection was closed before the delay elapsed.
                    return;
                }
                await transport.SendChunkAsync(chunk, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The channel is already faulted and the caller is closing it;
                // failing to deliver the reason changes nothing it can act on.
                m_logger.UaSCChannelTerminalWriteFailed(ex, ChannelId);
            }
            finally
            {
                try
                {
                    if (backingBuffer != null)
                    {
                        BufferManager.ReturnBuffer(backingBuffer, "SendInlineAsync");
                    }
                }
                catch
                {
                    // Best-effort: a double-return throws but must not escape a
                    // fire-and-forget send.
                }
            }
        }

        private async Task WriteSingleChunkAsync(
            IUaSCByteTransport transport,
            ReadOnlyMemory<byte> chunk,
            byte[] backingBuffer,
            object? state)
        {
            ServiceResult result = ServiceResult.Good;
            int sent = chunk.Length;
            try
            {
                await transport.SendChunkAsync(chunk, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException sre)
            {
                sent = 0;
                result = sre.Result;
            }
            catch (Exception ex)
            {
                sent = 0;
                result = ServiceResult.Create(
                    ex,
                    StatusCodes.BadTcpInternalError,
                    "Unexpected error during write operation.");
            }
            finally
            {
                try
                {
                    if (backingBuffer != null)
                    {
                        BufferManager.ReturnBuffer(backingBuffer, "WriteChunkAsync");
                    }
                }
                catch
                {
                    // Best-effort: a double-return throws but should not mask the write result.
                }
                ReportWriteComplete(null, state, sent, result);
            }
        }

        /// <summary>
        /// Sends several queued writes in one vectored send, then reports each
        /// of them in order: with its own size when the send succeeded, and with
        /// the error for all of them when it failed, since the bytes that reached
        /// the transport cannot be attributed to a write.
        /// </summary>
        /// <param name="transport">The transport all writes in the batch target.</param>
        /// <param name="batch">The writes, in queue order. Cleared on return.</param>
        private async Task WriteCoalescedAsync(
            IUaSCByteTransport transport,
            List<PendingWrite> batch)
        {
            BufferCollection gathered = m_writeBatchBuffers;
            ServiceResult result = ServiceResult.Good;
            try
            {
                foreach (PendingWrite write in batch)
                {
                    if (write.Buffers != null)
                    {
                        gathered.AddRange(write.Buffers);
                    }
                    else
                    {
                        gathered.Add(GetSegment(write.Chunk));
                    }
                }
                await transport.SendChunkAsync(gathered, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException sre)
            {
                result = sre.Result;
            }
            catch (Exception ex)
            {
                result = ServiceResult.Create(
                    ex,
                    StatusCodes.BadTcpInternalError,
                    "Unexpected error during write operation.");
            }
            finally
            {
                gathered.Clear();
                bool good = ServiceResult.IsGood(result);
                foreach (PendingWrite write in batch)
                {
                    int sent;
                    if (write.Buffers != null)
                    {
                        sent = good ? write.Buffers.TotalSize : 0;
                    }
                    else
                    {
                        sent = good ? write.Chunk.Length : 0;
                        try
                        {
                            if (write.BackingBuffer != null)
                            {
                                BufferManager.ReturnBuffer(write.BackingBuffer, "WriteChunkAsync");
                            }
                        }
                        catch
                        {
                            // Best-effort, as in WriteSingleChunkAsync.
                        }
                    }
                    ReportWriteComplete(write.Buffers, write.State, sent, result);
                }
                batch.Clear();
            }

            static ArraySegment<byte> GetSegment(ReadOnlyMemory<byte> chunk)
            {
                if (!MemoryMarshal.TryGetArray(chunk, out ArraySegment<byte> segment))
                {
                    // BeginWriteMessage always wraps an array.
                    throw new InvalidOperationException("The chunk does not wrap an array.");
                }
                return segment;
            }
        }

        private async Task WriteBuffersAsync(
            IUaSCByteTransport transport,
            BufferCollection buffers,
            object? state)
        {
            ServiceResult result = ServiceResult.Good;
            int sent = buffers.TotalSize;
            try
            {
                await transport.SendChunkAsync(buffers, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException sre)
            {
                sent = 0;
                result = sre.Result;
            }
            catch (Exception ex)
            {
                sent = 0;
                result = ServiceResult.Create(
                    ex,
                    StatusCodes.BadTcpInternalError,
                    "Unexpected error during write operation.");
            }
            finally
            {
                ReportWriteComplete(buffers, state, sent, result);
            }
        }

        /// <summary>
        /// Reports a completed write without holding up the writes queued behind
        /// it.
        /// </summary>
        /// <remarks>
        /// The write queue exists to keep chunks in the order their sequence
        /// numbers were assigned, which only concerns reaching the transport.
        /// Reporting completion does not, and the client channel implements a
        /// failed write by entering the gate — so reporting a failure inline
        /// would make every subsequent write on the channel wait for a
        /// contended gate, throttling a busy publisher badly enough to change
        /// its behaviour. A successful write only updates counters and returns
        /// buffers, so it is reported inline.
        /// </remarks>
        private void ReportWriteComplete(
            BufferCollection? buffers,
            object? state,
            int sent,
            ServiceResult result)
        {
            if (ServiceResult.IsGood(result))
            {
                try
                {
                    HandleWriteComplete(buffers, state, sent, result);
                }
                catch (Exception ex)
                {
                    m_logger.UaSCChannelWriteCompletionFailed(ex, ChannelId);
                }
                return;
            }

            ReportWriteFailure(buffers, state, sent, result);
        }

        /// <summary>
        /// Reports a failed write on the thread pool. A separate method, so that
        /// the closure is only allocated for a failure.
        /// </summary>
        private void ReportWriteFailure(
            BufferCollection? buffers,
            object? state,
            int sent,
            ServiceResult result)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    HandleWriteComplete(buffers, state, sent, result);
                }
                catch (Exception ex)
                {
                    m_logger.UaSCChannelWriteCompletionFailed(ex, ChannelId);
                }
            });
        }

        /// <summary>
        /// Called after a write operation completes.
        /// </summary>
        /// <remarks>
        /// <paramref name="buffers"/> is null for a write of a single buffer, which
        /// includes every message sent in one chunk; that buffer was already returned.
        /// </remarks>
        protected virtual void HandleWriteComplete(
            BufferCollection? buffers,
            object? state,
            int bytesWritten,
            ServiceResult result)
        {
            // Communication is active on the channel
            UpdateLastActiveTime();

            buffers?.Release(BufferManager, "WriteOperation");
            NoteWriteCompleted();
            SignalWriteCapacity();
        }

        /// <summary>
        /// Writes an error to a stream.
        /// </summary>
        protected static void WriteErrorMessageBody(BinaryEncoder encoder, ServiceResult error)
        {
            WriteErrorMessageBody(encoder, error, TcpMessageLimits.MaxErrorReasonLength);
        }

        /// <summary>
        /// Writes an error to a stream, truncating the reason to at most
        /// <paramref name="maxReasonLength"/> UTF-8 bytes.
        /// </summary>
        internal static void WriteErrorMessageBody(
            BinaryEncoder encoder,
            ServiceResult error,
            int maxReasonLength)
        {
            // OPC 10000-6 §7.1.2.5: the Reason shall not be more than 4096 bytes.
            string? reason = TruncateUtf8(
                error.LocalizedText.Text,
                Math.Min(maxReasonLength, TcpMessageLimits.MaxErrorReasonLength));

            encoder.WriteStatusCode(null, error.StatusCode);
            encoder.WriteString(null, reason);
        }

        /// <summary>
        /// Truncates a string so that its UTF-8 form is at most
        /// <paramref name="maxByteCount"/> bytes, without splitting a
        /// surrogate pair.
        /// </summary>
        internal static string? TruncateUtf8(string? text, int maxByteCount)
        {
            if (text == null || Encoding.UTF8.GetByteCount(text) <= maxByteCount)
            {
                return text;
            }

            int byteCount = 0;
            int length = 0;
            while (length < text.Length)
            {
                char current = text[length];
                int charCount = 1;
                int scalarByteCount;
                if (char.IsHighSurrogate(current) &&
                    length + 1 < text.Length &&
                    char.IsLowSurrogate(text[length + 1]))
                {
                    charCount = 2;
                    scalarByteCount = 4;
                }
                else if (current < 0x80)
                {
                    scalarByteCount = 1;
                }
                else if (current < 0x800)
                {
                    scalarByteCount = 2;
                }
                else
                {
                    // includes a lone surrogate, encoded as U+FFFD.
                    scalarByteCount = 3;
                }

                if (byteCount + scalarByteCount > maxByteCount)
                {
                    break;
                }

                byteCount += scalarByteCount;
                length += charCount;
            }

            return text[..length];
        }

        /// <summary>
        /// Reads an error from a stream.
        /// </summary>
        protected static ServiceResult ReadErrorMessageBody(BinaryDecoder decoder)
        {
            // read the status code.
            uint statusCode = decoder.ReadUInt32(null);

            string? reason = null;

            // ensure the reason does not exceed the limits in the protocol.
            int reasonLength = decoder.ReadInt32(null);

            if (reasonLength is > 0 and <= TcpMessageLimits.MaxErrorReasonLength)
            {
                byte[] reasonBytes = new byte[reasonLength];

                for (int ii = 0; ii < reasonLength; ii++)
                {
                    reasonBytes[ii] = decoder.ReadByte(null);
                }

                reason = Encoding.UTF8.GetString(reasonBytes, 0, reasonLength);
            }

            reason ??= new ServiceResult(statusCode).ToString();

            return new ServiceResult(
                null,
                statusCode,
                LocalizedText.From(Utils.Format("Error received from remote host: {0}", reason)),
                reason);
        }

        /// <summary>
        /// Checks if the message limits have been exceeded.
        /// </summary>
        protected bool MessageLimitsExceeded(bool isRequest, int messageSize, int chunkCount)
        {
            if (isRequest)
            {
                if (MaxRequestChunkCount > 0 && MaxRequestChunkCount < chunkCount)
                {
                    return true;
                }

                if (MaxRequestMessageSize > 0 && MaxRequestMessageSize < messageSize)
                {
                    return true;
                }
            }
            else
            {
                if (MaxResponseChunkCount > 0 && MaxResponseChunkCount < chunkCount)
                {
                    return true;
                }

                if (MaxResponseMessageSize > 0 && MaxResponseMessageSize < messageSize)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Updates the message type stored in the message header.
        /// </summary>
        protected static void UpdateMessageType(byte[] buffer, int offset, uint messageType)
        {
            buffer[offset++] = (byte)(messageType & 0x000000FF);
            buffer[offset++] = (byte)((messageType & 0x0000FF00) >> 8);
            buffer[offset++] = (byte)((messageType & 0x00FF0000) >> 16);
            buffer[offset] = (byte)((messageType & 0xFF000000) >> 24);
        }

        /// <summary>
        /// Updates the message size stored in the message header.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        protected static void UpdateMessageSize(byte[] buffer, int offset, int messageSize)
        {
            if (offset >= int.MaxValue - 4)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            offset += 4;

            buffer[offset++] = (byte)(messageSize & 0x000000FF);
            buffer[offset++] = (byte)((messageSize & 0x0000FF00) >> 8);
            buffer[offset++] = (byte)((messageSize & 0x00FF0000) >> 16);
            buffer[offset] = (byte)((messageSize & 0xFF000000) >> 24);
        }

        /// <summary>
        /// Serialises access to the channel's state.
        /// </summary>
        /// <remarks>
        /// This replaces the monitor the channel used to serialise its state on.
        /// A monitor cannot be held across an <see langword="await"/>, and the
        /// secure channel open path has to await once a private key may be served
        /// over a network.
        /// <para>
        /// Unlike a monitor it is <b>not re-entrant</b>. A method that runs with
        /// the gate held must call the lock-free <c>Core</c> variant of anything
        /// that would otherwise take it again.
        /// </para>
        /// </remarks>
        internal ChannelGate Gate { get; } = new();

        /// <summary>
        /// Orders the sequence numbers of outgoing chunks with the order they
        /// reach the transport, and guards the token the writer secures them with.
        /// </summary>
        /// <remarks>
        /// OPC 10000-6 §6.7.2.4 requires the sequence numbers on the wire to
        /// increase by one per chunk, and a message's chunks to be contiguous.
        /// Messages are numbered in one of two ways, both under this lock:
        /// <list type="bullet">
        /// <item>The writer seals unsealed messages
        /// (<see cref="BeginWriteSymmetricMessage"/>) while it holds the lock,
        /// in queue order, after taking them from the queue under it.</item>
        /// <item>A producer that numbers its own message (asymmetric messages,
        /// <see cref="WriteSymmetricMessage"/>) holds the lock from taking the
        /// numbers until the message is in the queue of sealed writes, unless its
        /// channel queues no unsealed messages and orders those producers itself
        /// (the client, under its gate).</item>
        /// </list>
        /// The writer sends every sealed write ahead of the unsealed ones it takes
        /// with them, so a write numbered by a producer — necessarily before the
        /// writer took the lock — precedes the numbers the writer assigns, and one
        /// writer sends batches one after the other. Sealed writes alone the writer
        /// takes without the lock: they are in the queue in the order of their
        /// numbers, and a write still being numbered under the lock is queued after
        /// them. Messages without sequence numbers (Hello, Acknowledge,
        /// ReverseHello, Error) need no lock.
        /// <para>
        /// Token changes that can dispose a token take the lock too, so the writer
        /// never secures a chunk with a disposed token. Lock order: <see cref="Gate"/>,
        /// then this, then the write queue lock. Nothing takes the gate while
        /// holding this.
        /// </para>
        /// </remarks>
        internal ChannelGate SendOrder { get; } = new();

        /// <summary>
        /// The byte-level transport that carries UASC chunks for the channel.
        /// Set by listener channels after a successful accept/connect, by
        /// client channels after <c>ConnectAsync</c>, or by reverse-connect
        /// flows after the inbound TCP handshake completes.
        /// </summary>
        protected internal IUaSCByteTransport? Transport
        {
            get => Volatile.Read(ref m_transport);
            set => Volatile.Write(ref m_transport, value);
        }

        /// <summary>
        /// Whether the client channel uses a reverse hello socket.
        /// </summary>
        protected internal bool ReverseSocket { get; set; }

        /// <summary>
        /// The buffer manager for the channel.
        /// </summary>
        protected BufferManager BufferManager { get; }

        /// <summary>
        /// The resource quotas for the channel.
        /// </summary>
        protected ChannelQuotas Quotas { get; }

        /// <summary>
        /// The security policies the channel negotiates against. This is the
        /// registry the application configured, or
        /// <see cref="SecurityPolicies.Default"/> when it configured none.
        /// </summary>
        protected ISecurityPolicyRegistry SecurityPolicyRegistry
            => Quotas.SecurityPolicyRegistry ?? SecurityPolicies.Default;

        /// <summary>
        /// The size of the receive buffer.
        /// </summary>
        protected int ReceiveBufferSize { get; set; }

        /// <summary>
        /// The size of the send buffer.
        /// </summary>
        protected int SendBufferSize { get; set; }

        /// <summary>
        /// The size of the chunks of the OpenSecureChannel messages, in both
        /// directions, if the connection was negotiated with the Hello2 and
        /// Acknowledge2 messages (RevisedConnectionChunkSize). Zero for a
        /// connection negotiated with Hello and Acknowledge, which has one
        /// buffer size per direction for all messages.
        /// </summary>
        protected int ConnectionChunkSize { get; set; }

        /// <summary>
        /// Whether the connection was negotiated with the Hello2 and
        /// Acknowledge2 messages.
        /// </summary>
        protected bool UsesHello2 => ConnectionChunkSize > 0;

        /// <summary>
        /// The largest OpenSecureChannel message chunk the channel sends.
        /// </summary>
        protected int AsymmetricSendBufferSize =>
            ConnectionChunkSize > 0 ? ConnectionChunkSize : SendBufferSize;

        /// <summary>
        /// The largest OpenSecureChannel message chunk the channel accepts.
        /// </summary>
        protected int AsymmetricReceiveBufferSize =>
            ConnectionChunkSize > 0 ? ConnectionChunkSize : ReceiveBufferSize;

        /// <summary>
        /// The maximum size for a request message.
        /// </summary>
        protected int MaxRequestMessageSize { get; set; }

        /// <summary>
        /// The maximum number of chunks per request message.
        /// </summary>
        protected int MaxRequestChunkCount { get; set; }

        /// <summary>
        /// The maximum size for a response message.
        /// </summary>
        protected int MaxResponseMessageSize { get; set; }

        /// <summary>
        /// The maximum number of chunks per response message.
        /// </summary>
        protected int MaxResponseChunkCount { get; set; }

        /// <summary>
        /// The state of the channel.
        /// </summary>
        protected TcpChannelState State
        {
            get => (TcpChannelState)m_state;
            set
            {
                if (Interlocked.Exchange(ref m_state, (int)value) != (int)value)
                {
                    m_logger.UaSCChannelLog6(ChannelId, value);
                }
                if (value == TcpChannelState.Open && Transport is IUaSCHandshakeCompletionSource completion)
                {
                    completion.CompleteHandshake();
                }
            }
        }

        /// <summary>
        /// The identifier assigned to the channel by the server.
        /// </summary>
        protected uint ChannelId
        {
            get => Id;
            set
            {
                Id = value;
                GlobalChannelId = Utils.Format("{0}-{1}", m_contextId, Id);
            }
        }

        /// <summary>
        /// A class that stores the state for a write operation.
        /// </summary>
        protected class WriteOperation : ChannelAsyncOperation<int>
        {
            /// <summary>
            /// Initializes the object with a callback
            /// </summary>
            public WriteOperation(int timeout, AsyncCallback? callback, object? asyncState, ILogger logger)
                : this(timeout, callback, asyncState, logger, null)
            {
            }

            /// <summary>
            /// Initializes the object with a callback and supplied
            /// <see cref="TimeProvider"/>.
            /// </summary>
            public WriteOperation(
                int timeout,
                AsyncCallback? callback,
                object? asyncState,
                ILogger logger,
                TimeProvider? timeProvider)
                : base(timeout, callback, asyncState, logger, timeProvider)
            {
            }

            /// <summary>
            /// Initializes the object without a timer of its own: the channel
            /// times it out once <paramref name="timeoutDeadline"/> has passed.
            /// </summary>
            internal WriteOperation(
                AsyncCallback? callback,
                object? asyncState,
                ILogger logger,
                TimeProvider timeProvider,
                long timeoutDeadline)
                : base(callback, asyncState, logger, timeProvider, timeoutDeadline)
            {
            }

            /// <summary>
            /// Creates an operation that its channel reuses for later requests once
            /// <see cref="TryRelease"/> released both of its holds. Use
            /// <see cref="TryRenew"/> to start each use.
            /// </summary>
            internal WriteOperation(ILogger logger, TimeProvider timeProvider)
                : base(null, null, logger, timeProvider, long.MaxValue)
            {
                IsPooled = true;
            }

            /// <summary>
            /// The request id associated with the operation.
            /// </summary>
            /// <remarks>
            /// The operation's use id: a pooled operation changes it for each use, and to 0,
            /// which is never a request id, while it is in the pool.
            /// </remarks>
            public uint RequestId
            {
                get => UseId;
                set => UseId = value;
            }

            /// <summary>
            /// The body of the request or response associated with the operation.
            /// </summary>
            public IEncodeable? MessageBody { get; set; }

            /// <summary>
            /// Whether the channel reuses the operation once it is released.
            /// </summary>
            /// <remarks>
            /// A channel looks up a pending operation by its request id and may complete
            /// it after the operation's request has ended (a response or timeout that races
            /// a cancelled wait). A pooled operation may serve another request by then, so
            /// those completions name the request id they are for: see
            /// <see cref="TryFault"/>, <see cref="TryCompleteResponse"/> and
            /// <see cref="TimeOutIfExpired(uint, long)"/>.
            /// </remarks>
            internal bool IsPooled { get; }

            /// <summary>
            /// Starts a use of a pooled operation for a request; both holds are taken.
            /// </summary>
            /// <returns><see langword="false"/> when the operation cannot be reused.</returns>
            internal bool TryRenew(uint requestId, long timeoutDeadline)
            {
                // the operation is not shared while it is renewed: the request is not sent yet
                if (!TryRenewUse(requestId, timeoutDeadline))
                {
                    return false;
                }
                MessageBody = null;
                Volatile.Write(ref m_holds, kWaitHold | kWriteHold);
                return true;
            }

            /// <summary>
            /// Releases the hold of the waiter (<see cref="kWaitHold"/>), once it has read
            /// the result, or of the write (<see cref="kWriteHold"/>), once its completion
            /// was reported. Releasing a hold again does nothing.
            /// </summary>
            /// <returns><see langword="true"/> when this released the last hold of a pooled
            /// operation: it no longer serves its request and may go back to the pool.</returns>
            /// <remarks>
            /// A write whose completion is never reported keeps its hold, and the operation is
            /// left to the garbage collector.
            /// </remarks>
            internal bool TryRelease(int hold)
            {
                if (!IsPooled)
                {
                    return false;
                }
                while (true)
                {
                    int holds = Volatile.Read(ref m_holds);
                    if ((holds & hold) == 0)
                    {
                        return false;
                    }
                    if (Interlocked.CompareExchange(ref m_holds, holds & ~hold, holds) == holds)
                    {
                        if (holds != hold)
                        {
                            return false;
                        }
                        // a completion that looked the operation up for its last request
                        // finds another request id from here on, and so no longer stores
                        // a response.
                        EndUse();
                        MessageBody = null;
                        return true;
                    }
                }
            }

            /// <summary>
            /// Faults the operation if it still serves the request.
            /// </summary>
            internal bool TryFault(uint requestId, bool doNotBlock, ServiceResult error)
            {
                if (!IsPooled)
                {
                    return Fault(doNotBlock, error);
                }
                // a pooled operation has no callback, which would run under the lock
                return TryFaultUse(requestId, doNotBlock, error);
            }

            /// <summary>
            /// Completes the operation with its response if it still serves the request.
            /// </summary>
            internal bool TryCompleteResponse(uint requestId, IEncodeable response)
            {
                if (!IsPooled)
                {
                    MessageBody = response;
                    return Complete(true, 0);
                }
                return TryCompleteUse(
                    requestId,
                    0,
                    response,
                    static (operation, body) => ((WriteOperation)operation).MessageBody = body);
            }

            /// <summary>
            /// Times the operation out like <see cref="ChannelAsyncOperation{T}.TimeOutIfExpired"/>
            /// if it still serves the request.
            /// </summary>
            /// <returns><see langword="true"/> if the deadline has passed or the operation
            /// no longer serves the request.</returns>
            internal bool TimeOutIfExpired(uint requestId, long now)
            {
                if (!IsPooled)
                {
                    return TimeOutIfExpired(now);
                }
                return TimeOutUseIfExpired(requestId, now);
            }

            /// <summary>
            /// The hold of the request's waiter.
            /// </summary>
            internal const int kWaitHold = 1;

            /// <summary>
            /// The hold of the request's write.
            /// </summary>
            internal const int kWriteHold = 2;

            /// <summary>
            /// The holds not released yet, while the operation serves a request.
            /// </summary>
            private int m_holds;
        }

        /// <summary>
        /// Calculate the chunk count which can be used for messages based on buffer size.
        /// </summary>
        /// <param name="messageSize">The message size to be used.</param>
        /// <param name="bufferSize">The buffer available for a message.</param>
        /// <returns>The chunk count.</returns>
        protected static int CalculateChunkCount(int messageSize, int bufferSize)
        {
            if (bufferSize > 0)
            {
                int chunkCount = messageSize / bufferSize;
                if (chunkCount * bufferSize < messageSize)
                {
                    chunkCount++;
                }
                return chunkCount;
            }
            return 1;
        }

        /// <summary>
        /// Check the MessageType and size against the content and size of the stream.
        /// </summary>
        /// <param name="decoder">The decoder of the stream.</param>
        /// <param name="expectedMessageType">The message type to be checked.</param>
        /// <param name="count">The length of the message.</param>
        /// <exception cref="ServiceResultException"></exception>
        protected static void ReadAndVerifyMessageTypeAndSize(
            IDecoder decoder,
            uint expectedMessageType,
            int count)
        {
            uint messageType = decoder.ReadUInt32(null);
            if (messageType != expectedMessageType)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTcpMessageTypeInvalid,
                    "Expected message type {0:X8} instead of {1:X8}.",
                    expectedMessageType,
                    messageType);
            }
            int messageSize = decoder.ReadInt32(null);
            if (messageSize > count)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadTcpMessageTooLarge,
                    "Messages size {0} is larger than buffer size {1}.",
                    messageSize,
                    count);
            }
        }

        /// <summary>
        /// Update the last time that communication has occured on the channel.
        /// </summary>
        public void UpdateLastActiveTime()
        {
            m_lastActiveTimestamp = TimeProvider.GetTimestamp();
        }

        /// <summary>
        /// treat TcpChannelState as int to use Interlocked
        /// </summary>
        private int m_state;
        private int m_activeWriteRequests;
        private readonly Lock m_writeCapacityLock = new();
        private TaskCompletionSource<bool>? m_writeCapacityWaiter;
        private readonly Lock m_writeQueueLock = new();
        private readonly Queue<PendingWrite> m_writeQueue = new();
        private readonly Queue<PendingWrite> m_unsealedWriteQueue = new();
        private bool m_writerRunning;

        /// <summary>
        /// The buffer bytes retained by the queued writes and the batch being sent;
        /// written under <see cref="m_writeQueueLock"/>, read without it.
        /// </summary>
        private long m_queuedWriteBytes;

        /// <summary>
        /// The share of <see cref="m_queuedWriteBytes"/> of the batch the writer took
        /// last; returned when the writer comes back for the next batch. Used under
        /// <see cref="m_writeQueueLock"/>.
        /// </summary>
        private long m_writerBatchBytes;

        /// <summary>
        /// When the writer started waiting for a send, while <see cref="m_sendWaiting"/>
        /// is 1 (see <see cref="GetWriteStallTime"/>).
        /// </summary>
        private long m_sendWaitStarted;
        private int m_sendWaiting;

        /// <summary>
        /// When <see cref="m_activeWriteRequests"/> last left zero
        /// (see <see cref="GetPendingWriteAge"/>).
        /// </summary>
        private long m_writesPendingSince;

        // Guards the transitions of m_activeWriteRequests together with
        // m_writesPendingSince. Other readers of the count do not take it.
        private readonly object m_writeBacklogLock = new();

        /// <summary>
        /// The transport on which the queued responses exceeded the hard limit, faulted once.
        /// </summary>
        private IUaSCByteTransport? m_writeQueueOverflowTransport;

        /// <summary>
        /// The transport on which a message failed after taking sequence numbers;
        /// nothing more is numbered for it. Changed under <see cref="SendOrder"/>.
        /// </summary>
        private IUaSCByteTransport? m_sequenceBrokenTransport;

        /// <summary>
        /// Why <see cref="m_sequenceBrokenTransport"/> was set, until the writer
        /// reports it (<see cref="ReportSequenceFailure"/>).
        /// </summary>
        private ServiceResult? m_sequenceFailure;

        /// <summary>
        /// The most writes sent together in one vectored send.
        /// </summary>
        private const int kMaxCoalescedWrites = 16;

        /// <summary>
        /// The writes and the gathered segments of the current coalesced send,
        /// used only by the single running writer.
        /// </summary>
        private readonly List<PendingWrite> m_writeBatch = [];
        private readonly BufferCollection m_writeBatchBuffers = [];
        private long m_lastActiveTimestamp;
        private readonly string m_contextId;
        private readonly ILogger m_logger;
        private long m_sequenceNumber;
        private long m_localSequenceNumber;
        private uint m_remoteSequenceNumber;
        private bool m_firstReceivedSequenceNumber = true;
        private uint m_partialRequestId;
        private BufferCollection? m_partialMessageChunks;

        /// <summary>
        /// An empty collection a received message was assembled in, kept to assemble the
        /// next message (see <see cref="ReuseMessageChunks"/>).
        /// </summary>
        private BufferCollection? m_spareMessageChunks;
        private long m_partialMessageStartedAt;

        /// <summary>
        /// When the first message the peer abandoned for a new request id started, or
        /// zero. Unfinished messages on a channel without a session keep this deadline.
        /// </summary>
        private long m_abandonedPartialMessageStartedAt;
        private long m_partialMessageReservedBytes;
        private readonly ChunkReassemblyBudget? m_chunkReassemblyBudget;
        private ResourceIsolationOwner? m_partialMessageOwner;
        private List<IDisposable>? m_partialIsolationLeases;

        /// <summary>
        /// Guards <see cref="m_partialMessageChunks"/>,
        /// <see cref="m_partialRequestId"/> and
        /// <see cref="m_partialMessageClosed"/>, including their reservation and
        /// assembly timestamp. The channel gate cannot serve:
        /// it is not re-entrant, the client saves response chunks without it,
        /// and disposal does not take it. Nothing is acquired while this is held.
        /// </summary>
        private readonly Lock m_partialMessageLock = new();

        /// <summary>
        /// Set once disposal has released the partial message.
        /// </summary>
        private bool m_partialMessageClosed;

        private IUaSCByteTransport? m_transport;

        /// <summary>
        /// The terminal error message send of <see cref="WriteMessageInline"/>.
        /// </summary>
        private TerminalWrite? m_terminalWrite;

        /// <summary>
        /// A terminal error message send and the transport it was started on.
        /// </summary>
        private sealed record TerminalWrite(IUaSCByteTransport Transport, Task Completion);

        /// <summary>
        /// The delay set with <see cref="SetErrorDelay"/>.
        /// </summary>
        private TransportErrorDelay.Pending? m_errorDelay;

        /// <summary>
        /// How long <see cref="CloseTransport"/> waits for the terminal error
        /// message before it closes the transport anyway.
        /// </summary>
        private static readonly TimeSpan s_terminalWriteTimeout = TimeSpan.FromSeconds(2);
        private readonly BackgroundTaskScope m_backgroundWork;
        private int m_disposeStarted;

        /// <summary>
        /// Coordinates cancellation and completion of one receive loop without disposing an active cancellation source.
        /// </summary>
        private sealed class ReceiveLoop : IDisposable
        {
            /// <summary>
            /// Associates a transport with a stable cancellation token and completion signal.
            /// </summary>
            public ReceiveLoop(IUaSCByteTransport transport)
            {
                Transport = transport;
                Token = m_cancellation.Token;
            }

            /// <summary>
            /// Gets the transport exclusively read by this receive-loop instance.
            /// </summary>
            public IUaSCByteTransport Transport { get; }

            /// <summary>
            /// Gets the token captured before the loop's cancellation source can be disposed.
            /// </summary>
            public CancellationToken Token { get; }

            /// <summary>
            /// Gets the signal that the receive-loop body has finished.
            /// </summary>
            public Task Completion => m_completion.Task;

            /// <summary>
            /// Gets whether the receive-loop body has reported completion.
            /// </summary>
            public bool IsCompleted => m_completion.Task.IsCompleted;

            /// <summary>
            /// Requests cancellation while keeping the source alive through any reentrant completion callback.
            /// </summary>
            public void Cancel()
            {
                lock (m_lock)
                {
                    if (m_finished)
                    {
                        return;
                    }
                    m_cancelling++;
                    try
                    {
                        m_cancellation.Cancel();
                    }
                    finally
                    {
                        m_cancelling--;
                        if (m_finished && m_cancelling == 0)
                        {
                            m_cancellation.Dispose();
                        }
                    }
                }
            }

            /// <summary>
            /// Requests loop cancellation; source disposal is deferred until completion is safe.
            /// </summary>
            public void Dispose()
            {
                Cancel();
            }

            /// <summary>
            /// Marks the loop finished and releases the cancellation source when no cancellation call is active.
            /// </summary>
            public void Complete()
            {
                lock (m_lock)
                {
                    m_finished = true;
                    if (m_cancelling == 0)
                    {
                        m_cancellation.Dispose();
                    }
                }
                m_completion.TrySetResult(true);
            }

            /// <summary>
            /// Serializes cancellation-source disposal with cancellation and loop completion.
            /// </summary>
            private readonly Lock m_lock = new();

            /// <summary>
            /// Cancels pending receives for this loop without affecting a replacement loop.
            /// </summary>
            private readonly CancellationTokenSource m_cancellation = new();

            /// <summary>
            /// Signals that the receive-loop body no longer owns any pending receive work.
            /// </summary>
            private readonly TaskCompletionSource<bool> m_completion =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>
            /// Records that completion has begun, preventing further cancellation requests.
            /// </summary>
            private bool m_finished;

            /// <summary>
            /// Counts active cancellation calls whose callbacks may reenter completion.
            /// </summary>
            private int m_cancelling;
        }

        /// <summary>
        /// Serializes transport replacement with receive-loop registration and detachment.
        /// </summary>
        private readonly Lock m_receiveLoopLock = new();

        /// <summary>
        /// Holds the receive-loop lifetime associated with the currently attached transport.
        /// </summary>
        private ReceiveLoop? m_receiveLoop;

        private volatile TcpChannelStateEventHandler? m_stateChanged;
    }

    /// <summary>
    /// The possible channel states.
    /// </summary>
    public enum TcpChannelState
    {
        /// <summary>
        /// The channel is closed.
        /// </summary>
        Closed,

        /// <summary>
        /// The channel is closing.
        /// </summary>
        Closing,

        /// <summary>
        /// The channel establishing a network connection.
        /// </summary>
        Connecting,

        /// <summary>
        /// The channel negotiating security parameters.
        /// </summary>
        Opening,

        /// <summary>
        /// The channel is open and accepting messages.
        /// </summary>
        Open,

        /// <summary>
        /// The channel is in a error state.
        /// </summary>
        Faulted
    }

    /// <summary>
    /// Used to report changes to the channel state.
    /// </summary>
    public delegate void TcpChannelStateEventHandler(
        UaSCUaBinaryChannel channel,
        TcpChannelState state,
        ServiceResult error);

    /// <summary>
    /// Source-generated log messages for UaSCBinaryChannel.
    /// </summary>
    internal static partial class UaSCBinaryChannelLog
    {
        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 0, Level = LogLevel.Warning,
            Message = "Could not verify signature on message.")]
        public static partial void UaSCChannelLog0(this ILogger logger);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 1, Level = LogLevel.Information,
            Message = "Security Policy: {SecurityPolicyUri}")]
        public static partial void UaSCChannelLog1(this ILogger logger, string securityPolicyUri);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 2, Level = LogLevel.Information,
            Message = "Sender Certificate {Certificate}")]
        public static partial void UaSCChannelLog2(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 3, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: {Context} - Duplicate sequence number: {SequenceNumber} " +
                "<= {RemoteSequenceNumber}")]
        public static partial void UaSCChannelLog3(
            this ILogger logger,
            uint channelId,
            string context,
            uint sequenceNumber,
            uint remoteSequenceNumber);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 4, Level = LogLevel.Warning,
            Message = "WARNING - Discarding unprocessed message chunks for Request #{PartialRequestId}")]
        public static partial void UaSCChannelLog4(this ILogger logger, uint partialRequestId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 5, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: - Message limits exceeded while building up message. " +
                "Channel will be closed.")]
        public static partial void UaSCChannelLog5(this ILogger logger, uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 6, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: in {State} state.")]
        public static partial void UaSCChannelLog6(
            this ILogger logger,
            uint channelId,
            TcpChannelState state);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 7, Level = LogLevel.Warning,
            Message = "Message is not an integral multiple of the block size. Length = {Length}, " +
                "BlockSize = {BlockSize}.")]
        public static partial void UaSCChannelLog7(
            this ILogger logger,
            int length,
            int blockSize);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 8, Level = LogLevel.Warning,
            Message = "Message is not an integral multiple of the block size. Length = {Length}, " +
                "BlockSize = {BlockSize}.")]
        public static partial void UaSCChannelLog8(
            this ILogger logger,
            int length,
            int blockSize);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 9, Level = LogLevel.Information,
            Message = "ChannelId {ChannelId}: New Token created. " +
                "CreatedAt={CreatedAt:HH:mm:ss.fff}-{CreatedAtTimestamp}. Lifetime={Lifetime}.")]
        public static partial void UaSCChannelLog9(
            this ILogger logger,
            uint channelId,
            DateTime createdAt,
            long createdAtTimestamp,
            int lifetime);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 10, Level = LogLevel.Information,
            Message = "ChannelId {Id}: Token #{TokenId} activated. " +
                "CreatedAt={CreatedAt:HH:mm:ss.fff}-{CreatedAtTimestamp}. Lifetime={Lifetime}.")]
        public static partial void UaSCChannelLog10(
            this ILogger logger,
            uint id,
            uint tokenId,
            DateTime createdAt,
            long createdAtTimestamp,
            int lifetime);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 11, Level = LogLevel.Information,
            Message = "ChannelId {Id}: Renewed Token #{TokenId} set. " +
                "CreatedAt={CreatedAt:HH:mm:ss.fff}-{CreatedAtTimestamp}. Lifetime={Lifetime}.")]
        public static partial void UaSCChannelLog11(
            this ILogger logger,
            uint id,
            uint tokenId,
            DateTime createdAt,
            long createdAtTimestamp,
            int lifetime);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 12, Level = LogLevel.Information,
            Message = "ChannelId {Id}: Token #{TokenId} activated forced.")]
        public static partial void UaSCChannelLog12(
            this ILogger logger,
            uint id,
            uint tokenId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 13, Level = LogLevel.Debug,
            Message = "ChannelId {ChannelId}: Could not deliver the error message describing why " +
                "the channel faulted. The peer will see the connection close instead.")]
        public static partial void UaSCChannelTerminalWriteFailed(
            this ILogger logger,
            Exception exception,
            uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 14, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: Reporting a completed write failed.")]
        public static partial void UaSCChannelWriteCompletionFailed(
            this ILogger logger,
            Exception exception,
            uint channelId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 15, Level = LogLevel.Error,
            Message = "ChannelId {ChannelId}: Could not process an incoming message. {ServiceResult}")]
        public static partial void UaSCChannelMessageProcessingError(
            this ILogger logger,
            uint channelId,
            ServiceResult serviceResult);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 16, Level = LogLevel.Debug,
            Message = "The nonce supplied by the peer was rejected.")]
        public static partial void UaSCChannelNonceRejected(
            this ILogger logger,
            Exception exception);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 17, Level = LogLevel.Warning,
            Message = "ChannelId {ChannelId}: Incomplete-message buffers exceed the {LimitBytes} byte " +
                "reassembly limit (session activated: {HasSession}); discarding the message.")]
        public static partial void UaSCChannelChunkReassemblyBudgetExceeded(
            this ILogger logger,
            uint channelId,
            long limitBytes,
            bool hasSession);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 18, Level = LogLevel.Warning,
            Message = "ChannelId {ChannelId}: Could not secure the message for RequestId {RequestId}; it is not sent.")]
        public static partial void UaSCChannelSealFailed(
            this ILogger logger,
            Exception exception,
            uint channelId,
            uint requestId);

        [LoggerMessage(EventId = CoreEventIds.UaSCBinaryChannel + 19, Level = LogLevel.Warning,
            Message = "ChannelId {ChannelId}: {QueuedBytes} bytes of responses are queued for a peer that " +
                "does not read them (limit {LimitBytes} bytes); the channel is closed.")]
        public static partial void UaSCChannelWriteQueueOverflow(
            this ILogger logger,
            uint channelId,
            long queuedBytes,
            long limitBytes);
    }
}
