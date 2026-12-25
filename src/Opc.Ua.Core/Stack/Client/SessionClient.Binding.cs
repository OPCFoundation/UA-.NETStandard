// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// The client side interface with a UA server.
    /// </summary>
    public partial class SessionClient : IApplicationValueDelivery
    {
        /// <inheritdoc/>
        ISessionClient? IApplicationValueDelivery.TypedOutputSession => RequiresExplicitResolution ? null : this;

        /// <summary>
        /// Carries the typed helper restriction into generation-bound clients.
        /// </summary>
        internal bool RequiresExplicitResolution { get; set; }

        /// <summary>
        /// Whether this client can lend a private response-preserving copy of its binding.
        /// </summary>
        internal bool IsNativeBinding => this is BoundSessionClient;

        /// <summary>
        /// Captures a client for the current authenticated binding.
        /// </summary>
        /// <inheritdoc/>
        /// <param name="ct">The cancellation token supplied by the caller.</param>
        public virtual ValueTask<ISessionClient> CreateBindingAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            IServiceMessageContext context = TransportChannel.MessageContext;
            return CreateBindingCoreAsync(
                context.NamespaceUris, context.ServerUris, context.Telemetry, static () => true, ct);
        }

        /// <summary>
        /// Captures service dispatch with the owning session's current maps.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The session changed, is closed, or cannot provide a generation-bound transport and maps.
        /// </exception>
        protected async ValueTask<ISessionClient> CreateBindingCoreAsync(
            NamespaceTable namespaces,
            StringTable servers,
            ITelemetryContext telemetry,
            Func<bool> ownerCurrent,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (namespaces.GetType() != typeof(NamespaceTable) || servers.GetType() != typeof(StringTable))
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "Custom mapping tables must provide their own binding capability.");
            }
            ITransportChannel channel = CaptureChannel(out long channelGeneration);
            NodeId sessionId;
            NodeId authenticationToken;
            long incarnation;
            lock (m_sessionBindingGate)
            {
                sessionId = SessionId;
                authenticationToken = AuthenticationToken;
                incarnation = m_sessionIncarnation;
            }
            if (sessionId.IsNull || authenticationToken.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadSessionClosed);
            }
            if (channel is not ITransportChannelBindingProvider provider)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "The transport cannot capture a generation-bound session.");
            }
            if (channel.MessageContext is not ServiceMessageContext sourceContext ||
                sourceContext.GetType() != typeof(ServiceMessageContext))
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "Custom message contexts must provide their own binding capability.");
            }
            long sourceMappingVersion = sourceContext.MappingVersion;
            if (!ReferenceEquals(sourceContext.NamespaceUris, namespaces) ||
                !ReferenceEquals(sourceContext.ServerUris, servers))
            {
                throw TransportChannelBinding.InvalidBinding();
            }
            var namespaceCopy = new NamespaceTable(
                namespaces.GetSnapshot(out long namespaceVersion).ToArray() ??
                throw TransportChannelBinding.InvalidBinding());
            var serverCopy = new StringTable(
                servers.GetSnapshot(out long serverVersion).ToArray() ??
                throw TransportChannelBinding.InvalidBinding());
            long copiedNamespaceVersion = namespaceCopy.Version;
            long copiedServerVersion = serverCopy.Version;
            TransportChannelBinding captured = await provider.CreateTransportBindingAsync(ct).ConfigureAwait(false);
            ServiceMessageContext? context = null;
            long copiedMappingVersion = 0;
            bool IsCurrent()
            {
                bool current;
                lock (m_sessionBindingGate)
                {
                    current = m_sessionIncarnation == incarnation &&
                        SessionId == sessionId &&
                        AuthenticationToken == authenticationToken;
                }
                return current &&
                    IsChannelCurrent(channel, channelGeneration) &&
                    captured.HasSourceContext(sourceContext) &&
                    ReferenceEquals(channel.MessageContext, sourceContext) &&
                    ReferenceEquals(sourceContext.NamespaceUris, namespaces) &&
                    ReferenceEquals(sourceContext.ServerUris, servers) &&
                    sourceContext.MappingVersion == sourceMappingVersion &&
                    namespaces.Version == namespaceVersion &&
                    servers.Version == serverVersion &&
                    context is not null &&
                    ReferenceEquals(context.NamespaceUris, namespaceCopy) &&
                    ReferenceEquals(context.ServerUris, serverCopy) &&
                    context.MappingVersion == copiedMappingVersion &&
                    namespaceCopy.Version == copiedNamespaceVersion &&
                    serverCopy.Version == copiedServerVersion &&
                    ownerCurrent();
            }
            try
            {
                ct.ThrowIfCancellationRequested();
                context = TransportChannelBinding.CopyContext(captured.MessageContext, namespaceCopy, serverCopy);
                copiedMappingVersion = context.MappingVersion;
                captured.AddValidation(IsCurrent, context);
                captured.ThrowIfInvalid();
                return new BoundSessionClient(this, captured, sessionId, authenticationToken, telemetry);
            }
            catch
            {
                captured.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Captures identity independently of dispatch so a custom client's overrides can run unchanged.
        /// </summary>
        internal Func<bool> CaptureDispatchValidation()
        {
            ITransportChannel channel = CaptureChannel(out long generation);
            long incarnation;
            lock (m_sessionBindingGate)
            {
                incarnation = m_sessionIncarnation;
            }
            return () =>
            {
                lock (m_sessionBindingGate)
                {
                    if (incarnation != m_sessionIncarnation)
                    {
                        return false;
                    }
                }
                return IsChannelCurrent(channel, generation);
            };
        }

        /// <summary>
        /// Pins a client's session and channel for Open and any compensating Close.
        /// A transport without a native binding does not expose a public generation-bound client.
        /// </summary>
        internal async ValueTask<ISessionClient> CaptureDispatchAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ITransportChannel channel = CaptureChannel(out long generation);
            if (this is BoundSessionClient && channel is TransportChannelBinding captured)
            {
                TransportChannelBinding owned = captured.CaptureForOwnedCall();
                try
                {
                    return new BoundSessionClient(
                        this, owned, SessionId, AuthenticationToken, channel.MessageContext.Telemetry);
                }
                catch
                {
                    owned.Dispose();
                    throw;
                }
            }
            var lease = channel as ManagedTransportChannelLease;
            ChannelEntry? entry = lease?.Entry;
            int swap = lease?.SwapCount ?? 0;
            long reconnect = entry?.ReconnectGeneration ?? 0;
            ITransportChannel transport = entry == null ? channel :
                entry.Underlying ?? throw TransportChannelBinding.InvalidBinding();
            if (transport is ITransportChannelBindingProvider)
            {
                ISessionClient bound = await CreateBindingAsync(ct).ConfigureAwait(false);
                if (bound.TransportChannel is TransportChannelBinding binding)
                {
                    binding.PreserveCompletedResponse = true;
                }
                return bound;
            }
            IServiceMessageContext context = transport.MessageContext;
            long incarnation;
            NodeId sessionId;
            NodeId token;
            lock (m_sessionBindingGate)
            {
                incarnation = m_sessionIncarnation;
                sessionId = SessionId;
                token = AuthenticationToken;
            }
            if (sessionId.IsNull || token.IsNull)
            {
                throw new ServiceResultException(StatusCodes.BadSessionClosed);
            }
            var client = new DispatchClient(channel, context.Telemetry)
            {
                ServiceDispatch = SendAsync,
                ReturnDiagnostics = ReturnDiagnostics,
                DefaultTimeoutHint = DefaultTimeoutHint,
                ActivityTraceFlags = ActivityTraceFlags
            };
            client.SessionCreated(sessionId, token);
            return client;

            ValueTask<IServiceResponse> SendAsync(
                ITransportChannel source, IServiceRequest request, CancellationToken ct)
            {
                lock (m_sessionBindingGate)
                {
                    if (m_sessionIncarnation != incarnation)
                    {
                        throw TransportChannelBinding.InvalidBinding();
                    }
                }
                if (!IsChannelCurrent(source, generation) || !ReferenceEquals(transport.MessageContext, context) ||
                    (lease != null && (!lease.IsActive || !ReferenceEquals(lease.Entry, entry) ||
                    lease.SwapCount != swap || entry!.ReconnectGeneration != reconnect ||
                    entry.State != ChannelState.Ready || !ReferenceEquals(entry.Underlying, transport))))
                {
                    throw TransportChannelBinding.InvalidBinding();
                }
                return ServiceDispatch(transport, request, ct);
            }
        }

        /// <summary>
        /// A bound client invokes generated services directly, without an enclosing session batch.
        /// </summary>
        internal Func<ITransportChannel, IServiceRequest, CancellationToken, ValueTask<IServiceResponse>>?
            BindingDispatch { get; set; }

        private readonly Lock m_sessionBindingGate = new();
        private long m_sessionIncarnation;

        private sealed class DispatchClient : SessionClient
        {
            public DispatchClient(ITransportChannel channel, ITelemetryContext telemetry)
                : base(channel, telemetry)
            {
            }

            protected override void Dispose(bool disposing)
            {
                if (!Disposed)
                {
                    ReleaseChannel();
                    DisposeClientResources();
                }
                base.Dispose(disposing);
            }
        }

        private sealed class BoundSessionClient : SessionClient, ISessionBinding
        {
            /// <summary>
            /// Initializes a new <c>BoundSessionClient</c> instance.
            /// </summary>
            /// <param name="owner">The client supplying the dispatch policy and request defaults.</param>
            /// <param name="binding">The binding used to initialize the instance.</param>
            /// <param name="sessionId">The session ID used to initialize the instance.</param>
            /// <param name="authenticationToken">The authentication token used to initialize the instance.</param>
            /// <param name="telemetry">The telemetry used to initialize the instance.</param>
            internal BoundSessionClient(
                SessionClient owner,
                TransportChannelBinding binding,
                NodeId sessionId,
                NodeId authenticationToken,
                ITelemetryContext telemetry)
                : base(binding, telemetry)
            {
                m_binding = binding;
                base.SessionCreated(sessionId, authenticationToken);
                ServiceDispatch = owner.BindingDispatch ?? owner.ServiceDispatch;
                RequiresExplicitResolution = owner.RequiresExplicitResolution;
                ReturnDiagnostics = owner.ReturnDiagnostics;
                DefaultTimeoutHint = owner.DefaultTimeoutHint;
                ActivityTraceFlags = owner.ActivityTraceFlags;
            }

            /// <summary>
            /// Gets the is current for <c>BoundSessionClient</c>.
            /// </summary>
            public bool IsCurrent => m_binding.IsCurrent;

            public override void SessionCreated(NodeId sessionId, NodeId sessionCookie)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "A captured client cannot change its session incarnation.");
            }

            protected override void UpdateRequestHeader(IServiceRequest request, bool useDefaults)
            {
                m_binding.ThrowIfInvalid();
                if (request.RequestHeader is { } header &&
                    !header.AuthenticationToken.IsNull &&
                    header.AuthenticationToken != AuthenticationToken)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSecurityChecksFailed,
                        "A captured client cannot dispatch with a different session authentication token.");
                }
                base.UpdateRequestHeader(request, useDefaults);
            }

            protected override void Dispose(bool disposing)
            {
                if (!Disposed)
                {
                    m_binding.Dispose();
                    base.SessionCreated(default, default);
                    ReleaseChannel();
                    DisposeClientResources();
                }
                base.Dispose(disposing);
            }

            private readonly TransportChannelBinding m_binding;
        }
    }
}
