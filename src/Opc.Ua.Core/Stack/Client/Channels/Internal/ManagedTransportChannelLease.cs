// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Keeps a participant attached to a shared channel and routes its requests through the ready gate.
    /// </summary>
    internal sealed class ManagedTransportChannelLease :
        IManagedTransportChannel,
        ITransportChannelBindingProvider,
        IResponsePolicyChannel
    {
        internal ManagedTransportChannelLease(
            ChannelEntry entry, IReconnectParticipant participant)
        {
            m_entry = entry ?? throw new ArgumentNullException(nameof(entry));
            Key = entry.Key;
            Endpoint = entry.Endpoint;
            m_participant = participant ?? throw new ArgumentNullException(nameof(participant));
            ParticipantFactory = _ => Participant;
            m_active = 1;
        }

        internal ManagedTransportChannelLease(
            ChannelEntry entry,
            Func<IManagedTransportChannel, IReconnectParticipant> participantFactory)
        {
            if (participantFactory == null)
            {
                throw new ArgumentNullException(nameof(participantFactory));
            }

            m_entry = entry ?? throw new ArgumentNullException(nameof(entry));
            Key = entry.Key;
            Endpoint = entry.Endpoint;
            m_active = 1;
            m_participant = participantFactory(this)
                ?? throw new InvalidOperationException("Participant factory returned null.");
            ParticipantFactory = _ => Participant;
        }

        internal ChannelEntry Entry => Volatile.Read(ref m_entry);

        internal ConfiguredEndpoint Endpoint { get; }

        internal ITransportWaitingConnection? ReverseConnection => Entry.ReverseConnection;

        internal Func<IManagedTransportChannel, IReconnectParticipant> ParticipantFactory { get; }

        internal int SwapCount => Volatile.Read(ref m_swapCount);

        internal IReconnectParticipant Participant
        {
            get
            {
                lock (m_participantLock)
                {
                    return m_participant;
                }
            }
        }

        internal void RecordSwap()
        {
            Interlocked.Increment(ref m_swapCount);
        }

        internal void SwapEntry(ChannelEntry fresh)
        {
            if (fresh == null)
            {
                throw new ArgumentNullException(nameof(fresh));
            }

            Interlocked.Exchange(ref m_entry, fresh);
        }

        internal void SwapParticipantForEntry(IReconnectParticipant participant)
        {
            if (participant == null)
            {
                throw new ArgumentNullException(nameof(participant));
            }

            lock (m_participantLock)
            {
                m_participant = participant;
            }
        }

        internal bool IsActive => Interlocked.CompareExchange(ref m_active, 0, 0) == 1;

        internal IManagedTransportChannel CreateReactivationView(CancellationToken ct)
        {
            ChannelEntry entry = Entry;
            ITransportChannel transport = entry.Underlying
                ?? throw new ServiceResultException(StatusCodes.BadSecureChannelClosed);
            return new ReactivationView(this, entry, transport, entry.ReconnectGeneration, ct);
        }

        /// <inheritdoc/>
        public ManagedChannelKey Key { get; }

        /// <inheritdoc/>
        public ChannelState State => Entry.State;

        /// <inheritdoc/>
        public IClientChannelManager Manager => Entry.OwnerManager;

        /// <inheritdoc/>
        public event Action<IManagedTransportChannel, ChannelStateChange>? StateChanged;

        internal void RaiseStateChanged(ChannelStateChange change)
        {
            try
            {
                StateChanged?.Invoke(this, change);
            }
            catch
            {
                // observer errors isolated
            }
        }

        /// <summary>
        /// Returns a check whether the lease still has the connection it has now. A handler of
        /// <see cref="StateChanged"/> can miss a reconnect, because the event is best-effort.
        /// </summary>
        internal Func<bool> TrackConnection()
        {
            ChannelEntry entry = Entry;
            long generation = entry.ReconnectGeneration;
            // While the entry connects again, a request can still be sent over the old connection,
            // although the generation is already that of the new one.
            bool isReady = entry.State == ChannelState.Ready;
            return () => isReady &&
                ReferenceEquals(Entry, entry) &&
                entry.ReconnectGeneration == generation;
        }

        /// <summary>
        /// Refuses every request of this lease from now on if the transport it would be sent over
        /// cannot tell whether the certificate of the Server is trusted. The transport can have been
        /// opened before the configuration got a CertificateManager, or a new one after it lost it.
        /// </summary>
        /// <exception cref="ServiceResultException">The current transport was opened without a
        /// CertificateManager, or cannot use it.</exception>
        internal void RequireCertificateValidator()
        {
            Volatile.Write(ref m_requiresCertificateValidator, true);
            GetTransport(Entry);
        }

        /// <summary>
        /// Returns the transport of the entry if this lease can use it.
        /// </summary>
        /// <exception cref="ServiceResultException">The lease requires a CertificateManager, and the
        /// transport was opened without one or cannot use it.</exception>
        private ITransportChannel? GetTransport(ChannelEntry entry)
        {
            ITransportChannel? transport = entry.GetUnderlying(out bool hasCertificateValidator);
            if (transport == null || !Volatile.Read(ref m_requiresCertificateValidator))
            {
                return transport;
            }
            if (!hasCertificateValidator)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The channel to {0} was opened without a CertificateManager to authenticate the Server.",
                    entry.EndpointUrl);
            }
            if (transport is IServerAuthentication { AuthenticatesServer: false })
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNotSupported,
                    "The transport to {0} cannot ask the CertificateManager about the Server on this platform.",
                    entry.EndpointUrl);
            }
            return transport;
        }

        internal void MarkReleased()
        {
            Interlocked.Exchange(ref m_active, 0);
        }

        internal void MarkActiveForSwap()
        {
            Interlocked.Exchange(ref m_active, 1);
        }

        async ValueTask<TransportChannelBinding> ITransportChannelBindingProvider.CreateTransportBindingAsync(
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ChannelEntry entry = Entry;
            int swap = SwapCount;
            long generation = entry.ReconnectGeneration;
            if (!IsActive || entry.State != ChannelState.Ready)
            {
                throw TransportChannelBinding.InvalidBinding();
            }
            ITransportChannel underlying = GetTransport(entry) ??
                throw TransportChannelBinding.InvalidBinding();
            if (underlying is not ITransportChannelBindingProvider provider)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "The managed channel has no generation-bound transport.");
            }
            TransportChannelBinding binding = await provider.CreateTransportBindingAsync(ct).ConfigureAwait(false);
            bool IsCurrent()
            {
                return IsActive &&
                    ReferenceEquals(Entry, entry) &&
                    SwapCount == swap &&
                    entry.ReconnectGeneration == generation &&
                    entry.State == ChannelState.Ready &&
                    ReferenceEquals(entry.Underlying, underlying);
            }
            try
            {
                if (!IsCurrent())
                {
                    throw TransportChannelBinding.InvalidBinding();
                }
                binding.AddValidation(IsCurrent);
                return binding;
            }
            catch
            {
                binding.Dispose();
                throw;
            }
        }

        /// <inheritdoc/>
        public TransportChannelFeatures SupportedFeatures
            => Entry.Underlying?.SupportedFeatures ?? TransportChannelFeatures.None;

        /// <inheritdoc/>
        public EndpointDescription EndpointDescription
            => Entry.Underlying?.EndpointDescription ?? Entry.Endpoint.Description;

        /// <inheritdoc/>
        public EndpointConfiguration EndpointConfiguration
            => Entry.Underlying?.EndpointConfiguration ?? Entry.Endpoint.Configuration!;

        /// <inheritdoc/>
        public byte[] ChannelThumbprint
            => Entry.Underlying?.ChannelThumbprint ?? [];

        /// <inheritdoc/>
        public byte[] ClientChannelCertificate
            => Entry.Underlying?.ClientChannelCertificate ?? [];

        /// <inheritdoc/>
        public byte[] ServerChannelCertificate
            => Entry.Underlying?.ServerChannelCertificate ?? [];

        /// <inheritdoc/>
        public IServiceMessageContext MessageContext
            => Entry.Underlying?.MessageContext
                ?? Entry.MessageContext;

        /// <inheritdoc/>
        public int OperationTimeout
        {
            get => Entry.Underlying?.OperationTimeout ?? 0;
            set
            {
                ITransportChannel? u = Entry.Underlying;
                u?.OperationTimeout = value;
            }
        }

        /// <inheritdoc/>
        public ValueTask ReconnectAsync(
            ITransportWaitingConnection? connection,
            CancellationToken ct = default)
        {
            return ReconnectAsync(connection, budget: null, ct);
        }

        /// <inheritdoc/>
        public ValueTask<IServiceResponse> SendRequestAsync(
            IServiceRequest request, CancellationToken ct = default)
        {
            return SendRequestAsync(request, null, ct);
        }

        /// <inheritdoc/>
        public async ValueTask<IServiceResponse> SendRequestAsync(
            IServiceRequest request,
            IResponseContextFactory? responseContextFactory,
            CancellationToken ct)
        {
            int attempt = 0;
            while (true)
            {
                await Entry.WaitForReadyAsync(ct).ConfigureAwait(false);

                ChannelEntry entry = Entry;
                long generation = entry.ReconnectGeneration;
                ITransportChannel? underlying = GetTransport(entry)
                    ?? throw ServiceResultException.Create(
                        StatusCodes.BadSecureChannelClosed,
                        "Channel has no underlying transport.");
                try
                {
                    return await SendTransportRequestAsync(underlying, request, responseContextFactory, ct)
                        .ConfigureAwait(false);
                }
                catch (ServiceResultException sre) when (
                    IsActive &&
                    attempt < kMaxTransientSendRetries &&
                    !ct.IsCancellationRequested &&
                    (IsIdempotentRequest(request) || IsUnsentRequest(request)) &&
                    IsTransientChannelError(sre.StatusCode))
                {
                    // The shared channel broke while the request was in
                    // flight. If no reconnect has begun since we sent (the
                    // generation is unchanged) and the entry still reports
                    // Ready, this is a transport drop the manager has not
                    // detected yet - force a (coalesced) reconnect so the
                    // shared channel recovers. Otherwise a reconnect is
                    // already in progress or completed (a stale in-flight
                    // failure): loop back, wait for the recovered channel and
                    // resend without starting an extra reconnect cycle. Either
                    // way the drop is transparent for the caller. Retries are
                    // bounded and the reconnect itself is governed by the
                    // reconnect policy / budget; if the channel terminally
                    // faults the original transport error is surfaced.
                    attempt++;
                    if (!await TryRecoverSendAsync(entry, generation, ct).ConfigureAwait(false))
                    {
                        throw;
                    }
                }
            }
        }

        /// <summary>
        /// Coalesces recovery after an interrupted send. A policy-bound caller must prepare
        /// its request again after recovery instead of resending the old decoder context.
        /// </summary>
        internal async ValueTask<bool> TryRecoverSendAsync(ChannelEntry entry, long generation, CancellationToken ct)
        {
            ChannelState state = entry.State;
            if (!IsActive || entry.IsClosing)
            {
                return false;
            }
            if (entry.ReconnectGeneration != generation || state != ChannelState.Ready)
            {
                return true;
            }
            try
            {
                return await entry.RequestReconnectAsync(ct).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // Surface the original transport failure, not the secondary failure to reconnect.
                return false;
            }
        }

        /// <inheritdoc/>
        public ValueTask CloseAsync(CancellationToken ct = default)
        {
            // CloseAsync on the lease releases the lease; the
            // underlying channel only closes when refcount→0. Used
            // by ClientBase.CloseChannelAsync and equivalents.
            return DisposeAsyncCore();
        }

        /// <summary>
        /// Synchronous dispose. Releases the lease before returning, so it
        /// no longer counts against the shared channel, and begins the
        /// teardown of a channel left unused asynchronously on a
        /// thread-pool thread. Callers that need to observe teardown
        /// completion or surface failures MUST use
        /// <see cref="CloseAsync(CancellationToken)"/>. The synchronous
        /// path exists only for compatibility with the
        /// <see cref="IDisposable"/> contract and the legacy
        /// <c>using</c> statement, and never blocks on network I/O —
        /// blocking would deadlock callers running under a synchronization
        /// context (legacy ASP.NET, WPF, WinForms).
        /// </summary>
        public void Dispose()
        {
            // Mark the lease released immediately (preventing any further
            // SendRequestAsync / ReconnectAsync calls) and drop it from the
            // entry's refcount right away: a session failover disposes its
            // old lease and reports completion right after, and must not
            // leave the lease counted until a background task gets to it.
            // Only the network I/O goes onto the thread pool, which
            // decouples the synchronous caller from the TCP FIN handshake —
            // see ChannelEntry.TearDownAsync — and avoids deadlocking
            // callers running under a synchronization context.
            if (Interlocked.Exchange(ref m_active, 0) == 0)
            {
                return;
            }
            Entry.ReleaseLease(this);
        }

        internal async ValueTask ReconnectAsync(
            ITransportWaitingConnection? connection,
            IRetryBudget? budget,
            CancellationToken ct)
        {
            bool reconnected = await Entry.RequestReconnectAsync(connection, budget, ct).ConfigureAwait(false);
            if (!reconnected)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecureChannelClosed,
                    "Channel reconnect did not complete successfully.");
            }
        }

        private static ValueTask<IServiceResponse> SendTransportRequestAsync(
            ITransportChannel transport,
            IServiceRequest request,
            IResponseContextFactory? responseContextFactory,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ValueTask<IServiceResponse> pending = responseContextFactory == null
                ? transport.SendRequestAsync(request, ct)
                : ResponsePolicyChannel.SendAsync(transport, request, responseContextFactory, ct);
            if (responseContextFactory != null && !IsIdempotentRequest(request))
            {
                // The transport already owns cancellation. A second race here can discard an
                // accepted mutation before the delivery layer sees its result or issued handles.
                return pending;
            }
            return ct.CanBeCanceled ? AwaitCancellableAsync(pending.AsTask(), ct) : pending;

            static async ValueTask<IServiceResponse> AwaitCancellableAsync(
                Task<IServiceResponse> work, CancellationToken ct)
            {
                ChannelEntry.ObserveRecoveryTask(work);
                IServiceResponse response = await work.WaitAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return response;
            }
        }

        /// <summary>
        /// Whether a request is safe to repeat if its transport failed without a response,
        /// although the server may have processed it.
        /// </summary>
        internal static bool IsIdempotentRequest(IServiceRequest request)
        {
            // Only requests with no server-side side effects are safe to
            // transparently re-send after a transport drop: the request may
            // already have been processed on the server before the
            // connection died, so re-sending a non-idempotent request
            // (Create*, Write, Call, AddNodes, HistoryUpdate, Publish,
            // RegisterNodes, BrowseNext, Query*, ...) could double-apply it
            // or corrupt continuation state. Non-idempotent requests surface
            // the transport error instead, letting the caller or a
            // higher-level recovery loop (for example the subscription
            // engine's own re-create) decide how to retry. A request in a
            // SessionlessInvoke envelope is judged by the request it carries.
            // One with a urisVersion is not re-sent over another connection:
            // it refuses to be encoded, and its channel builds a new one.
            return SessionlessInvokeBody.Unwrap(request) is ReadRequest
                or BrowseRequest
                or TranslateBrowsePathsToNodeIdsRequest
                or GetEndpointsRequest
                or FindServersRequest
                or FindServersOnNetworkRequest;
        }

        /// <summary>
        /// Whether a transport error can be recovered by reopening the channel.
        /// </summary>
        internal static bool IsTransientChannelError(StatusCode statusCode)
        {
            uint code = statusCode.CodeBits;
            return code == StatusCodes.BadConnectionClosed ||
                code == StatusCodes.BadSecureChannelClosed ||
                code == StatusCodes.BadSecureChannelIdInvalid ||
                code == StatusCodes.BadNotConnected ||
                code == StatusCodes.BadConnectionRejected ||
                code == StatusCodes.BadServerNotConnected ||
                code == StatusCodes.BadServerHalted ||
                code == StatusCodes.BadNoCommunication ||
                code == StatusCodes.BadCommunicationError ||
                code == StatusCodes.BadTcpInternalError ||
                code == StatusCodes.BadRequestInterrupted;
        }

        /// <summary>
        /// Whether the server cannot have received a request, so that it can be sent again
        /// whatever it does. Only known for a request in a SessionlessInvoke envelope: its body
        /// notices when a transport encodes it. Without a Session nobody else recovers a
        /// connection, and a client that only writes would never get a new one.
        /// </summary>
        private static bool IsUnsentRequest(IServiceRequest request)
        {
            return request is SessionlessInvokeRequest { Request: SessionlessInvokeBody { IsEncoded: false } };
        }

        private async ValueTask DisposeAsyncCore()
        {
            if (Interlocked.Exchange(ref m_active, 0) == 0)
            {
                return;
            }
            await Entry.ReleaseLeaseAsync(this).ConfigureAwait(false);
        }

        private sealed class ReactivationView(
            ManagedTransportChannelLease owner,
            ChannelEntry entry,
            ITransportChannel transport,
            long generation,
            CancellationToken scopeToken) : IManagedTransportChannel, IResponsePolicyChannel
        {
            public ManagedChannelKey Key => owner.Key;
            public ChannelState State => entry.State;
            public IClientChannelManager Manager => entry.OwnerManager;
            public TransportChannelFeatures SupportedFeatures => transport.SupportedFeatures;
            public EndpointDescription EndpointDescription => transport.EndpointDescription;
            public EndpointConfiguration EndpointConfiguration => transport.EndpointConfiguration;
            public byte[] ChannelThumbprint => transport.ChannelThumbprint;
            public byte[] ClientChannelCertificate => transport.ClientChannelCertificate;
            public byte[] ServerChannelCertificate => transport.ServerChannelCertificate;
            public IServiceMessageContext MessageContext => transport.MessageContext;

            public int OperationTimeout
            {
                get => transport.OperationTimeout;
                set => transport.OperationTimeout = value;
            }

            public event Action<IManagedTransportChannel, ChannelStateChange>? StateChanged
            {
                add => owner.StateChanged += value;
                remove => owner.StateChanged -= value;
            }

            public ValueTask ReconnectAsync(
                ITransportWaitingConnection? connection = null,
                CancellationToken ct = default)
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState, "A recovery send channel cannot start another reconnect.");
            }

            /// <inheritdoc/>
            public ValueTask<IServiceResponse> SendRequestAsync(
                IServiceRequest request,
                CancellationToken ct = default)
            {
                return SendRequestAsync(request, null, ct);
            }

            /// <inheritdoc/>
            public async ValueTask<IServiceResponse> SendRequestAsync(
                IServiceRequest request,
                IResponseContextFactory? responseContextFactory,
                CancellationToken ct)
            {
                if (Volatile.Read(ref m_disposed) != 0 ||
                    !owner.IsActive ||
                    !ReferenceEquals(owner.Entry, entry) ||
                    entry.ReconnectGeneration != generation)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState, "The recovery send channel has expired.");
                }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(scopeToken, ct);
                return await SendTransportRequestAsync(transport, request, responseContextFactory, linked.Token)
                    .ConfigureAwait(false);
            }

            public ValueTask CloseAsync(CancellationToken ct = default)
            {
                Dispose();
                return default;
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref m_disposed, 1);
            }

            private int m_disposed;
        }

        /// <summary>Maximum retries for a single interrupted idempotent operation.</summary>
        internal const int kMaxTransientSendRetries = 3;

        private ChannelEntry m_entry;
        private int m_active;
        private int m_swapCount;
        private bool m_requiresCertificateValidator;
        private readonly Lock m_participantLock = new();
        private IReconnectParticipant m_participant;
    }
}
