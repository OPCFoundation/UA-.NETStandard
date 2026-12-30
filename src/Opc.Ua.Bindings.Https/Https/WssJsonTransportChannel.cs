// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Client-side transport channel for the WSS <c>opcua+uajson</c>
    /// sub-protocol (OPC UA Part 6 §7.5.2). Requests share a WebSocket so
    /// that session establishment and subsequent services use the same
    /// server-side channel identity.
    /// </summary>
    /// <remarks>
    /// The JSON sub-protocol does not use UA Secure Conversation, so this
    /// channel always operates with <see cref="MessageSecurityMode.None"/>
    /// and relies on TLS at the WebSocket layer for transport security.
    /// </remarks>
    public sealed class WssJsonTransportChannel :
        ITransportChannel, ISecureChannel, IResponsePolicyChannel, IServerAuthentication
    {
        /// <summary>
        /// Pseudo-scheme used internally by <see cref="ClientChannelManager"/>
        /// to route the <c>UaWssJsonTransport</c> profile to this channel.
        /// Never appears in user-facing URLs.
        /// </summary>
        internal const string PseudoScheme = TransportProfileIdentity.UriSchemeOpcWssJson;

        /// <summary>
        /// Create a new WSS JSON transport channel.
        /// </summary>
        public WssJsonTransportChannel(ITelemetryContext telemetry)
            : this(telemetry, static () => new ClientWebSocket())
        {
        }

        /// <summary>
        /// Create a channel over the sockets of <paramref name="createSocket"/>.
        /// A socket that is not a <see cref="ClientWebSocket"/> must already be
        /// open; lets tests control when an operation ends.
        /// </summary>
        internal WssJsonTransportChannel(ITelemetryContext telemetry, Func<WebSocket> createSocket)
        {
            m_createSocket = createSocket;
            m_telemetry = telemetry;
            m_logger = telemetry.CreateLogger<WssJsonTransportChannel>();
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (m_socketLock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                m_url = null;
                m_socket?.Dispose();
                m_socket = null;
                m_tlsClientCertificate?.Dispose();
                m_tlsClientCertificate = null;
                m_settings?.ServerCertificate?.Dispose();
                m_settings?.ClientCertificate?.Dispose();
                m_settings?.ClientCertificateChain?.Dispose();
                if (m_gateUsers == 0)
                {
                    m_requestGate.Dispose();
                }
            }
        }

        /// <inheritdoc/>
        public string UriScheme => PseudoScheme;

        /// <inheritdoc/>
        public TransportChannelFeatures SupportedFeatures => TransportChannelFeatures.None;

        /// <inheritdoc/>
        public EndpointDescription EndpointDescription
            => m_settings?.Description ?? throw BadNotConnected();

        /// <inheritdoc/>
        public EndpointConfiguration EndpointConfiguration
            => m_settings?.Configuration ?? throw BadNotConnected();

        /// <inheritdoc/>
        public IServiceMessageContext MessageContext
            => m_messageContext ?? throw BadNotConnected();

        /// <inheritdoc/>
        public ChannelToken CurrentToken => new();

        /// <inheritdoc/>
#if NET5_0_OR_GREATER
        bool IServerAuthentication.AuthenticatesServer => true;
#else
        bool IServerAuthentication.AuthenticatesServer => false; // see ConfigureClientTls
#endif

        /// <inheritdoc/>
        public byte[] ChannelThumbprint => [];

        /// <inheritdoc/>
        public byte[] ClientChannelCertificate => [];

        /// <inheritdoc/>
        public byte[] ServerChannelCertificate => [];

        /// <inheritdoc/>
        public event ChannelTokenActivatedEventHandler OnTokenActivated
        {
            add { }
            remove { }
        }

        /// <inheritdoc/>
        public int OperationTimeout { get; set; }

        /// <inheritdoc/>
        public ValueTask OpenAsync(
            Uri url,
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            _ = url ?? throw new ArgumentNullException(nameof(url));
            _ = settings ?? throw new ArgumentNullException(nameof(settings));
            lock (m_socketLock)
            {
                if (m_disposed)
                {
                    throw BadNotConnected();
                }
                if (m_settings != null)
                {
                    throw new InvalidOperationException("The WSS+JSON channel has already been opened.");
                }
                SaveSettings(url, settings);
            }
            return default;
        }

        /// <inheritdoc/>
        public ValueTask OpenAsync(
            ITransportWaitingConnection connection,
            TransportChannelSettings settings,
            CancellationToken ct)
        {
            return OpenAsync(
                (connection ?? throw new ArgumentNullException(nameof(connection))).EndpointUrl,
                settings,
                ct);
        }

        /// <inheritdoc/>
        public async ValueTask CloseAsync(CancellationToken ct = default)
        {
            if (!TryBeginGateOperation())
            {
                return;
            }
            // If an exchange is in flight, disposing the socket interrupts it.
            // Only send a Close frame when no request is using the socket.
            bool idle = false;
            WebSocket? ws = null;
            X509Certificate2? clientCertificate = null;
            try
            {
                idle = await m_requestGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false);
                (ws, clientCertificate) = DetachSocket();
                if (idle && ws?.State == WebSocketState.Open)
                {
                    await CloseNormalAsync(ws, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                ws?.Dispose();
                clientCertificate?.Dispose();
                if (idle)
                {
                    m_requestGate.Release();
                }
                CompleteGateOperation();
            }
        }

        /// <inheritdoc/>
        public ValueTask ReconnectAsync(
            ITransportWaitingConnection? connection = null,
            CancellationToken ct = default)
        {
            // This channel does not support in-place reconnect.
            return default;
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
        /// Receives one WebSocket message. The size is checked against
        /// <paramref name="maxMessageSize"/> (zero means unlimited) while the
        /// frames arrive, so a peer that never ends its message cannot grow
        /// the buffer beyond the limit before the decoder rejects it.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal static async Task<byte[]> ReceiveMessageAsync(
            WebSocket ws,
            int maxMessageSize,
            CancellationToken ct)
        {
            using var memory = new MemoryStream();
            byte[] receiveBuffer = new byte[8192];
            while (true)
            {
                WebSocketReceiveResult result = await ws
                    .ReceiveAsync(
                        new ArraySegment<byte>(receiveBuffer),
                        ct)
                    .ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadConnectionClosed,
                        "Server closed the WebSocket before sending a response.");
                }
                if (maxMessageSize > 0 && memory.Length + result.Count > maxMessageSize)
                {
                    // OPC 10000-6 §7.5.2: close with status 1009 (MessageTooBig).
                    // Only the Close frame is sent, briefly bounded, and the socket
                    // is then aborted instead of waiting for a handshake the peer
                    // may never answer.
                    await CloseMessageTooBigAsync(ws).ConfigureAwait(false);
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "MaxMessageSize {0} < {1}",
                        maxMessageSize,
                        memory.Length + result.Count);
                }
                if (result.Count > 0)
                {
                    memory.Write(receiveBuffer, 0, result.Count);
                }
                if (result.EndOfMessage)
                {
                    return memory.ToArray();
                }
            }
        }

        /// <summary>
        /// Tracks both gate holders and waiters before they can race with disposal.
        /// </summary>
        private bool TryBeginGateOperation()
        {
            lock (m_socketLock)
            {
                if (m_disposed)
                {
                    return false;
                }
                m_gateUsers++;
                return true;
            }
        }

        /// <summary>
        /// Disposes the gate after shutdown once every holder and waiter has left it.
        /// </summary>
        private void CompleteGateOperation()
        {
            lock (m_socketLock)
            {
                m_gateUsers--;
                if (m_disposed && m_gateUsers == 0)
                {
                    m_requestGate.Dispose();
                }
            }
        }

        private void ReleaseSocket()
        {
            (WebSocket? ws, X509Certificate2? clientCertificate) = DetachSocket();
            ws?.Dispose();
            clientCertificate?.Dispose();
        }

        private (WebSocket?, X509Certificate2?) DetachSocket()
        {
            lock (m_socketLock)
            {
                m_url = null;
                var connection = (m_socket, m_tlsClientCertificate);
                m_socket = null;
                m_tlsClientCertificate = null;
                return connection;
            }
        }

        private void SaveSettings(Uri url, TransportChannelSettings settings)
        {
            m_settings = settings;
            OperationTimeout = settings.Configuration!.OperationTimeout;
            m_messageContext = new ServiceMessageContext(m_telemetry, settings.Factory!)
            {
                MaxArrayLength = settings.Configuration.MaxArrayLength,
                MaxByteStringLength = settings.Configuration.MaxByteStringLength,
                MaxMessageSize = settings.Configuration.MaxMessageSize,
                MaxStringLength = settings.Configuration.MaxStringLength,
                MaxEncodingNestingLevels = settings.Configuration.MaxEncodingNestingLevels,
                MaxDecoderRecoveries = settings.Configuration.MaxDecoderRecoveries,
                NamespaceUris = settings.NamespaceUris!,
                ServerUris = settings.ServerUris ?? new StringTable()
            };
            m_url = NormalizeUrl(url);
        }

        private async ValueTask<IServiceResponse> SendRequestCoreAsync(
            IServiceRequest request,
            IResponseContextFactory? responseContextFactory,
            CancellationToken ct)
        {
            _ = request ?? throw new ArgumentNullException(nameof(request));
            ServiceMessageContext messageContext = m_messageContext ?? throw BadNotConnected();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (OperationTimeout > 0)
            {
                cts.CancelAfter(OperationTimeout);
            }

            bool entered = false;
            WebSocket? ws = null;
            bool completed = false;
            if (!TryBeginGateOperation())
            {
                throw BadNotConnected();
            }
            try
            {
                await m_requestGate.WaitAsync(cts.Token).ConfigureAwait(false);
                entered = true;
                responseContextFactory?.ValidateDispatch();

                lock (m_socketLock)
                {
                    // A request that is not encoded is known not to be sent, so that a
                    // channel manager can send it over a new connection.
                    if (m_url == null)
                    {
                        throw BadNotConnected();
                    }
                }

                byte[] payload;
                using (var memory = new MemoryStream())
                {
                    using (var encoder = new JsonEncoder(
                        memory,
                        messageContext,
                        JsonEncoderOptions.Compact))
                    {
                        encoder.EncodeMessage(request, request.TypeId);
                    }
                    payload = memory.ToArray();
                }

                cts.Token.ThrowIfCancellationRequested();
                Uri wsUrl;
                lock (m_socketLock)
                {
                    if (m_url == null)
                    {
                        throw BadNotConnected();
                    }
                    wsUrl = m_url;
                    if (m_socket == null)
                    {
                        ws = m_socket = m_createSocket();
                        if (ws is ClientWebSocket newSocket)
                        {
                            newSocket.Options.AddSubProtocol(Profiles.OpcUaWsSubProtocolUaJson);
                            m_tlsClientCertificate = ConfigureClientTls(newSocket);
                        }
                    }
                    else
                    {
                        ws = m_socket;
                    }
                }
                if (ws is ClientWebSocket { State: WebSocketState.None } client)
                {
#if NET
                    if (m_settings?.CertificateValidator != null)
                    {
                        await OfflineTls.ConnectAsync(client, wsUrl, cts.Token).ConfigureAwait(false);
                    }
                    else
#endif
                    {
                        await client.ConnectAsync(wsUrl, cts.Token).ConfigureAwait(false);
                    }
                    if (!string.Equals(
                            ws.SubProtocol,
                            Profiles.OpcUaWsSubProtocolUaJson,
                            StringComparison.Ordinal))
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadNotConnected,
                            "Server did not select the opcua+uajson WebSocket sub-protocol (got '{0}').",
                            ws.SubProtocol ?? "<none>");
                    }
                }

                // No request is in flight if the generation retired while the socket connected.
                completed = true;
                responseContextFactory?.ValidateDispatch();
                completed = false;
#if NET5_0_OR_GREATER
                await ws.SendAsync(
                    new ReadOnlyMemory<byte>(payload, 0, payload.Length),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    cts.Token).ConfigureAwait(false);
#else
                await ws.SendAsync(
                    new ArraySegment<byte>(payload, 0, payload.Length),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    cts.Token).ConfigureAwait(false);
#endif

                byte[] responseBytes = await ReceiveMessageAsync(
                    ws,
                    messageContext.MaxMessageSize,
                    cts.Token).ConfigureAwait(false);

                IServiceResponse response = ServiceResponseDecoder.FromJson(
                    responseBytes,
                    responseContextFactory?.Create(messageContext) ?? messageContext);
                completed = true;
                return response;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadRequestTimeout,
                    "WSS+JSON request timed out after {0} ms.",
                    OperationTimeout);
            }
            catch (Exception ex) when (
                cts.IsCancellationRequested &&
                ex is not (ServiceResultException or OperationCanceledException))
            {
                // Cancelling the token aborts the socket. An operation that starts after
                // that reports the aborted socket instead of the cancellation.
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(
                        "The WSS+JSON request was cancelled.",
                        ex,
                        ct);
                }
                throw ServiceResultException.Create(
                    StatusCodes.BadRequestTimeout,
                    ex,
                    "WSS+JSON request timed out after {0} ms.",
                    OperationTimeout);
            }
            catch (Exception ex) when (ex is not (ServiceResultException or OperationCanceledException))
            {
                m_logger.WssJsonRequestFailed(ex);
                throw ServiceResultException.Create(
                    ex is WebSocketException ? StatusCodes.BadConnectionClosed : StatusCodes.BadUnknownResponse,
                    ex,
                    "Error sending WSS+JSON request: {0}",
                    ex.Message);
            }
            finally
            {
                if (ws != null && !completed)
                {
                    // A late response cannot be allowed to satisfy a different
                    // request, and a new socket would have a different channel id.
                    lock (m_socketLock)
                    {
                        if (ReferenceEquals(ws, m_socket))
                        {
                            ReleaseSocket();
                        }
                    }
                }
                if (entered)
                {
                    m_requestGate.Release();
                }
                CompleteGateOperation();
            }
        }

        /// <summary>
        /// Sends a Close frame with status 1009 (MessageTooBig), waiting at most
        /// <see cref="kMessageTooBigCloseTimeout"/> milliseconds, then aborts
        /// the socket.
        /// </summary>
        private static async Task CloseMessageTooBigAsync(WebSocket ws)
        {
            try
            {
                using var cts = new CancellationTokenSource(kMessageTooBigCloseTimeout);
                await ws.CloseOutputAsync(
                    WebSocketCloseStatus.MessageTooBig,
                    "Response exceeds MaxMessageSize.",
                    cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort: the socket is aborted either way.
            }
            ws.Abort();
        }

        /// <summary>
        /// Sends a normal Close frame without waiting for the peer's Close, bounded by
        /// <see cref="kMessageTooBigCloseTimeout"/> and the caller's token,
        /// then aborts the socket.
        /// </summary>
        private static async Task CloseNormalAsync(WebSocket ws, CancellationToken ct)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(kMessageTooBigCloseTimeout);
                await ws.CloseOutputAsync(
                    WebSocketCloseStatus.NormalClosure,
                    string.Empty,
                    cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort: the socket is aborted either way.
            }
            ws.Abort();
        }

        private static Uri NormalizeUrl(Uri url)
        {
            if (string.Equals(url.Scheme, Utils.UriSchemeOpcWss, StringComparison.OrdinalIgnoreCase))
            {
                var builder = new UriBuilder(url) { Scheme = Utils.UriSchemeWss };
                if (url.IsDefaultPort)
                {
                    builder.Port = Utils.UaWebSocketsDefaultPort;
                }
                return builder.Uri;
            }
            return url;
        }

        /// <summary>
        /// Installs the TLS server validation callback and the optional TLS
        /// client certificate. Returns the caller-owned client certificate
        /// copy, which must stay alive until the WebSocket is disposed.
        /// </summary>
        private X509Certificate2? ConfigureClientTls(ClientWebSocket ws)
        {
#if NET5_0_OR_GREATER
            ICertificateValidatorEx? validator = m_settings?.CertificateValidator;
            if (validator != null)
            {
                ws.Options.RemoteCertificateValidationCallback =
                    (sender, cert, chain, errors) => ValidateRemoteCertificate(
                        validator,
                        cert as X509Certificate2,
                        chain,
                        errors);
            }

            Certificate? clientCert = m_settings?.ClientCertificate;
            if (clientCert != null)
            {
                X509Certificate2 x509 = clientCert.AsX509Certificate2();
                ws.Options.ClientCertificates ??=
                    [];
                ws.Options.ClientCertificates.Add(x509);
                return x509;
            }
#endif
            return null;
        }

#if NET5_0_OR_GREATER
        private bool ValidateRemoteCertificate(
            ICertificateValidatorEx validator,
            System.Security.Cryptography.X509Certificates.X509Certificate2? cert,
            System.Security.Cryptography.X509Certificates.X509Chain? chain,
            SslPolicyErrors sslPolicyErrors)
        {
            if (cert == null)
            {
                return false;
            }
            try
            {
                if ((sslPolicyErrors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadCertificateHostNameInvalid,
                        "The TLS certificate host name does not match the endpoint.");
                }
                using CertificateCollection validation = CertificateValidationHelpers
                    .BuildValidationCertificateCollection(cert, chain);
#pragma warning disable CA2025
                CertificateValidationResult result = validator
                    .ValidateAsync(validation, ct: default)
                    .GetAwaiter()
                    .GetResult();
#pragma warning restore CA2025
                return result.IsValid;
            }
            catch (Exception ex)
            {
                m_logger.WssJsonFailedToValidateServerTlsCertificate(ex);
                return false;
            }
        }

#endif

        private static ServiceResultException BadNotConnected()
        {
            return ServiceResultException.Create(
                StatusCodes.BadNotConnected,
                "{0} not open.",
                nameof(WssJsonTransportChannel));
        }

        private const int kMessageTooBigCloseTimeout = 1000;
        private readonly ITelemetryContext m_telemetry;
        private readonly ILogger m_logger;
        private readonly Func<WebSocket> m_createSocket;
        private readonly Lock m_socketLock = new();
        private readonly SemaphoreSlim m_requestGate = new(1, 1);
        /// <summary>Gate holders and waiters, protected by <see cref="m_socketLock"/>.</summary>
        private int m_gateUsers;
        private WebSocket? m_socket;
        private X509Certificate2? m_tlsClientCertificate;
        private bool m_disposed;
        private Uri? m_url;
        private TransportChannelSettings? m_settings;
        private ServiceMessageContext? m_messageContext;
    }

    /// <summary>
    /// <see cref="ITransportChannelFactory"/> for the WSS <c>opcua+uajson</c>
    /// sub-protocol. Dispatched by <see cref="ClientChannelManager"/> via
    /// the internal pseudo-scheme <see cref="WssJsonTransportChannel.PseudoScheme"/>
    /// when an endpoint advertises <see cref="Profiles.UaWssJsonTransport"/>.
    /// </summary>
    public sealed class WssJsonTransportChannelFactory : ITransportChannelFactory
    {
        /// <inheritdoc/>
        public string UriScheme => WssJsonTransportChannel.PseudoScheme;

        /// <inheritdoc/>
        public ITransportChannel Create(ITelemetryContext telemetry)
        {
            return new WssJsonTransportChannel(telemetry);
        }
    }

    /// <summary>
    /// Source-generated log messages for <see cref="WssJsonTransportChannel"/>.
    /// </summary>
    internal static partial class WssJsonTransportChannelLog
    {
        [LoggerMessage(EventId = BindingsHttpsEventIds.WssJsonTransportChannel + 0, Level = LogLevel.Error,
            Message = "WSS+JSON request failed.")]
        public static partial void WssJsonRequestFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = BindingsHttpsEventIds.WssJsonTransportChannel + 1, Level = LogLevel.Error,
            Message = "WssJsonTransportChannel: failed to validate server TLS certificate.")]
        public static partial void WssJsonFailedToValidateServerTlsCertificate(
            this ILogger logger,
            Exception exception);
    }
}
