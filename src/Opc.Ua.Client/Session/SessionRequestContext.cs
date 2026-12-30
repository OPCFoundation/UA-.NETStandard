// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Identifies the physical owner to capture before a multi-call operation through a movable facade.
    /// </summary>
    internal interface IActiveSessionSource
    {
        /// <summary>
        /// Gets the current session, or null while no replica owns the service.
        /// </summary>
        ISession? Current { get; }

        /// <summary>
        /// Waits for a leader before pinning a new operation to its server session.
        /// </summary>
        ValueTask<ISession> GetActiveAsync(CancellationToken ct);
    }

    /// <summary>
    /// Marks only a transport failure of an idempotent application request. Server faults and
    /// failures converting an already received result must never trigger a second request.
    /// </summary>
    internal sealed class InterruptedApplicationRequest(
        ServiceResultException failure, ManagedTransportChannelLease lease, ChannelEntry entry, long generation)
        : ServiceResult(failure.StatusCode, failure)
    {
        /// <summary>
        /// Gets the transport failure to surface if the channel cannot recover.
        /// </summary>
        internal ExceptionDispatchInfo Failure { get; } = ExceptionDispatchInfo.Capture(failure);

        /// <summary>
        /// Starts or joins recovery outside the managed service reader.
        /// </summary>
        internal ValueTask<bool> RecoverAsync(CancellationToken ct)
        {
            return lease.TryRecoverSendAsync(entry, generation, ct);
        }
    }

    /// <summary>
    /// Borrows one real server-session generation for requests that retain remote handles or policy decisions.
    /// </summary>
    /// <remarks>
    /// Use <see cref="Session"/> for every classification, request and cleanup in the operation.
    /// Each wire dispatch checks the originating stack session, its generation and namespace mappings,
    /// then sends once using the captured authentication token and physical transport. Recovery invalidates
    /// the context even when it might ultimately reactivate the same server session. Already dispatched
    /// requests may complete; their results are not replaced by a later cancellation or invalidation.
    /// The context owns only local client resources, never the owner's session, subscriptions or channel.
    /// Server-side model changes within a session still require the caller's model-invalidation policy.
    /// </remarks>
    public sealed class SessionRequestContext : IAsyncDisposable
    {
        /// <summary>
        /// Captures a session under identity synchronization and, when present, its managed service gate.
        /// </summary>
        internal SessionRequestContext(
            ManagedSession? owner, Session session, long generation, bool requireConfidentiality = false,
            ComplexTypeCoordinator? metadataOwner = null, bool applicationClient = false, bool handleOwner = false)
        {
            m_owner = owner;
            m_applicationClient = applicationClient;
            m_handleOwner = handleOwner &&
                !requireConfidentiality &&
                session.ComplexTypes.Delivery == ComplexTypeDelivery.Registered;
            m_metadataOwner = metadataOwner;
            m_originalSession = session;
            m_generation = generation;
            m_requireConfidentiality = requireConfidentiality;
            SessionConfiguration configuration = session.SaveSessionConfiguration();
            SessionId = SnapshotNodeId(configuration.SessionId);
            m_authenticationToken = SnapshotNodeId(configuration.AuthenticationToken);
            if (SessionId.IsNull || m_authenticationToken.IsNull)
            {
                throw InvalidSession();
            }
            m_originalChannel = session.TransportChannel;
            m_lease = m_originalChannel as ManagedTransportChannelLease;
            if (m_originalChannel is IManagedTransportChannel && m_lease == null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported,
                    "The custom managed transport does not provide a fixed dispatch transport.");
            }
            m_entry = m_lease?.Entry;
            m_channelGeneration = m_entry?.ReconnectGeneration ?? 0;
            m_transport = m_entry?.Underlying ?? m_originalChannel;
            if (m_entry != null && (m_entry.State != ChannelState.Ready || !m_lease!.IsActive))
            {
                throw InvalidSession();
            }
            EndpointDescription endpoint = m_transport.EndpointDescription;
            ValidateConfidentiality(endpoint);
            m_namespaceEpoch = session.NamespaceUris.MappingEpoch;
            m_serverEpoch = session.ServerUris.MappingEpoch;
            m_namespaceUris = session.NamespaceUris.ToArrayOf();
            m_serverUris = session.ServerUris.ToArrayOf();
            m_shareMappings = metadataOwner != null || applicationClient || m_handleOwner;
            m_messageContext = new ServiceMessageContext(
                session.MessageContext, session.MessageContext.Telemetry, m_shareMappings);
            m_endpoint = SnapshotEndpoint(endpoint ?? session.ConfiguredEndpoint.Description);
            m_endpointConfiguration = SnapshotEndpointConfiguration(session.ConfiguredEndpoint.Configuration)
                ?? EndpointConfiguration.Create();
            ComplexValueOrigin? origin = metadataOwner == null &&
                session.ComplexTypes.Discovery == ComplexTypeDiscovery.OnDemand
                ? session.GetComplexTypes().Origin : null;
            m_requestTransport = new RequestContextTransport(this);
            try
            {
                m_session = session.CreateRequestContextSession(m_requestTransport, configuration);
                if (origin != null)
                {
                    m_session.BorrowComplexTypes(session.ComplexTypes, origin);
                }
            }
            catch
            {
                m_requestTransport.Dispose();
                throw;
            }
            session.RequestContextChanged += Invalidate;
            if (owner != null && !m_handleOwner)
            {
                owner.ConnectionStateChanged += OnConnectionStateChanged;
                owner.ChannelStateChanged += OnChannelStateChanged;
            }
        }

        /// <summary>
        /// Gets a local, generation-bound session for existing typed clients, node caches and service methods.
        /// Closing or disposing it never closes the original server session.
        /// </summary>
        public ISession Session => m_session;

        /// <summary>
        /// Gets the original server-assigned session identifier, including after invalidation or disposal.
        /// </summary>
        public NodeId SessionId { get; }

        /// <summary>
        /// Completes when the generation changes, recovery or close begins, or this context is disposed.
        /// Namespace remapping discovered at dispatch also completes this task. It is not a model-change monitor.
        /// </summary>
        public Task Invalidated => m_invalidated.Task;

        /// <summary>
        /// Captures a stack-managed session without acquiring ownership of its connection.
        /// </summary>
        /// <remarks>
        /// Ordinary or custom <see cref="ISession"/> implementations are rejected: their lifecycle cannot be
        /// synchronized by this API. Custom transports must not be independently retargeted outside their owner.
        /// Reuse the returned <see cref="Session"/> across later cursor or handle operations; do not capture again.
        /// </remarks>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ServiceResultException"></exception>
        public static ValueTask<SessionRequestContext> CaptureAsync(
            ISession session, CancellationToken ct = default)
        {
            if (session is null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            if (session is not ManagedSession managed)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported,
                    "Generation-bound requests require a stack ManagedSession.");
            }
            return managed.CaptureRequestContextAsync(requireConfidentiality: false, ct);
        }

        /// <summary>
        /// Captures an encrypted dispatch channel for an operation carrying passwords or private keys.
        /// </summary>
        /// <remarks>
        /// Supports stack <see cref="ManagedSession"/> and <see cref="Client.Session"/> instances.
        /// Use only the returned <see cref="Session"/> for classification and dispatch, and dispose this
        /// context after the operation. Every send checks the original session, authentication token,
        /// namespace tables and physical channel generation, then requires that channel's actual endpoint
        /// to use SignAndEncrypt with a non-None security policy. The operation never follows a replacement
        /// session or retries on a replacement channel. Unsupported custom sessions fail closed.
        /// Custom transports must not be independently retargeted outside their stack owner.
        /// </remarks>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ServiceResultException"></exception>
        public static async ValueTask<SessionRequestContext> CaptureConfidentialAsync(
            ISession session, CancellationToken ct = default)
        {
            if (session is null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            ct.ThrowIfCancellationRequested();
            switch (session)
            {
                case ManagedSession managed:
                    return await managed.CaptureRequestContextAsync(requireConfidentiality: true, ct)
                        .ConfigureAwait(false);
                case Session fixedSession:
                    if (fixedSession.NullableTransportChannel is RequestContextTransport borrowed)
                    {
                        return await borrowed.CaptureConfidentialAsync(ct).ConfigureAwait(false);
                    }
                    return fixedSession.CreateRequestContext(owner: null, requireConfidentiality: true);
                default:
                    throw new ServiceResultException(
                        StatusCodes.BadNotSupported,
                        "Confidential requests require a stack Session or ManagedSession with fixed dispatch.");
            }
        }

        /// <summary>
        /// Invokes an operation with the borrowed session; each service request is independently guarded.
        /// </summary>
        /// <remarks>
        /// There is deliberately no callback-entry or callback-exit cancellation or generation check.
        /// Local cleanup must still run after invalidation, and a known completed mutation must retain its result.
        /// This method does not hold a service gate across local work or awaits.
        /// </remarks>
        /// <typeparam name="TResult">The operation's result type.</typeparam>
        /// <exception cref="ArgumentNullException"></exception>
        public ValueTask<TResult> ExecuteAsync<TResult>(
            Func<ISession, CancellationToken, ValueTask<TResult>> operation, CancellationToken ct = default)
        {
            if (operation is null)
            {
                throw new ArgumentNullException(nameof(operation));
            }
            return operation(m_session, ct);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref m_disposed, 1) != 0)
            {
                return;
            }
            Invalidate();
            m_originalSession.RequestContextChanged -= Invalidate;
            if (m_owner != null)
            {
                m_owner.ConnectionStateChanged -= OnConnectionStateChanged;
                m_owner.ChannelStateChanged -= OnChannelStateChanged;
            }
            try
            {
                await m_session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                m_requestTransport.Dispose();
            }
        }

        /// <summary>
        /// Pins the owner for handle acquisition and any compensating operation before returning the handle.
        /// </summary>
        /// <typeparam name="T">The result of acquiring the handle.</typeparam>
        internal static async ValueTask<T> WithHandleOwnerAsync<T>(
            ISessionClient original, Func<CallOwner, ValueTask<T>> operation, CancellationToken ct)
        {
            ISessionClient source = original is IActiveSessionSource facade
                ? await facade.GetActiveAsync(ct).ConfigureAwait(false)
                : original;
            Session? live = source is ManagedSession managedSource ? managedSource.InnerSession : source as Session;
            SessionClient? concrete = live ?? source as SessionClient;
            if (concrete != null &&
                live?.ComplexTypes.Discovery != ComplexTypeDiscovery.OnDemand &&
                (live?.TransportChannel is IManagedTransportChannel and not ManagedTransportChannelLease ||
                    (concrete is not ISessionBinding && concrete.GetType() != typeof(SessionClient) &&
                        concrete.GetType() != typeof(SessionClientBatched) && concrete.GetType() != typeof(Session))))
            {
                // A replacement client cannot reproduce custom Call or request-header overrides.
                if (source is ManagedSession manager && live != null)
                {
                    return await manager.CallCustomHandleOwnerAsync<T>(live, SendAsync, ct).ConfigureAwait(false);
                }
                return await SendUnboundAsync().ConfigureAwait(false);
            }
            // Reuse an existing request context rather than nesting one.
            if (source is Session { IsGenerationBound: false } or ManagedSession)
            {
                SessionRequestContext context = await CaptureHandleOwnerAsync((ISession)source, ct)
                    .ConfigureAwait(false);
                await using (context.ConfigureAwait(false))
                {
                    return await SendAsync(new CallOwner(context.Session, () => !context.Invalidated.IsCompleted))
                        .ConfigureAwait(false);
                }
            }
            if (source is ISessionBinding existing && source is not SessionClient { IsNativeBinding: true })
            {
                return await SendAsync(new CallOwner(source, () => existing.IsCurrent)).ConfigureAwait(false);
            }
            ISessionClient? binding;
            try
            {
                binding = source switch
                {
                    Client.Session => null,
                    SessionClient bare => await bare.CaptureDispatchAsync(ct).ConfigureAwait(false),
                    ISessionBindingProvider provider => await provider.CreateBindingAsync(ct).ConfigureAwait(false),
                    _ => null
                };
            }
            catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadNotSupported)
            {
                // Only acquisition is optional. Never retry a method after it may have been sent.
                ct.ThrowIfCancellationRequested();
                return await SendUnboundAsync().ConfigureAwait(false);
            }
            using (binding)
            {
                return binding != null ? await SendAsync(new CallOwner(binding)).ConfigureAwait(false) :
                    await SendUnboundAsync().ConfigureAwait(false);
            }

            ValueTask<T> SendUnboundAsync()
            {
                if (concrete != null)
                {
                    return SendAsync(new CallOwner(source, concrete.CaptureDispatchValidation()));
                }
                NodeId id = source.SessionId;
                ITransportChannel channel = source.TransportChannel;
                return SendAsync(new CallOwner(source, () => source.SessionId == id &&
                    ReferenceEquals(source.TransportChannel, channel)));
            }

            ValueTask<T> SendAsync(CallOwner owner)
            {
                if (original is IActiveSessionSource active && !ReferenceEquals(source, active.Current))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidState);
                }
                owner.Validate();
                return operation(owner);
            }
        }

        /// <summary>
        /// A file handle belongs to the authenticated server session, not a particular transport connection.
        /// Wait outside the service reader and still reject a replacement session, token or URI mapping.
        /// </summary>
        internal static async ValueTask<SessionRequestContext> CaptureHandleOwnerAsync(
            ISession owner, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (owner.TransportChannel is ManagedTransportChannelLease lease)
            {
                await lease.Entry.WaitForReadyAsync(ct).ConfigureAwait(false);
            }
            if (owner is ManagedSession managed)
            {
                return await managed.CaptureRequestContextAsync(false, ct, handleOwner: true).ConfigureAwait(false);
            }
            return ((Session)owner).CreateRequestContext(owner: null, handleOwner: true);
        }

        /// <summary>
        /// Validates and begins a single send while the owner's service gate and session identity guard are held.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal ValueTask<IServiceResponse> SendAsync(
            Session current,
            long generation,
            NodeId authenticationToken,
            IServiceRequest request,
            CancellationToken ct,
            IResponseContextFactory? responseContextFactory = null)
        {
            if (m_invalidated.Task.IsCompleted ||
                m_metadataOwner is { IsCurrent: false } ||
                !ReferenceEquals(current, m_originalSession) ||
                generation != m_generation ||
                current.SessionId != SessionId ||
                authenticationToken != m_authenticationToken ||
                !ReferenceEquals(current.NullableTransportChannel, m_originalChannel) ||
                (m_lease != null &&
                    (!m_lease.IsActive ||
                        !ReferenceEquals(m_lease.Entry, m_entry) ||
                        m_entry!.State != ChannelState.Ready ||
                        (!m_handleOwner &&
                            (m_entry.ReconnectGeneration != m_channelGeneration ||
                                !ReferenceEquals(m_entry.Underlying, m_transport))))) ||
                !Matches(current.NamespaceUris, m_messageContext.NamespaceUris, m_namespaceUris, m_namespaceEpoch) ||
                !Matches(current.ServerUris, m_messageContext.ServerUris, m_serverUris, m_serverEpoch))
            {
                Invalidate();
                throw InvalidSession();
            }
            if (request is CreateSessionRequest or ActivateSessionRequest or CloseSessionRequest)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported,
                    "A borrowed request context cannot change or close the owning server session.");
            }
            request.RequestHeader ??= new RequestHeader();
            if (!request.RequestHeader.AuthenticationToken.IsNull &&
                request.RequestHeader.AuthenticationToken != m_authenticationToken)
            {
                throw InvalidSession();
            }
            ct.ThrowIfCancellationRequested();
            if (m_requireConfidentiality)
            {
                ValidateConfidentiality(m_transport.EndpointDescription);
            }
            request.RequestHeader.AuthenticationToken = m_authenticationToken;
            m_metadataOwner?.RecordMetadataRequest();

            if (m_handleOwner && m_entry != null)
            {
                ITransportChannel transport = m_entry.Underlying ?? throw InvalidSession();
                return transport.SendRequestAsync(request, ct);
            }

            // A managed lease may wait, swap transports, retry, or reject an already completed
            // response on cancellation. Send once on the physical transport captured above instead.
            return m_applicationClient && m_lease != null && ManagedTransportChannelLease.IsIdempotentRequest(request)
                ? SendIdempotentAsync(current, request, responseContextFactory, ct)
                : DispatchAsync(current, request, responseContextFactory, ct);
        }

        private ValueTask<IServiceResponse> DispatchAsync(
            Session current, IServiceRequest request, IResponseContextFactory? factory, CancellationToken ct)
        {
            return factory switch
            {
                null => m_transport.SendRequestAsync(request, ct),
                ComplexValueOrigin origin => current.SendForGenerationAsync(m_transport, request, origin, ct),
                _ => ResponsePolicyChannel.SendAsync(m_transport, request, factory, ct)
            };
        }

        private async ValueTask<IServiceResponse> SendIdempotentAsync(
            Session current, IServiceRequest request, IResponseContextFactory? factory, CancellationToken ct)
        {
            try
            {
                return await DispatchAsync(current, request, factory, ct).ConfigureAwait(false);
            }
            catch (ServiceResultException ex) when (!ct.IsCancellationRequested &&
                ManagedTransportChannelLease.IsTransientChannelError(ex.StatusCode))
            {
                throw new ServiceResultException(
                    new InterruptedApplicationRequest(ex, m_lease!, m_entry!, m_channelGeneration));
            }
        }

        /// <summary>
        /// Promotes a borrowed session without trusting its advertised metadata or adopting a newer owner generation.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async ValueTask<SessionRequestContext> CaptureConfidentialCopyAsync(CancellationToken ct)
        {
            if (m_invalidated.Task.IsCompleted)
            {
                throw InvalidSession();
            }
            SessionRequestContext captured = await CaptureConfidentialAsync(
                (ISession?)m_owner ?? m_originalSession, ct).ConfigureAwait(false);
            if (m_invalidated.Task.IsCompleted ||
                !ReferenceEquals(captured.m_originalSession, m_originalSession) ||
                captured.m_generation != m_generation ||
                captured.SessionId != SessionId ||
                captured.m_authenticationToken != m_authenticationToken ||
                !ReferenceEquals(captured.m_originalChannel, m_originalChannel) ||
                !ReferenceEquals(captured.m_transport, m_transport) ||
                captured.m_channelGeneration != m_channelGeneration ||
                !captured.m_namespaceUris.Equals(m_namespaceUris) ||
                !captured.m_serverUris.Equals(m_serverUris))
            {
                Invalidate();
                await captured.DisposeAsync().ConfigureAwait(false);
                throw InvalidSession();
            }
            return captured;
        }

        /// <summary>
        /// Checks the physical channel, not mutable advertised session metadata, before any confidential send.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void ValidateConfidentiality(EndpointDescription? endpoint)
        {
            if (!m_requireConfidentiality)
            {
                return;
            }
            if (endpoint == null ||
                !MessageSecurityRules.ProvidesConfidentiality(
                    endpoint.SecurityMode, endpoint.SecurityPolicyUri))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityModeInsufficient,
                    "Confidential method arguments require an encrypted channel.");
            }
        }

        /// <summary>
        /// Captures the transport endpoint without invoking provider clone overrides.
        /// </summary>
        internal static EndpointDescription SnapshotEndpoint(EndpointDescription? source)
        {
            if (source == null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "The captured transport has no endpoint description.");
            }

            ApplicationDescription application = source.Server ?? new ApplicationDescription();
            ArrayOf<string> discoveryUrls = application.DiscoveryUrls;
            LocalizedText applicationName = application.ApplicationName.Copy();
            ArrayOf<UserTokenPolicy> sourcePolicies = source.UserIdentityTokens;
            var policies = new UserTokenPolicy[sourcePolicies.Count];
            for (int i = 0; i < policies.Length; i++)
            {
                UserTokenPolicy? policy = sourcePolicies[i];
                if (policy == null)
                {
                    policies[i] = null!;
                    continue;
                }
                policies[i] = new UserTokenPolicy
                {
                    PolicyId = policy.PolicyId,
                    TokenType = policy.TokenType,
                    IssuedTokenType = policy.IssuedTokenType,
                    IssuerEndpointUrl = policy.IssuerEndpointUrl,
                    SecurityPolicyUri = policy.SecurityPolicyUri
                };
            }

            ByteString certificate = source.ServerCertificate;
            return new EndpointDescription
            {
                EndpointUrl = source.EndpointUrl,
                Server = new ApplicationDescription
                {
                    ApplicationUri = application.ApplicationUri,
                    ProductUri = application.ProductUri,
                    ApplicationName = applicationName,
                    ApplicationType = application.ApplicationType,
                    GatewayServerUri = application.GatewayServerUri,
                    DiscoveryProfileUri = application.DiscoveryProfileUri,
                    DiscoveryUrls = discoveryUrls.IsNull ? default : discoveryUrls.Span.ToArray().ToArrayOf()
                },
                ServerCertificate = certificate.IsNull ? default : ByteString.From(certificate.Span),
                SecurityMode = source.SecurityMode,
                SecurityPolicyUri = source.SecurityPolicyUri,
                UserIdentityTokens = sourcePolicies.IsNull ? default : policies.ToArrayOf(),
                TransportProfileUri = source.TransportProfileUri,
                SecurityLevel = source.SecurityLevel,
                ProxyUrl = source.ProxyUrl
            };
        }

        /// <summary>
        /// Copies all configured transport and decoder limits without invoking provider clone overrides.
        /// </summary>
        internal static EndpointConfiguration? SnapshotEndpointConfiguration(EndpointConfiguration? source)
        {
            return source == null ? null : new EndpointConfiguration
            {
                OperationTimeout = source.OperationTimeout,
                UseBinaryEncoding = source.UseBinaryEncoding,
                MaxStringLength = source.MaxStringLength,
                MaxByteStringLength = source.MaxByteStringLength,
                MaxArrayLength = source.MaxArrayLength,
                MaxMessageSize = source.MaxMessageSize,
                MaxBufferSize = source.MaxBufferSize,
                ChannelLifetime = source.ChannelLifetime,
                SecurityTokenLifetime = source.SecurityTokenLifetime,
                MaxEncodingNestingLevels = source.MaxEncodingNestingLevels,
                MaxDecoderRecoveries = source.MaxDecoderRecoveries
            };
        }

        /// <summary>
        /// Detaches opaque identity storage while preserving all identifier kinds and null semantics.
        /// </summary>
        internal static NodeId SnapshotNodeId(NodeId source)
        {
            return source.TryGetValue(out ByteString bytes)
                ? new NodeId(bytes.Copy(), source.NamespaceIndex)
                : source;
        }

        /// <summary>
        /// Tests table identity without allocating another copy for every dispatch.
        /// </summary>
        private bool Matches(StringTable table, StringTable local, ArrayOf<string> captured, long epoch)
        {
            // Private discovery and application clients see appends made by the decoder.
            // Public request contexts continue to require exactly the captured mappings.
            return m_shareMappings
                ? ReferenceEquals(table, local) && table.MappingEpoch == epoch
                : table.Count == captured.Count && ComplexValueOrigin.Matches(table, captured);
        }

        /// <summary>
        /// Creates a failure that never includes authentication material.
        /// </summary>
        private static ServiceResultException InvalidSession()
        {
            return new ServiceResultException(
                StatusCodes.BadSessionIdInvalid,
                "The captured session generation or namespace mapping is no longer current.");
        }

        /// <summary>
        /// Signals invalidation without running a consumer's continuation inside recovery.
        /// </summary>
        private void Invalidate()
        {
            m_invalidated.TrySetResult(true);
        }

        /// <summary>
        /// Invalidates conservatively rather than following reconnection or failover.
        /// </summary>
        private void OnConnectionStateChanged(object? sender, ConnectionStateChangedEventArgs args)
        {
            if (args.NewState != ConnectionState.Connected)
            {
                Invalidate();
            }
        }

        /// <summary>
        /// Detects recovery initiated by the shared channel manager.
        /// </summary>
        private void OnChannelStateChanged(ManagedSession sender, ChannelStateChange change)
        {
            if (change.NewState != ChannelState.Ready)
            {
                Invalidate();
            }
        }

        /// <summary>
        /// A non-owning transport for the existing generated Session implementation.
        /// </summary>
        private sealed class RequestContextTransport :
            ITransportChannel,
            IResponsePolicyChannel
        {
            public RequestContextTransport(SessionRequestContext context)
            {
                m_context = context;
                OperationTimeout = context.m_originalSession.OperationTimeout;
            }

            /// <inheritdoc/>
            public TransportChannelFeatures SupportedFeatures => TransportChannelFeatures.None;

            /// <inheritdoc/>
            public EndpointDescription EndpointDescription => m_context.m_endpoint;

            /// <inheritdoc/>
            public EndpointConfiguration EndpointConfiguration => m_context.m_endpointConfiguration;

            /// <inheritdoc/>
            public byte[] ChannelThumbprint => m_context.m_transport.ChannelThumbprint;

            /// <inheritdoc/>
            public byte[] ClientChannelCertificate => m_context.m_transport.ClientChannelCertificate;

            /// <inheritdoc/>
            public byte[] ServerChannelCertificate => m_context.m_transport.ServerChannelCertificate;

            /// <inheritdoc/>
            public IServiceMessageContext MessageContext => m_context.m_messageContext;

            /// <inheritdoc/>
            public int OperationTimeout { get; set; }

            /// <inheritdoc/>
            public ValueTask ReconnectAsync(
                ITransportWaitingConnection? connection = null, CancellationToken ct = default)
            {
                throw new ServiceResultException(
                    StatusCodes.BadNotSupported, "A borrowed request context cannot reconnect its owner.");
            }

            /// <inheritdoc/>
            public ValueTask<IServiceResponse> SendRequestAsync(IServiceRequest request, CancellationToken ct = default)
            {
                if (m_context.m_invalidated.Task.IsCompleted)
                {
                    throw InvalidSession();
                }

                if (m_context.m_handleOwner && m_context.m_entry != null)
                {
                    return SendHandleRequestAsync(request, ct);
                }
                return m_context.m_owner != null
                    ? m_context.m_owner.SendRequestContextAsync(m_context, request, ct)
                    : m_context.m_originalSession.SendRequestContextAsync(m_context, request, ct);
            }

            private async ValueTask<IServiceResponse> SendHandleRequestAsync(
                IServiceRequest request, CancellationToken ct)
            {
                await m_context.m_entry!.WaitForReadyAsync(ct).ConfigureAwait(false);
                if (m_context.m_owner != null)
                {
                    return await m_context.m_owner.SendRequestContextAsync(m_context, request, ct)
                        .ConfigureAwait(false);
                }
                return await m_context.m_originalSession.SendRequestContextAsync(m_context, request, ct)
                    .ConfigureAwait(false);
            }

            /// <inheritdoc/>
            ValueTask<IServiceResponse> IResponsePolicyChannel.SendRequestAsync(
                IServiceRequest request,
                IResponseContextFactory responseContextFactory,
                CancellationToken ct)
            {
                return m_context.m_owner != null
                    ? m_context.m_owner.SendRequestContextAsync(m_context, request, ct, responseContextFactory)
                    : m_context.m_originalSession.SendRequestContextAsync(
                        m_context, request, ct, responseContextFactory);
            }

            /// <inheritdoc/>
            public ValueTask CloseAsync(CancellationToken ct = default)
            {
                Dispose();
                return default;
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                m_context.Invalidate();
            }

            /// <summary>
            /// Captures confidentiality at the physical owner, never at this metadata-only adapter.
            /// </summary>
            internal ValueTask<SessionRequestContext> CaptureConfidentialAsync(CancellationToken ct)
            {
                return m_context.CaptureConfidentialCopyAsync(ct);
            }

            private readonly SessionRequestContext m_context;
        }

        private readonly ManagedSession? m_owner;
        private readonly bool m_applicationClient;
        private readonly bool m_handleOwner;
        private readonly Session m_originalSession;
        private readonly Session m_session;
        private readonly RequestContextTransport m_requestTransport;
        private readonly long m_generation;
        private readonly NodeId m_authenticationToken;
        private readonly ITransportChannel m_originalChannel;
        private readonly ComplexTypeCoordinator? m_metadataOwner;
        private readonly ITransportChannel m_transport;
        private readonly ManagedTransportChannelLease? m_lease;
        private readonly ChannelEntry? m_entry;
        private readonly long m_channelGeneration;
        private readonly long m_namespaceEpoch;
        private readonly long m_serverEpoch;
        private readonly ArrayOf<string> m_namespaceUris;
        private readonly ArrayOf<string> m_serverUris;
        private readonly ServiceMessageContext m_messageContext;
        private readonly bool m_shareMappings;
        private readonly EndpointDescription m_endpoint;
        private readonly EndpointConfiguration m_endpointConfiguration;

        /// <summary>Whether every physical dispatch requires an encrypted channel.</summary>
        private readonly bool m_requireConfidentiality;

        private readonly TaskCompletionSource<bool> m_invalidated =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int m_disposed;
    }
}
