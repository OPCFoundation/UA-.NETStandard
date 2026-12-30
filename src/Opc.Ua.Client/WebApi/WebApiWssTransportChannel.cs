// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
#if NET7_0_OR_GREATER
using System.Net.Security;
#endif
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Client.WebApi
{
    /// <summary>
    /// <see cref="ITransportChannel"/> adapter for the WSS
    /// <c>opcua+openapi</c> sub-protocol (OPC UA Part 6 §7.5.2). Wraps a
    /// <see cref="ClientWebSocket"/> that negotiates either
    /// <see cref="Profiles.OpcUaWsSubProtocolOpenApi"/> or the
    /// bearer-token variant
    /// <c>opcua+openapi+&lt;accesstoken&gt;</c>. Each request/response
    /// round-trip writes / reads a single WebSocket text frame with a
    /// JSON message. <see cref="WebApiClientOptions.WssMessageFormat"/>
    /// selects its form: the message of Part 6 §5.4.9 or the envelope of
    /// Part 6 G.3. The channel reads responses in both forms (the
    /// server-side <c>HttpsTransportListener.AcceptWebSocketOpenApiAsync</c>
    /// answers in the form of the request).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Requests are multiplexed using connection-local wire handles, without
    /// changing caller-owned requests or caller-visible response handles. A single
    /// receive loop dispatches responses, so a pending Publish does not block other
    /// services. Terminal requests are retired immediately and late responses cannot
    /// complete a newer request that reuses the caller's handle.
    /// </para>
    /// <para>
    /// Bearer authentication rides in the sub-protocol name because
    /// browser WebSocket APIs forbid custom HTTP headers; supply the
    /// token via <see cref="WebApiClientOptions.BearerToken"/> and the
    /// channel includes it in the offer. The peer must select an offered
    /// protocol before the channel opens.
    /// </para>
    /// </remarks>
    public sealed class WebApiWssTransportChannel : ITransportChannel, ISecureChannel, IResponsePolicyChannel
    {
        private readonly ITelemetryContext m_telemetry;
        private readonly ILogger m_logger;
        private readonly WebApiClientOptions m_userOptions;
        private readonly TimeProvider m_timeProvider;
        private readonly Lock m_connectionLock = new();
        private Connection? m_connection;
        private TransportChannelSettings? m_settings;
        private ChannelQuotas? m_quotas;
        private Uri? m_url;
        private bool m_disposed;

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="telemetry">Telemetry context propagated into the
        /// channel's <see cref="MessageContext"/>.</param>
        /// <param name="options">Default Web API client options. The
        /// channel reads
        /// <see cref="WebApiClientOptions.BearerToken"/> to negotiate
        /// the <c>opcua+openapi+&lt;accesstoken&gt;</c> variant; other
        /// fields (Basic / HttpMessageHandler) are ignored on this
        /// transport.</param>
        /// <param name="timeProvider">Optional time provider used for request deadlines.</param>
        public WebApiWssTransportChannel(
            ITelemetryContext telemetry,
            WebApiClientOptions? options = null,
            TimeProvider? timeProvider = null)
        {
            m_telemetry = telemetry
                ?? throw new ArgumentNullException(nameof(telemetry));
            m_logger = m_telemetry.CreateLogger<WebApiWssTransportChannel>();
            m_userOptions = options ?? new WebApiClientOptions();
            m_timeProvider = timeProvider ?? TimeProvider.System;
        }

        /// <summary>
        /// Gets a value indicating whether this compiled assembly performs
        /// custom OPC UA server certificate validation for outbound WSS
        /// connections.
        /// </summary>
        /// <remarks>
        /// The custom validation callback relies on
        /// <c>ClientWebSocketOptions.RemoteCertificateValidationCallback</c>,
        /// which is only available on .NET 7 or later. When the assembly is
        /// compiled for an older target framework (for example
        /// <c>net48</c>) the callback cannot be wired up and this
        /// probe returns <see langword="false"/>, allowing callers and tests to
        /// react at runtime instead of assuming compile-time availability.
        /// </remarks>
        public static bool IsServerCertificateValidationSupported =>
#if NET7_0_OR_GREATER
            true;
#else
            false;
#endif

        /// <inheritdoc/>
        public string UriScheme => Utils.UriSchemeOpcWssOpenApi;

        /// <inheritdoc/>
        public TransportChannelFeatures SupportedFeatures => TransportChannelFeatures.Reconnect;

        /// <inheritdoc/>
        public EndpointDescription EndpointDescription
            => m_settings?.Description ?? throw BadNotConnected();

        /// <inheritdoc/>
        public EndpointConfiguration EndpointConfiguration
            => m_settings?.Configuration ?? throw BadNotConnected();

        /// <inheritdoc/>
        public IServiceMessageContext MessageContext
            => m_quotas?.MessageContext ?? throw BadNotConnected();

        /// <inheritdoc/>
        public ChannelToken CurrentToken => new();

        /// <inheritdoc/>
        public byte[] ChannelThumbprint => [];

        /// <inheritdoc/>
        public byte[] ClientChannelCertificate { get; } = [];

        /// <inheritdoc/>
        public byte[] ServerChannelCertificate { get; } = [];

        /// <inheritdoc/>
        public event ChannelTokenActivatedEventHandler OnTokenActivated
        {
            add { }
            remove { }
        }

        /// <inheritdoc/>
        public int OperationTimeout { get; set; }

        /// <inheritdoc/>
        public async ValueTask OpenAsync(
            Uri url,
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            if (url == null)
            {
                throw new ArgumentNullException(nameof(url));
            }

            ThrowIfDisposed();

            if (settings == null)
            {
                throw new ArgumentNullException(nameof(settings));
            }
            Uri endpointUrl = NormalizeUrl(url);

            var quotas = new ChannelQuotas(new ServiceMessageContext(m_telemetry, settings.Factory!)
            {
                MaxArrayLength = settings.Configuration!.MaxArrayLength,
                MaxByteStringLength = settings.Configuration.MaxByteStringLength,
                MaxMessageSize = settings.Configuration.MaxMessageSize,
                MaxStringLength = settings.Configuration.MaxStringLength,
                MaxEncodingNestingLevels = settings.Configuration.MaxEncodingNestingLevels,
                MaxDecoderRecoveries = settings.Configuration.MaxDecoderRecoveries,
                NamespaceUris = settings.NamespaceUris!,
                ServerUris = settings.ServerUris ?? new StringTable()
            })
            {
                MaxBufferSize = settings.Configuration.MaxBufferSize,
                MaxMessageSize = settings.Configuration.MaxMessageSize,
                ChannelLifetime = settings.Configuration.ChannelLifetime,
                SecurityTokenLifetime = settings.Configuration.SecurityTokenLifetime,
                CertificateValidator = settings.CertificateValidator,
                SecurityPolicyRegistry = settings.SecurityPolicyRegistry
            };

            string? bearerToken = m_userOptions.BearerToken;
            bool hasBearerToken = !string.IsNullOrEmpty(bearerToken);
            if (hasBearerToken)
            {
                // Never send the companion token without TLS, even if the server does not echo it.
                if (!IsSecureScheme(endpointUrl))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityChecksFailed,
                        "Bearer access token must not be sent over plain HTTP/WS. " +
                        "Use a wss:// (TLS) endpoint or omit BearerToken.");
                }
                m_logger.WSSOpcuaOpenapiAccesstokenBearerToken();
            }

            bool offerBase = !hasBearerToken || m_userOptions.OfferWssBearerAsCompanion;
            string? bearerProtocol = hasBearerToken
                ? Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + bearerToken
                : null;
            var ws = new ClientWebSocket();
            if (offerBase)
            {
                ws.Options.AddSubProtocol(Profiles.OpcUaWsSubProtocolOpenApi);
            }
            if (bearerProtocol != null)
            {
                ws.Options.AddSubProtocol(bearerProtocol);
            }

            if (settings.ClientCertificate != null)
            {
                Certificate cert = settings.ClientCertificate.AddRef();
                try
                {
                    X509Certificate2 x509 = cert.AsX509Certificate2();
                    ws.Options.ClientCertificates ??= [];
                    ws.Options.ClientCertificates.Add(x509);
                }
                finally
                {
                    cert.Dispose();
                }
            }

            // TLS server-certificate validation: delegate to the OPC UA
            // CertificateValidator when one is configured (mirrors the
            // sibling HttpsTransportChannel.ServerCertificateCustom...
            // callback). When no validator is configured, fall back to
            // the TLS chain/hostname result so an attacker MITM can no
            // longer present an arbitrary certificate and be silently
            // trusted.
            // RemoteCertificateValidationCallback was added in .NET 7;
            // on net48 the property does not exist, so the channel falls
            // back to the OS-level TLS chain check.
#if NET7_0_OR_GREATER
            ws.Options.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) =>
                ValidateServerCertificate(sender, certificate, chain, errors, quotas.CertificateValidator);
#endif

            var connection = new Connection(ws, quotas, m_logger);
            lock (m_connectionLock)
            {
                if (m_disposed || m_connection != null)
                {
                    connection.Dispose();
                    ThrowIfDisposed();
                    throw new ServiceResultException(StatusCodes.BadInvalidState, "The channel is already open.");
                }
                m_url = endpointUrl;
                m_settings = settings;
                m_quotas = quotas;
                OperationTimeout = settings.Configuration.OperationTimeout;
                connection.Start();
                m_connection = connection;
            }
            try
            {
                using CancellationTokenSource timeout = m_timeProvider.CreateCancellationTokenSource(
                    OperationTimeout > 0 ? TimeSpan.FromMilliseconds(OperationTimeout) : Timeout.InfiniteTimeSpan);
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                try
                {
                    await connection.OpenAsync(endpointUrl, offerBase, bearerProtocol, opening.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadRequestTimeout,
                        "WSS OpenAPI connection timed out after {0} ms.",
                        OperationTimeout);
                }
            }
            catch
            {
                lock (m_connectionLock)
                {
                    if (ReferenceEquals(m_connection, connection))
                    {
                        m_connection = null;
                    }
                }
                connection.Stop(BadNotConnected());
                await connection.Receiver.ConfigureAwait(false);
                throw;
            }

            // Hydrate the EndpointDescription (server cert, app info,
            // user identity policies) from a sessionless GetEndpoints
            // over the freshly-opened WebSocket so Session.OpenAsync can
            // encrypt non-anonymous user tokens. Matches the
            // hydrate-on-open behaviour of WebApiTransportChannel; without
            // it, UserName under Basic256Sha256 NREs in RsaUtils.Encrypt.
            await HydrateEndpointFromServerAsync(settings, ct).ConfigureAwait(false);
        }

        private async Task HydrateEndpointFromServerAsync(
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            if (settings.Description == null || m_connection == null || m_quotas == null)
            {
                return;
            }
            if (settings.Description.ServerCertificate.Length > 0)
            {
                return;
            }

            var request = new GetEndpointsRequest
            {
                RequestHeader = new RequestHeader
                {
                    Timestamp = m_timeProvider.GetUtcNow().UtcDateTime,
                    RequestHandle = 1,
                    TimeoutHint = (uint)OperationTimeout
                },
                EndpointUrl = settings.Description.EndpointUrl
            };

            IServiceResponse response;
            try
            {
                response = await SendRequestAsync(request, ct).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            if (response is not GetEndpointsResponse endpointsResponse ||
                endpointsResponse.Endpoints.Count == 0)
            {
                return;
            }

            EndpointDescription? match = null;
            EndpointDescription? smNoneMatch = null;
            for (int i = 0; i < endpointsResponse.Endpoints.Count; i++)
            {
                EndpointDescription candidate = endpointsResponse.Endpoints[i];
                if (candidate.SecurityMode != MessageSecurityMode.None)
                {
                    continue;
                }
                if (Profiles.IsWssOpenApi(candidate.TransportProfileUri))
                {
                    match = candidate;
                    break;
                }
                smNoneMatch ??= candidate;
            }
            match ??= smNoneMatch;
            if (match == null)
            {
                return;
            }

            settings.Description.ServerCertificate = match.ServerCertificate;
            if (match.Server != null)
            {
                settings.Description.Server = match.Server;
            }
            if (match.UserIdentityTokens.Count > 0)
            {
                settings.Description.UserIdentityTokens = match.UserIdentityTokens;
            }
        }

        /// <inheritdoc/>
        public ValueTask OpenAsync(
            ITransportWaitingConnection connection,
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            if (connection == null)
            {
                throw new ArgumentNullException(nameof(connection));
            }
            return OpenAsync(connection.EndpointUrl, settings, ct);
        }

        /// <inheritdoc/>
        public async ValueTask CloseAsync(CancellationToken ct)
        {
            if (m_disposed)
            {
                return;
            }

            Connection? connection;
            lock (m_connectionLock)
            {
                connection = m_connection;
                m_connection = null;
            }
            if (connection == null)
            {
                return;
            }

            try
            {
                await connection.CloseOutputAsync(ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
                m_logger.WssConnectionClosed(exception);
            }
            finally
            {
                connection.Stop(new ServiceResultException(StatusCodes.BadConnectionClosed));
                await connection.Receiver.ConfigureAwait(false);
            }
        }

        /// <inheritdoc/>
        public async ValueTask ReconnectAsync(
            ITransportWaitingConnection? connection = null,
            CancellationToken ct = default)
        {
            ThrowIfDisposed();
            Uri url = connection?.EndpointUrl ?? m_url ?? throw BadNotConnected();
            TransportChannelSettings settings = m_settings ?? throw BadNotConnected();
            await CloseAsync(ct).ConfigureAwait(false);
            await OpenAsync(url, settings, ct).ConfigureAwait(false);
        }

        /// <inheritdoc/>
        public ValueTask<IServiceResponse> SendRequestAsync(
            IServiceRequest request,
            CancellationToken ct = default)
        {
            return SendRequestCoreAsync(request, null, ct);
        }

        /// <inheritdoc/>
        ValueTask<IServiceResponse> IResponsePolicyChannel.SendRequestAsync(
            IServiceRequest request,
            IResponseContextFactory responseContextFactory,
            CancellationToken ct)
        {
            return SendRequestCoreAsync(request, responseContextFactory, ct);
        }

        /// <summary>
        /// Decoder options applied to every inbound response. Clients
        /// typically don't know all server namespace URIs up front, so
        /// UpdateNamespaceTable=true lets the codec append unknown URIs
        /// to the message context's NamespaceTable on the fly. Without
        /// this, NodeIds whose namespace URI isn't already registered
        /// would decode as NodeId.Null (e.g. CreateSession's SessionId
        /// and AuthenticationToken would be lost).
        /// </summary>
        private static readonly JsonDecoderOptions s_decoderOptions = new()
        {
            UpdateNamespaceTable = true
        };

        /// <summary>
        /// Encodes a request in the form of <see cref="WebApiClientOptions.WssMessageFormat"/>.
        /// </summary>
        private byte[] EncodeServiceRequest(IServiceRequest request, IServiceMessageContext context)
        {
            if (m_userOptions.WssMessageFormat == WebApiWssMessageFormat.OpenApiEnvelope)
            {
                ArrayOf<string?> localeIds = m_userOptions.WssLocaleIds!;
                return OpenApiMessageEnvelope.Encode(request, localeIds.Count > 0 ? localeIds : default, context);
            }

            using var memory = new MemoryStream();
            using (var encoder = new JsonEncoder(memory, context, JsonEncoderOptions.Compact))
            {
                encoder.EncodeMessage(request, request.TypeId);
            }
            return memory.ToArray();
        }

        /// <summary>
        /// Decodes a response in either form, whatever the form of the request was.
        /// </summary>
        private static IServiceResponse DecodeServiceResponse(
            byte[] payload,
            bool hasEnvelope,
            IServiceMessageContext context)
        {
            IServiceResponse response;
            if (hasEnvelope)
            {
                response = OpenApiMessageEnvelope.Decode<IServiceResponse>(
                    payload, context, out _, s_decoderOptions);
            }
            else
            {
                using var decoder = new JsonDecoder(
                    new System.Buffers.ReadOnlySequence<byte>(payload),
                    context,
                    s_decoderOptions);
                response = decoder.DecodeMessage<IServiceResponse>();
            }
            if (response?.ResponseHeader == null)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError, "The response header is missing.");
            }
            return response;
        }

        /// <summary>
        /// Reads the RequestHandle of a response in either form without decoding it; 0 if it has none.
        /// </summary>
        /// <param name="payload">The message.</param>
        /// <param name="hasEnvelope">Whether the message has the OpenAPI envelope.</param>
        /// <param name="context">The context of the message.</param>
        /// <param name="hasResponse">False for an envelope with no response in it.</param>
        private static uint ReadRequestHandle(
            ReadOnlySpan<byte> payload,
            bool hasEnvelope,
            IServiceMessageContext context,
            out bool hasResponse)
        {
            hasResponse = !hasEnvelope;
            if (!hasEnvelope)
            {
                return RequestHandleReader.FromJsonResponse(payload, context);
            }
            try
            {
                var reader = new Utf8JsonReader(payload, new JsonReaderOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                    MaxDepth = context.MaxEncodingNestingLevels
                });
                reader.Read();
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    bool isBody = reader.ValueTextEquals("Body");
                    reader.Read();
                    if (isBody)
                    {
                        hasResponse = reader.TokenType == JsonTokenType.StartObject;
                        // the response starts here; what follows it is ignored
                        return RequestHandleReader.FromJsonResponse(
                            payload[(int)reader.TokenStartIndex..], context);
                    }
                    reader.Skip();
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // malformed before the response
            }
            return 0;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (m_connectionLock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                m_connection?.Dispose();
                m_connection = null;
            }
            m_settings?.ServerCertificate?.Dispose();
            m_settings?.ClientCertificate?.Dispose();
            m_settings?.ClientCertificateChain?.Dispose();
        }

        private sealed class PendingRequest
        {
            public PendingRequest(uint callerHandle, uint wireHandle, IResponseContextFactory? responseContextFactory)
            {
                CallerHandle = callerHandle;
                WireHandle = wireHandle;
                ResponseContextFactory = responseContextFactory;
            }

            public uint CallerHandle { get; }
            public uint WireHandle { get; }
            public IResponseContextFactory? ResponseContextFactory { get; }

            public TaskCompletionSource<IServiceResponse> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class Connection : IDisposable
        {
            public Connection(ClientWebSocket socket, ChannelQuotas quotas, ILogger logger)
            {
                Socket = socket;
                Quotas = quotas;
                ShutdownToken = m_shutdown.Token;
                m_logger = logger;
            }

            public ClientWebSocket Socket { get; }
            public ChannelQuotas Quotas { get; }
            public CancellationToken ShutdownToken { get; }
            public TaskCompletionSource<bool> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task Receiver { get; private set; } = Task.CompletedTask;

            public void Start()
            {
                m_started = true;
                Receiver = ReceiveResponsesAsync();
            }

            public async Task OpenAsync(Uri endpointUrl, bool offerBase, string? bearerProtocol, CancellationToken ct)
            {
                if (!TryBeginOperation())
                {
                    throw new ServiceResultException(StatusCodes.BadConnectionClosed);
                }
                try
                {
                    using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct, ShutdownToken);
                    try
                    {
#if NET
                        if (Quotas.CertificateValidator != null)
                        {
                            await OfflineTls.ConnectAsync(Socket, endpointUrl, opening.Token).ConfigureAwait(false);
                        }
                        else
#endif
                        {
                            await Socket.ConnectAsync(endpointUrl, opening.Token).ConfigureAwait(false);
                        }
                    }
                    catch (WebSocketException ex) when (IsSubProtocolError(ex, bearerProtocol))
                    {
                        // Do not retain the framework exception: it can include the offered credential.
                        throw SubProtocolNegotiationFailed();
                    }
                    opening.Token.ThrowIfCancellationRequested();
                    string? selected = Socket.SubProtocol;
                    bool selectedBase = offerBase &&
                        string.Equals(selected, Profiles.OpcUaWsSubProtocolOpenApi, StringComparison.Ordinal);
                    bool selectedBearer = bearerProtocol != null &&
                        string.Equals(selected, bearerProtocol, StringComparison.Ordinal);
                    if (!selectedBase && !selectedBearer)
                    {
                        throw SubProtocolNegotiationFailed();
                    }
                    Opened.TrySetResult(true);
                }
                finally
                {
                    CompleteOperation();
                }
            }

            public PendingRequest Register(
                IServiceRequest wireRequest,
                IResponseContextFactory? responseContextFactory)
            {
                lock (m_lock)
                {
                    if (m_stopped || Opened.Task.Status != TaskStatus.RanToCompletion)
                    {
                        throw new ServiceResultException(StatusCodes.BadConnectionClosed);
                    }
                    wireRequest.RequestHeader ??= new RequestHeader();
                    uint callerHandle = wireRequest.RequestHeader.RequestHandle;
                    if (m_callers.ContainsKey(callerHandle))
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadInvalidArgument, "RequestHandle is already in use on this channel.");
                    }
                    if (m_lastRequestHandle < uint.MaxValue)
                    {
                        uint wireHandle = ++m_lastRequestHandle;
                        if (wireRequest is CancelRequest cancel)
                        {
                            // Reserve a valid IntegerId that never identifies an outstanding service request.
                            cancel.RequestHandle = m_callers.TryGetValue(
                                cancel.RequestHandle, out PendingRequest? target)
                                ? target.WireHandle
                                : kUnknownCancelTargetHandle;
                        }
                        wireRequest.RequestHeader.RequestHandle = wireHandle;
                        var pending = new PendingRequest(callerHandle, wireHandle, responseContextFactory);
                        m_pending.Add(wireHandle, pending);
                        m_callers.Add(callerHandle, pending);
                        return pending;
                    }
                }

                var failure = new ServiceResultException(
                    StatusCodes.BadConnectionClosed, "WebSocket request handles are exhausted; reopen the channel.");
                Stop(failure);
                throw failure;
            }

            public bool Remove(PendingRequest pending)
            {
                lock (m_lock)
                {
                    if (!m_pending.Remove(pending.WireHandle))
                    {
                        return false;
                    }
                    m_callers.Remove(pending.CallerHandle);
                    return true;
                }
            }

            public async Task SendAsync(
                byte[] bytes, IResponseContextFactory? responseContextFactory, CancellationToken ct)
            {
                if (!TryBeginOperation())
                {
                    throw new ServiceResultException(StatusCodes.BadConnectionClosed);
                }
                bool admitted = false;
                try
                {
                    using var sending = CancellationTokenSource.CreateLinkedTokenSource(ct, ShutdownToken);
                    await m_sendLock.WaitAsync(sending.Token).ConfigureAwait(false);
                    try
                    {
                        responseContextFactory?.ValidateDispatch();
                        admitted = true;
                        _ = SendPayloadAsync(bytes);
                    }
                    finally
                    {
                        if (!admitted)
                        {
                            m_sendLock.Release();
                        }
                    }
                }
                finally
                {
                    if (!admitted)
                    {
                        CompleteOperation();
                    }
                }
            }

            private async Task SendPayloadAsync(byte[] bytes)
            {
                try
                {
                    await Socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text,
                        endOfMessage: true, ShutdownToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    m_logger.WssConnectionClosed(exception);
                    Stop(new ServiceResultException(
                        StatusCodes.BadConnectionClosed, "The WebSocket send failed.", exception));
                }
                finally
                {
                    m_sendLock.Release();
                    CompleteOperation();
                }
            }

            public async Task CloseOutputAsync(CancellationToken ct)
            {
                if (!TryBeginOperation())
                {
                    return;
                }
                try
                {
                    using var closing = CancellationTokenSource.CreateLinkedTokenSource(ct, ShutdownToken);
                    await m_sendLock.WaitAsync(closing.Token).ConfigureAwait(false);
                    try
                    {
                        if (Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        {
                            await Socket.CloseOutputAsync(
                                WebSocketCloseStatus.NormalClosure, string.Empty, closing.Token).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        m_sendLock.Release();
                    }
                }
                finally
                {
                    CompleteOperation();
                }
            }

            public void Stop(Exception failure)
            {
                PendingRequest[] pending;
                lock (m_lock)
                {
                    if (m_stopped)
                    {
                        return;
                    }
                    m_stopped = true;
                    pending = [.. m_pending.Values];
                    m_pending.Clear();
                    m_callers.Clear();
                }
                try
                {
                    foreach (PendingRequest request in pending)
                    {
                        request.Completion.TrySetException(failure);
                    }
                    try
                    {
                        m_shutdown.Cancel();
                    }
                    catch (AggregateException exception)
                    {
                        m_logger.WssConnectionClosed(exception);
                    }
                    finally
                    {
                        Socket.Abort();
                    }
                }
                finally
                {
                    lock (m_lock)
                    {
                        m_stopCompleted = true;
                        if (m_operationCount == 0)
                        {
                            m_operationsDrained.TrySetResult(true);
                        }
                    }
                }
            }

            public void Dispose()
            {
                Stop(new ServiceResultException(StatusCodes.BadConnectionClosed));
                if (!m_started)
                {
                    DisposeResources();
                }
            }

            private PendingRequest? MatchResponse(byte[] bytes, bool hasEnvelope)
            {
                uint wireHandle = ReadRequestHandle(
                    bytes, hasEnvelope, Quotas.MessageContext, out bool hasResponse);
                lock (m_lock)
                {
                    if (m_pending.TryGetValue(wireHandle, out PendingRequest? pending))
                    {
                        return pending.Completion.Task.IsCompleted ? null : pending;
                    }
                    if (wireHandle > kUnknownCancelTargetHandle && wireHandle <= m_lastRequestHandle)
                    {
                        return null;
                    }
                }

                // Distinguish a malformed envelope from an unsolicited response without
                // activating any service or application fields for an unissued handle.
                using var decoder = new JsonDecoder(
                    new System.Buffers.ReadOnlySequence<byte>(bytes), Quotas.MessageContext);
                NodeId typeId = decoder.ReadNodeId(hasEnvelope ? "ServiceId" : "UaTypeId");
                throw new ServiceResultException(
                    hasResponse && Quotas.MessageContext.Factory.TryGetEncodeableType(typeId, out _)
                        ? StatusCodes.BadUnknownResponse
                        : StatusCodes.BadDecodingError);
            }

            private bool TryBeginOperation()
            {
                lock (m_lock)
                {
                    if (m_stopped)
                    {
                        return false;
                    }
                    m_operationCount++;
                    return true;
                }
            }

            private void CompleteOperation()
            {
                lock (m_lock)
                {
                    m_operationCount--;
                    if (m_stopCompleted && m_operationCount == 0)
                    {
                        m_operationsDrained.TrySetResult(true);
                    }
                }
            }

            private void ProcessResponse(byte[] bytes)
            {
                bool hasEnvelope = OpenApiMessageEnvelope.IsEnvelope(bytes, Quotas.MessageContext);
                PendingRequest? pending = MatchResponse(bytes, hasEnvelope);
                if (pending == null)
                {
                    return;
                }
                IServiceResponse response;
                try
                {
                    IServiceMessageContext context = Quotas.MessageContext;
                    response = DecodeServiceResponse(
                        bytes, hasEnvelope, pending.ResponseContextFactory?.Create(context) ?? context);
                    if (response.ResponseHeader.RequestHandle != pending.WireHandle)
                    {
                        throw new ServiceResultException(
                            StatusCodes.BadDecodingError, "The decoded response handle is inconsistent.");
                    }
                }
                catch (Exception exception) when (
                    exception is ServiceResultException or FormatException or InvalidOperationException or
                        System.Text.Json.JsonException)
                {
                    if (Remove(pending))
                    {
                        pending.Completion.TrySetException(exception is ServiceResultException
                            ? exception
                            : new ServiceResultException(
                                StatusCodes.BadDecodingError, "The response could not be decoded.", exception));
                    }
                    return;
                }
                response.ResponseHeader.RequestHandle = pending.CallerHandle;
                if (!Remove(pending) || !pending.Completion.TrySetResult(response))
                {
                    (response as IPooledEncodeable)?.Reuse();
                }
            }

            private async Task ReceiveResponsesAsync()
            {
                Exception failure = new ServiceResultException(StatusCodes.BadConnectionClosed);
                try
                {
                    await Opened.Task.WaitAsync(ShutdownToken).ConfigureAwait(false);
                    int maxSize = Quotas.MaxMessageSize > 0 ? Quotas.MaxMessageSize : int.MaxValue;
                    while (!ShutdownToken.IsCancellationRequested)
                    {
                        byte[] bytes = await ReceiveMessageAsync(Socket, maxSize, ShutdownToken).ConfigureAwait(false);
                        ProcessResponse(bytes);
                    }
                }
                catch (OperationCanceledException) when (ShutdownToken.IsCancellationRequested)
                {
                }
                catch (Exception exception) when (
                    exception is ServiceResultException or WebSocketException or IOException or FormatException or
                        ObjectDisposedException or InvalidOperationException or System.Text.Json.JsonException)
                {
                    failure = exception is ServiceResultException
                        ? exception
                        : new ServiceResultException(
                            StatusCodes.BadConnectionClosed, "The WebSocket receive failed.", exception);
                    m_logger.WssConnectionClosed(exception);
                }
                finally
                {
                    Stop(failure);
                    await m_operationsDrained.Task.ConfigureAwait(false);
                    DisposeResources();
                }
            }

            private void DisposeResources()
            {
                if (Interlocked.Exchange(ref m_disposed, 1) != 0)
                {
                    return;
                }
                if (Socket.Options.ClientCertificates != null)
                {
                    foreach (X509Certificate certificate in Socket.Options.ClientCertificates)
                    {
                        certificate.Dispose();
                    }
                }
                Socket.Dispose();
                m_sendLock.Dispose();
                m_shutdown.Dispose();
            }

            private const uint kUnknownCancelTargetHandle = 1;
            private readonly Lock m_lock = new();
            private readonly SemaphoreSlim m_sendLock = new(1, 1);
            private readonly Dictionary<uint, PendingRequest> m_pending = [];
            private readonly Dictionary<uint, PendingRequest> m_callers = [];
            private readonly CancellationTokenSource m_shutdown = new();

            private readonly TaskCompletionSource<bool> m_operationsDrained =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly ILogger m_logger;
            private uint m_lastRequestHandle = kUnknownCancelTargetHandle;
            private int m_operationCount;
            private bool m_stopped;
            private bool m_stopCompleted;
            private bool m_started;
            private int m_disposed;
        }

        private static async Task<byte[]> ReceiveMessageAsync(
            WebSocket ws,
            int maxMessageSize,
            CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            byte[] receiveBuffer = new byte[8192];
            while (true)
            {
                WebSocketReceiveResult result = await ws
                    .ReceiveAsync(new ArraySegment<byte>(receiveBuffer), ct)
                    .ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadConnectionClosed,
                        "WebSocket closed by server while awaiting response.");
                }
                buffer.Write(receiveBuffer, 0, result.Count);
                if (buffer.Length > maxMessageSize)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "Response exceeded MaxMessageSize {0}.",
                        maxMessageSize);
                }
                if (result.EndOfMessage)
                {
                    return buffer.ToArray();
                }
                // Zero-progress continuation-frame guard. A peer that
                // streams empty continuation frames without ever
                // terminating the message would spin this loop (CPU DoS).
                // Mirrors the WebSocketByteTransport guard for opcua+uacp.
                if (result.Count == 0)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "WebSocket continuation frame made no progress.");
                }
            }
        }

#if NET7_0_OR_GREATER
        private bool ValidateServerCertificate(
            object sender,
            X509Certificate? certificate,
            X509Chain? chain,
            SslPolicyErrors sslPolicyErrors,
            ICertificateValidatorEx? validator)
        {
            try
            {
                if ((sslPolicyErrors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadCertificateHostNameInvalid,
                        "The TLS certificate host name does not match the endpoint.");
                }
                using CertificateCollection validationCollection = CertificateValidationHelpers
                    .BuildValidationCertificateCollection(certificate, chain);
                if (validator != null)
                {
                    // CA2025: task awaited via GetAwaiter().GetResult(); the disposable's
                    // using scope extends past the await. Mirrors HttpsTransportChannel.
#pragma warning disable CA2025
                    CertificateValidationResult validationResult = validator
                        .ValidateAsync(validationCollection, ct: default)
                        .GetAwaiter()
                        .GetResult();
#pragma warning restore CA2025
                    if (!validationResult.IsValid)
                    {
                        // Log a stable, non-tainted message and return false
                        // directly. Do NOT propagate validationResult.StatusCode
                        // into a thrown exception that the outer catch will
                        // log — CodeQL (CS347 "Clear text storage of sensitive
                        // information") tracks the StatusCode field as
                        // certificate-derived data and would flag the log
                        // entry. Mirrors WebApiTransportChannel.
                        m_logger.ChannelTypeOPCUACertificateValidatorRejected(nameof(WebApiWssTransportChannel));
                        return false;
                    }
                    return true;
                }

                if (sslPolicyErrors != SslPolicyErrors.None)
                {
                    // No OPC UA certificate validator configured: do not
                    // blindly accept the server certificate. Fall back to
                    // the default TLS chain/hostname result (MITM guard).
                    m_logger.ChannelTypeNoCertificateValidatorConfiguredTLS(
                        nameof(WebApiWssTransportChannel),
                        sslPolicyErrors);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                m_logger.ChannelTypeFailedValidateServerCertificate(
                    ex,
                    nameof(WebApiWssTransportChannel));
                return false;
            }
        }

#endif

        /// <summary>
        /// WSS-bearer requires TLS so the token cannot be observed by
        /// network intermediaries. The sub-protocol still appears in
        /// the server's access log on the wss path; that's why short
        /// token TTLs (&lt;= 60s) and log redaction are still recommended.
        /// </summary>
        /// <param name="url"></param>
        /// <returns></returns>
        private static bool IsSecureScheme(Uri? url)
        {
            if (url == null)
            {
                return false;
            }
            return string.Equals(url.Scheme, Utils.UriSchemeWss, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(url.Scheme, Utils.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        private static Uri NormalizeUrl(Uri url)
        {
            // The synthetic registry-key scheme "opc.wss+openapi" must
            // become an addressable "wss://..." URL before being passed
            // to ClientWebSocket.
            if (string.Equals(url.Scheme, Utils.UriSchemeOpcWssOpenApi, StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(url) { Scheme = Utils.UriSchemeWss };
                return builder.Uri;
            }
            if (string.Equals(url.Scheme, Utils.UriSchemeOpcWss, StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(url) { Scheme = Utils.UriSchemeWss };
                return builder.Uri;
            }
            return url;
        }

        private void ThrowIfDisposed()
        {
            if (m_disposed)
            {
                throw new ObjectDisposedException(nameof(WebApiWssTransportChannel));
            }
        }

        /// <summary>
        /// Identifies protocol errors even when .NET Framework only reports the offer in the message.
        /// </summary>
        internal static bool IsSubProtocolError(WebSocketException error, string? bearerProtocol)
        {
            if (error.WebSocketErrorCode == WebSocketError.UnsupportedProtocol)
            {
                return true;
            }
            if (!string.IsNullOrEmpty(bearerProtocol))
            {
                for (Exception? current = error; current != null; current = current.InnerException)
                {
                    if (current.Message.IndexOf(bearerProtocol, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private async ValueTask<IServiceResponse> SendRequestCoreAsync(
            IServiceRequest request,
            IResponseContextFactory? responseContextFactory,
            CancellationToken ct)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            ThrowIfDisposed();
            Connection connection;
            lock (m_connectionLock)
            {
                connection = m_connection ?? throw BadNotConnected();
            }
            ChannelQuotas quotas = connection.Quotas;
            IServiceRequest wireRequest = CoreUtils.Clone(request) ??
                throw new ServiceResultException(
                    StatusCodes.BadEncodingError, "The service request could not be cloned.");
            PendingRequest pending = connection.Register(wireRequest, responseContextFactory);
            try
            {
                byte[] requestBytes = EncodeServiceRequest(wireRequest, quotas.MessageContext);

                using CancellationTokenSource timeout = m_timeProvider.CreateCancellationTokenSource(
                    OperationTimeout > 0 ? TimeSpan.FromMilliseconds(OperationTimeout) : Timeout.InfiniteTimeSpan);
                using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                CancellationToken requestToken = requestCancellation.Token;
                using CancellationTokenRegistration registration = requestToken.Register(
                    () => pending.Completion.TrySetCanceled(requestToken));
                try
                {
                    await connection.SendAsync(requestBytes, responseContextFactory, requestToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
                {
                    pending.Completion.TrySetCanceled(requestToken);
                }
                catch (ServiceResultException ex) when (ex.StatusCode == StatusCodes.BadInvalidState)
                {
                    throw;
                }
                catch (Exception exception) when (
                    exception is ServiceResultException or WebSocketException or IOException or
                        ObjectDisposedException or OperationCanceledException)
                {
                    connection.Stop(new ServiceResultException(
                        StatusCodes.BadConnectionClosed, "The WebSocket send failed.", exception));
                }
                try
                {
                    return await pending.Completion.Task.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (
                    timeout.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadRequestTimeout,
                        "WSS OpenAPI request timed out after {0} ms.",
                        OperationTimeout);
                }
            }
            finally
            {
                connection.Remove(pending);
            }
        }

        private static ServiceResultException SubProtocolNegotiationFailed() =>
            ServiceResultException.Create(
                StatusCodes.BadNotConnected,
                "WSS OpenAPI subprotocol negotiation failed. The server must select an offered subprotocol.");

        private static ServiceResultException BadNotConnected()
        {
            return ServiceResultException.Create(
                StatusCodes.BadNotConnected,
                "The WSS Web API channel is not open.");
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="WebApiWssTransportChannel"/>.
    /// </summary>
    internal static partial class WebApiWssTransportChannelLog
    {
        [LoggerMessage(EventId = ClientEventIds.WebApiWssTransportChannel + 0, Level = LogLevel.Warning,
            Message = "WSS opcua+openapi+<accesstoken>: bearer token rides in the WebSocket sub-protocol name" +
                " (browser-compatible). Prefer short-lived tokens (<= 60s) and redact the" +
                " Sec-WebSocket-Protocol header from proxy / WAF logs.")]
        public static partial void WSSOpcuaOpenapiAccesstokenBearerToken(this ILogger logger);

        [LoggerMessage(EventId = ClientEventIds.WebApiWssTransportChannel + 1, Level = LogLevel.Debug,
            Message = "The WSS OpenAPI connection closed.")]
        public static partial void WssConnectionClosed(this ILogger logger, Exception exception);
    }
}
