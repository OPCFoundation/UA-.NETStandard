// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Factory for the client side of <see cref="TlsByteTransport"/>; used by
    /// <see cref="TlsTransportChannel"/>.
    /// </summary>
    internal sealed class TlsByteTransportFactory : IUaSCByteTransportFactory
    {
        public TlsByteTransportFactory(ITelemetryContext telemetry, TlsTunnelProfile? profile)
        {
            m_telemetry = telemetry;
            m_configuredProfile = profile;
            Profile = profile ?? TlsTunnelProfile.Default;
        }

        /// <inheritdoc/>
        public string Implementation => TlsByteTransport.ImplementationName;

        /// <summary>
        /// The profile every handshake of the transports is checked against.
        /// </summary>
        internal TlsTunnelProfile Profile { get; private set; }

        /// <summary>
        /// Validates the TLS certificate of the server. When <c>null</c> the
        /// trust decision of the platform is used.
        /// </summary>
        internal ICertificateValidatorEx? CertificateValidator { get; set; }

        /// <summary>
        /// The certificate offered to a server that asks for one.
        /// </summary>
        internal Certificate? ClientTlsCertificate { get; set; }

        /// <summary>
        /// Selects the profile for the <c>TransportProfileUri</c> of the
        /// endpoint the channel connects to. An endpoint that names no profile
        /// is held to the configured one.
        /// </summary>
        /// <exception cref="ServiceResultException">The endpoint names a
        /// profile this factory has no algorithm list for.</exception>
        internal void SelectProfile(string? transportProfileUri)
        {
            if (m_configuredProfile != null)
            {
                if (!string.IsNullOrEmpty(transportProfileUri) &&
                    !string.Equals(
                        transportProfileUri,
                        m_configuredProfile.TransportProfileUri,
                        StringComparison.Ordinal))
                {
                    throw UnknownProfile(transportProfileUri);
                }
                return;
            }
            if (string.IsNullOrEmpty(transportProfileUri))
            {
                Profile = TlsTunnelProfile.Default;
                return;
            }
            Profile = TlsTunnelProfile.Find(transportProfileUri) ?? throw UnknownProfile(transportProfileUri);
        }

        /// <inheritdoc/>
        public IUaSCByteTransport Create(
            BufferManager bufferManager,
            int receiveBufferSize,
            ITelemetryContext telemetry)
        {
            return new TlsByteTransport(
                bufferManager,
                receiveBufferSize,
                telemetry ?? m_telemetry,
                Profile,
                CertificateValidator,
                ClientTlsCertificate);
        }

        private static ServiceResultException UnknownProfile(string? transportProfileUri)
        {
            return ServiceResultException.Create(
                StatusCodes.BadProtocolVersionUnsupported,
                "The transport profile {0} is not a known OPC UA TLS tunnel profile.",
                transportProfileUri ?? string.Empty);
        }

        private readonly ITelemetryContext m_telemetry;
        private readonly TlsTunnelProfile? m_configuredProfile;
    }

    /// <summary>
    /// <see cref="IUaSCByteTransport"/> of the OPC UA TLS tunnel (OPC 10000-6,
    /// OPC UA TLS Tunnel): the UA-CP messages of an <c>opc.tcp</c> connection
    /// exchanged over a TLS connection instead of the bare socket.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The transport requires TLS 1.3 and checks what each handshake
    /// negotiated against a <see cref="TlsTunnelProfile"/>. The TLS
    /// implementation of the platform chooses the algorithms, usually from
    /// machine wide configuration, so a handshake can succeed with an
    /// algorithm the profile does not permit; the transport then closes the
    /// connection and fails with
    /// <see cref="StatusCodes.BadSecurityPolicyRejected"/> before a UA-CP
    /// message is sent or accepted.
    /// </para>
    /// <para>
    /// On the server side the handshake runs with the first receive, inside
    /// the handshake deadline and the admission limits the listener already
    /// applies to the UA-CP Hello.
    /// </para>
    /// </remarks>
    internal sealed class TlsByteTransport :
        IUaSCByteTransport,
        IUaSCByteTransportLimits,
        IUaSCChunkCoalescing,
        IDisposable
    {
        /// <summary>
        /// The <see cref="IUaSCByteTransport.Implementation"/> of the transport.
        /// </summary>
        internal const string ImplementationName = "UA-TLS";

        /// <summary>
        /// Creates an unconnected client transport.
        /// </summary>
        public TlsByteTransport(
            BufferManager bufferManager,
            int receiveBufferSize,
            ITelemetryContext telemetry,
            TlsTunnelProfile profile,
            ICertificateValidatorEx? certificateValidator,
            Certificate? clientCertificate)
        {
            m_bufferManager = bufferManager ?? throw new ArgumentNullException(nameof(bufferManager));
            m_receiveBufferSize = receiveBufferSize;
            m_logger = telemetry.CreateLogger<TlsByteTransport>();
            m_profile = profile ?? throw new ArgumentNullException(nameof(profile));
            m_certificateValidator = certificateValidator;
            m_clientCertificate = clientCertificate;
        }

        /// <summary>
        /// Wraps an accepted socket. The TLS handshake runs with the first
        /// receive.
        /// </summary>
        public TlsByteTransport(
            Socket socket,
            BufferManager bufferManager,
            int receiveBufferSize,
            ITelemetryContext telemetry,
            TlsTunnelProfile profile,
            TlsTunnelServerCredentials credentials)
        {
            m_socket = socket ?? throw new ArgumentNullException(nameof(socket));
            m_bufferManager = bufferManager ?? throw new ArgumentNullException(nameof(bufferManager));
            m_receiveBufferSize = receiveBufferSize;
            m_logger = telemetry.CreateLogger<TlsByteTransport>();
            m_profile = profile ?? throw new ArgumentNullException(nameof(profile));
            m_serverCredentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
            m_certificateValidator = credentials.CertificateValidator;
        }

        /// <inheritdoc/>
        public string Implementation => ImplementationName;

        /// <inheritdoc/>
        public TransportChannelFeatures Features => TransportChannelFeatures.Reconnect;

        /// <summary>
        /// What the TLS handshake negotiated, or <c>null</c> before it completed.
        /// </summary>
        public TlsHandshakeInfo? Handshake { get; private set; }

        /// <summary>
        /// The certificate the TLS peer presented, DER encoded, or <c>null</c>
        /// when it presented none or the handshake has not completed.
        /// </summary>
        public byte[]? PeerTlsCertificate { get; private set; }

        /// <inheritdoc/>
        public EndPoint? LocalEndpoint
        {
            get
            {
                try
                {
                    return m_socket?.LocalEndPoint;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
            }
        }

        /// <inheritdoc/>
        public EndPoint? RemoteEndpoint
        {
            get
            {
                try
                {
                    return m_socket?.RemoteEndPoint;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
            }
        }

        /// <inheritdoc/>
        public async ValueTask ConnectAsync(Uri url, CancellationToken ct)
        {
            if (url == null)
            {
                throw new ArgumentNullException(nameof(url));
            }
            if (m_serverCredentials != null)
            {
                throw new NotSupportedException(
                    "The transport was created from an accepted socket and cannot connect outbound.");
            }
            if (m_socket != null)
            {
                throw new InvalidOperationException("The transport is already connected.");
            }

            int port = url.Port;
            if (port is <= 0 or > ushort.MaxValue)
            {
                port = Utils.UaTcpDefaultPort;
            }

#pragma warning disable CA2000 // disposed in the finally below, directly or by the stream that owns it.
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
                LingerState = new LingerOption(true, 5)
            };
#pragma warning restore CA2000
            X509Certificate2? clientCertificate = null;
            SslStream? ssl = null;
            try
            {
                await socket.ConnectAsync(new DnsEndPoint(url.IdnHost, port), ct).ConfigureAwait(false);
                lock (m_lock)
                {
                    if (m_closed)
                    {
                        throw ClosedWhileConnecting();
                    }
                    // Close() ends the handshake by disposing the socket.
                    m_socket = socket;
                }

                clientCertificate = await TlsTunnelCredentials.PrepareClientCertificateAsync(
                    m_clientCertificate,
                    m_profile,
                    m_logger).ConfigureAwait(false);
                var options = new SslClientAuthenticationOptions
                {
                    TargetHost = url.IdnHost,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    AllowRenegotiation = false,
                    AllowTlsResume = false,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    RemoteCertificateValidationCallback = ValidateServerCertificate
                };
                if (clientCertificate != null)
                {
                    options.ClientCertificates = [clientCertificate];
                }
                TlsTunnelCredentials.RestrictCipherSuites(options, m_profile);

                ssl = CreateStream(socket, isServer: false);
                await AuthenticateAsync(
                    ssl,
                    static (stream, state, token) => stream.AuthenticateAsClientAsync(
                        (SslClientAuthenticationOptions)state,
                        token),
                    options,
                    isServer: false,
                    ct).ConfigureAwait(false);

                lock (m_lock)
                {
                    if (m_closed)
                    {
                        throw ClosedWhileConnecting();
                    }
                    m_localCertificate = clientCertificate;
                    clientCertificate = null;
                    m_stream = ssl;
                    ssl = null;
                    socket = null;
                }
            }
            catch (Exception ex)
            {
                m_logger.TlsConnectFailed(ex, url.IdnHost, port);
                throw;
            }
            finally
            {
                // the stream owns the socket once it exists.
                if (ssl != null)
                {
                    await ssl.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    socket?.Dispose();
                }
                clientCertificate?.Dispose();
            }
        }

        /// <inheritdoc/>
        public async ValueTask SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
        {
            SslStream stream = await GetStreamAsync().ConfigureAwait(false);
            using CancellationTokenSource? linkedCts = ct.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, m_closeCancellation.Token)
                : null;
            CancellationToken token = linkedCts?.Token ?? m_closeCancellation.Token;
            try
            {
                using (await m_sendLock.EnterAsync(token).ConfigureAwait(false))
                {
                    await stream.WriteAsync(chunk, token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (IsClosedFailure(ex, ct))
            {
                throw ClosedWhileSending(ex);
            }
        }

        /// <inheritdoc/>
        public async ValueTask SendChunkAsync(BufferCollection buffers, CancellationToken ct)
        {
            if (buffers == null)
            {
                throw new ArgumentNullException(nameof(buffers));
            }
            SslStream stream = await GetStreamAsync().ConfigureAwait(false);
            using CancellationTokenSource? linkedCts = ct.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, m_closeCancellation.Token)
                : null;
            CancellationToken token = linkedCts?.Token ?? m_closeCancellation.Token;
            try
            {
                using (await m_sendLock.EnterAsync(token).ConfigureAwait(false))
                {
                    // SslStream has no gather write; each segment becomes one or
                    // more TLS records and the lock keeps the chunks in order.
                    for (int ii = 0; ii < buffers.Count; ii++)
                    {
                        ArraySegment<byte> buffer = buffers[ii];
                        if (buffer.Array == null || buffer.Count == 0)
                        {
                            continue;
                        }
                        await stream.WriteAsync(
                            new ReadOnlyMemory<byte>(buffer.Array, buffer.Offset, buffer.Count),
                            token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (IsClosedFailure(ex, ct))
            {
                throw ClosedWhileSending(ex);
            }
        }

        /// <inheritdoc/>
        public async ValueTask<ArraySegment<byte>> ReceiveChunkAsync(CancellationToken ct)
        {
            SslStream stream = await GetStreamAsync().ConfigureAwait(false);
            int receiveBufferSize = Volatile.Read(ref m_receiveBufferSize);
            if (Interlocked.Exchange(ref m_receiving, 1) != 0)
            {
                throw new InvalidOperationException("A receive is already in progress.");
            }

            try
            {
                if (m_receiveBroken)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadTcpInternalError,
                        "An earlier receive was interrupted inside a chunk; the stream cannot be read further.");
                }

                // The header is kept across calls: a receive cancelled while the
                // peer is idle, or part way through the header, resumes here.
                while (m_headerCount < TcpMessageLimits.MessageTypeAndSize)
                {
                    int read = await stream
                        .ReadAsync(
                            m_header.AsMemory(m_headerCount, TcpMessageLimits.MessageTypeAndSize - m_headerCount),
                            ct)
                        .ConfigureAwait(false);
                    if (read <= 0)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadConnectionClosed,
                            "Remote side closed the connection.");
                    }
                    m_headerCount += read;
                }

                uint messageType = BitConverter.ToUInt32(m_header, 0);
                if (!TcpMessageType.IsValid(messageType))
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadTcpMessageTypeInvalid,
                        "Message type 0x{0:X8} is invalid.",
                        messageType);
                }

                int messageSize = BitConverter.ToInt32(m_header, 4);
                if (messageSize <= TcpMessageLimits.MessageTypeAndSize ||
                    messageSize > receiveBufferSize)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadTcpMessageTooLarge,
                        "Message size {0} bytes is invalid (buffer size {1}).",
                        messageSize,
                        receiveBufferSize);
                }

                // rented for this chunk only once its header is valid.
                byte[] buffer = m_bufferManager.TakeBuffer(
                    messageSize,
                    nameof(ReceiveChunkAsync),
                    ct);
                try
                {
                    Buffer.BlockCopy(m_header, 0, buffer, 0, TcpMessageLimits.MessageTypeAndSize);
                    m_headerCount = 0;
                    int offset = TcpMessageLimits.MessageTypeAndSize;
                    try
                    {
                        while (offset < messageSize)
                        {
                            int read = await stream
                                .ReadAsync(buffer.AsMemory(offset, messageSize - offset), ct)
                                .ConfigureAwait(false);
                            if (read <= 0)
                            {
                                throw ServiceResultException.Create(
                                    StatusCodes.BadConnectionClosed,
                                    "Remote side closed the connection.");
                            }
                            offset += read;
                        }
                    }
                    catch
                    {
                        // Part of the chunk was consumed and goes back with the
                        // buffer: the next bytes are not a chunk header.
                        m_receiveBroken = true;
                        throw;
                    }

                    var segment = new ArraySegment<byte>(buffer, 0, messageSize);
                    buffer = null!; // ownership transferred to caller
                    return segment;
                }
                finally
                {
                    if (buffer != null)
                    {
                        m_bufferManager.ReturnBuffer(buffer, nameof(ReceiveChunkAsync));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConnectionClosed,
                    ex,
                    "The TLS connection was closed.");
            }
            finally
            {
                Volatile.Write(ref m_receiving, 0);
            }
        }

        /// <summary>
        /// A TLS connection carries chunks back to back.
        /// </summary>
        bool IUaSCChunkCoalescing.CanCoalesceChunks => true;

        /// <inheritdoc/>
        void IUaSCByteTransportLimits.SetReceiveBufferSize(int receiveBufferSize)
        {
            if (receiveBufferSize <= TcpMessageLimits.MessageTypeAndSize)
            {
                throw new ArgumentOutOfRangeException(nameof(receiveBufferSize));
            }
            Volatile.Write(ref m_receiveBufferSize, receiveBufferSize);
        }

        /// <inheritdoc/>
        public void Close()
        {
            SslStream? stream;
            Socket? socket;
            X509Certificate2? localCertificate;
            lock (m_lock)
            {
                if (m_closed)
                {
                    return;
                }
                m_closed = true;
                stream = m_stream;
                m_stream = null;
                socket = m_socket;
                localCertificate = m_localCertificate;
                m_localCertificate = null;
            }
            try
            {
                m_closeCancellation.Cancel();
            }
            catch (AggregateException ex)
            {
                m_logger.TlsCloseFailed(ex);
            }
            try
            {
                // Disposing the socket ends a handshake or a read in progress; the
                // stream is disposed without the close_notify exchange, which
                // could block on a peer that no longer reads.
                socket?.Dispose();
                stream?.Dispose();
            }
            catch (Exception ex)
            {
                m_logger.TlsCloseFailed(ex);
            }
            finally
            {
                localCertificate?.Dispose();
            }
        }

        /// <summary>
        /// Releases the connection. Equivalent to <see cref="Close"/>.
        /// </summary>
        public void Dispose()
        {
            Close();
        }

        /// <summary>
        /// Returns the authenticated stream, running the server side
        /// handshake first when it has not run yet.
        /// </summary>
        private ValueTask<SslStream> GetStreamAsync()
        {
            SslStream? stream = m_stream;
            if (stream != null)
            {
                return new ValueTask<SslStream>(stream);
            }
            Task<SslStream> handshake;
            lock (m_lock)
            {
                if (m_closed || m_serverCredentials == null || m_socket == null)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadConnectionClosed,
                        "The TLS transport is not connected.");
                }
                handshake = m_serverHandshake ??= AuthenticateAsServerAsync(m_socket, m_serverCredentials);
            }
            return new ValueTask<SslStream>(handshake);
        }

        private async Task<SslStream> AuthenticateAsServerAsync(
            Socket socket,
            TlsTunnelServerCredentials credentials)
        {
            // leave the caller's lock before any work.
            await Task.Yield();
            SslStream? ssl = CreateStream(socket, isServer: true);
            try
            {
                SslServerAuthenticationOptions options = await credentials
                    .CreateOptionsAsync(ValidateClientCertificate)
                    .ConfigureAwait(false);
                await AuthenticateAsync(
                    ssl,
                    static (stream, state, token) => stream.AuthenticateAsServerAsync(
                        (SslServerAuthenticationOptions)state,
                        token),
                    options,
                    isServer: true,
                    CancellationToken.None).ConfigureAwait(false);
                lock (m_lock)
                {
                    if (m_closed)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadConnectionClosed,
                            "The TLS transport was closed during the handshake.");
                    }
                    m_stream = ssl;
                    SslStream result = ssl;
                    ssl = null;
                    return result;
                }
            }
            catch (Exception ex)
            {
                m_logger.TlsAcceptFailed(ex, RemoteEndpoint);
                throw;
            }
            finally
            {
                if (ssl != null)
                {
                    await ssl.DisposeAsync().ConfigureAwait(false);
                    Close();
                }
            }
        }

        /// <summary>
        /// Runs a handshake and checks its outcome against the profile.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async Task AuthenticateAsync(
            SslStream ssl,
            Func<SslStream, object, CancellationToken, Task> authenticate,
            object options,
            bool isServer,
            CancellationToken ct)
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, m_closeCancellation.Token);
            try
            {
                await authenticate(ssl, options, linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (
                ex is AuthenticationException or IOException or ObjectDisposedException or
                    OperationCanceledException or SocketException or
                    System.ComponentModel.Win32Exception or NotSupportedException)
            {
                ServiceResult? validationError = m_validationError;
                ServiceResultException failure;
                if (validationError != null)
                {
                    failure = new ServiceResultException(validationError);
                }
                else if (ex is AuthenticationException or System.ComponentModel.Win32Exception or
                    NotSupportedException)
                {
                    failure = ServiceResultException.Create(
                        StatusCodes.BadSecurityChecksFailed,
                        ex,
                        "The TLS handshake failed: {0}",
                        ex.InnerException?.Message ?? ex.Message);
                }
                else
                {
                    failure = ServiceResultException.Create(
                        StatusCodes.BadConnectionClosed,
                        ex,
                        "The connection was closed during the TLS handshake.");
                }
                TraceVerified(ssl, isServer, failure);
                throw failure;
            }

            // The platform negotiated; the profile decides whether to go on.
            TlsHandshakeInfo handshake = m_observer.IsComplete ? m_observer.Handshake : default;
            string? violation = null;
            if (ssl.SslProtocol != SslProtocols.Tls13)
            {
                violation = Utils.Format(
                    "TLS 1.3 or later is required but the handshake negotiated {0}.",
                    ssl.SslProtocol);
            }
            else if (!m_observer.IsComplete)
            {
                violation = "The algorithms of the TLS handshake could not be determined.";
            }
            else if (handshake.CipherSuite != ssl.NegotiatedCipherSuite)
            {
                violation = "The observed TLS handshake does not match the established connection.";
            }
            violation ??= m_profile.GetViolation(handshake, ssl.LocalCertificate, ssl.RemoteCertificate);
            if (violation != null)
            {
                m_logger.TlsHandshakeNotCompliant(m_profile.TransportProfileUri, violation);
                ServiceResultException rejected = ServiceResultException.Create(
                    StatusCodes.BadSecurityPolicyRejected,
                    "The TLS connection does not comply with the transport profile {0}: {1}",
                    m_profile.TransportProfileUri,
                    violation);
                TraceVerified(ssl, isServer, rejected);
                throw rejected;
            }

            Handshake = handshake;
            PeerTlsCertificate = ssl.RemoteCertificate?.GetRawCertData();
            TraceVerified(ssl, isServer, null);
            if (m_logger.IsEnabled(LogLevel.Debug))
            {
                m_logger.TlsHandshakeCompleted(handshake.ToString());
            }
        }

        /// <summary>
        /// Hands the outcome of the check of the TLS connection to the
        /// interoperability trace.
        /// </summary>
        [System.Diagnostics.Conditional(CryptoTrace.Symbol)]
        private void TraceVerified(SslStream ssl, bool isServer, Exception? error)
        {
#if OPCUA_CRYPTOTRACE
            X509Certificate? local = null;
            X509Certificate? remote = null;
            bool authenticated = false;
            // the trace must never be the reason a connection fails; a stream
            // whose handshake failed throws when asked for its certificates.
            try
            {
                authenticated = ssl.IsAuthenticated;
                if (authenticated)
                {
                    local = ssl.LocalCertificate;
                    remote = ssl.RemoteCertificate;
                }
            }
            catch (Exception ex) when (
                ex is AuthenticationException or InvalidOperationException or ObjectDisposedException or
                    IOException)
            {
                authenticated = false;
            }
            CryptoTrace.TlsTunnelVerified(
                isServer,
                authenticated,
                RemoteEndpoint?.ToString(),
                m_profile.TransportProfileUri,
                m_observer.IsComplete ? m_observer.Handshake.ToString() : null,
                local,
                remote,
                error);
#endif
        }

        private SslStream CreateStream(Socket socket, bool isServer)
        {
            var network = new NetworkStream(socket, ownsSocket: true);
            try
            {
                return new SslStream(
                    new TlsObservedStream(network, m_observer, isServer),
                    leaveInnerStreamOpen: false);
            }
            catch
            {
                network.Dispose();
                throw;
            }
        }

        private bool ValidateServerCertificate(
            object sender,
            X509Certificate? certificate,
            X509Chain? chain,
            SslPolicyErrors errors)
        {
            if (certificate == null)
            {
                m_validationError = new ServiceResult(
                    StatusCodes.BadCertificateInvalid,
                    new LocalizedText("The TLS server presented no certificate."));
                return false;
            }
            if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
            {
                m_validationError = new ServiceResult(
                    StatusCodes.BadCertificateHostNameInvalid,
                    new LocalizedText("The TLS certificate host name does not match the endpoint."));
                return false;
            }
            if (m_certificateValidator == null)
            {
                // no OPC UA trust list: the platform decides.
                if (errors != SslPolicyErrors.None)
                {
                    m_validationError = new ServiceResult(
                        StatusCodes.BadCertificateUntrusted,
                        new LocalizedText("The TLS server certificate is not trusted by the platform."));
                    return false;
                }
                return true;
            }
            return ValidateWithApplicationTrust(m_certificateValidator, certificate, chain);
        }

        private bool ValidateClientCertificate(
            object sender,
            X509Certificate? certificate,
            X509Chain? chain,
            SslPolicyErrors errors)
        {
            if (certificate == null)
            {
                // the client certificate is requested, not required.
                return true;
            }
            if (m_certificateValidator == null)
            {
                m_validationError = new ServiceResult(
                    StatusCodes.BadCertificateUntrusted,
                    new LocalizedText("No certificate validator is available for TLS client certificates."));
                return false;
            }
            return ValidateWithApplicationTrust(m_certificateValidator, certificate, chain);
        }

        private bool ValidateWithApplicationTrust(
            ICertificateValidatorEx validator,
            X509Certificate certificate,
            X509Chain? chain)
        {
            try
            {
                using CertificateCollection validation = CertificateValidationHelpers
                    .BuildValidationCertificateCollection(certificate, chain);
                // The TLS callback is synchronous; there is no asynchronous
                // way to take part in the handshake.
#pragma warning disable CA2025
                CertificateValidationResult result = validator
                    .ValidateAsync(validation, ct: default)
                    .GetAwaiter()
                    .GetResult();
#pragma warning restore CA2025
                if (!result.IsValid)
                {
                    m_validationError = new ServiceResult(
                        result.StatusCode,
                        new LocalizedText("The TLS peer certificate was rejected."));
                    m_logger.TlsPeerCertificateRejected(result.StatusCode);
                }
                return result.IsValid;
            }
            catch (Exception ex)
            {
                m_validationError = ServiceResult.Create(
                    ex,
                    StatusCodes.BadCertificateInvalid,
                    "The TLS peer certificate could not be validated.");
                m_logger.TlsPeerCertificateValidationFailed(ex);
                return false;
            }
        }

        private static bool IsClosedFailure(Exception exception, CancellationToken ct)
        {
            return exception is IOException or ObjectDisposedException ||
                (exception is OperationCanceledException && !ct.IsCancellationRequested);
        }

        private static ServiceResultException ClosedWhileSending(Exception exception)
        {
            return ServiceResultException.Create(
                StatusCodes.BadConnectionClosed,
                exception,
                "The TLS connection was closed while sending.");
        }

        private static ServiceResultException ClosedWhileConnecting()
        {
            return ServiceResultException.Create(
                StatusCodes.BadConnectionClosed,
                "The TLS transport was closed while connecting.");
        }

        private readonly BufferManager m_bufferManager;
        private readonly ILogger m_logger;
        private readonly TlsTunnelProfile m_profile;
        private readonly ICertificateValidatorEx? m_certificateValidator;
        private readonly Certificate? m_clientCertificate;
        private readonly TlsTunnelServerCredentials? m_serverCredentials;
        private readonly TlsHandshakeObserver m_observer = new();
        private readonly Lock m_lock = new();
        private readonly byte[] m_header = new byte[TcpMessageLimits.MessageTypeAndSize];
        private int m_headerCount;
        private int m_receiveBufferSize;
        private int m_receiving;
        private bool m_receiveBroken;
        private bool m_closed;
        private volatile ServiceResult? m_validationError;
        private volatile SslStream? m_stream;
        private Task<SslStream>? m_serverHandshake;
        private X509Certificate2? m_localCertificate;

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Usage",
            "CA2213:Disposable fields should be disposed",
            Justification = "Close disposes the socket; the stream that owns it may not exist yet.")]
        private Socket? m_socket;

        /// <summary>
        /// Serialises the sends: an SslStream takes one write at a time.
        /// </summary>
        private readonly ChannelGate m_sendLock = new();

        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Usage",
            "CA2213:Disposable fields should be disposed",
            Justification = "The lifetime token remains available to concurrent send setup while close cancellation unwinds those sends.")]
        private readonly CancellationTokenSource m_closeCancellation = new();
    }

    /// <summary>
    /// Source-generated log messages for the TLS tunnel transport.
    /// </summary>
    internal static partial class TlsTunnelLog
    {
        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 0, Level = LogLevel.Debug,
            Message = "Failed to connect the TLS tunnel to {IdnHost}:{Port}.")]
        public static partial void TlsConnectFailed(
            this ILogger logger,
            Exception? exception,
            [NetworkAddress] string? idnHost,
            [NetworkAddress] int port);

#pragma warning disable LOGGEN036 // EndPoint: the runtime types (IPEndPoint, DnsEndPoint) override ToString()
        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 1, Level = LogLevel.Debug,
            Message = "The TLS handshake with {RemoteEndpoint} failed.")]
        public static partial void TlsAcceptFailed(
            this ILogger logger,
            Exception? exception,
            [NetworkAddress] EndPoint? remoteEndpoint);
#pragma warning restore LOGGEN036

        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 2, Level = LogLevel.Warning,
            Message = "Closing a TLS connection that does not comply with the transport profile " +
                "{TransportProfileUri}: {Violation}")]
        public static partial void TlsHandshakeNotCompliant(
            this ILogger logger,
            string transportProfileUri,
            string violation);

        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 3, Level = LogLevel.Debug,
            Message = "TLS tunnel established: {Handshake}.")]
        public static partial void TlsHandshakeCompleted(this ILogger logger, string handshake);

        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 4, Level = LogLevel.Warning,
            Message = "The TLS peer certificate was rejected with {StatusCode}.")]
        public static partial void TlsPeerCertificateRejected(this ILogger logger, StatusCode statusCode);

        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 5, Level = LogLevel.Error,
            Message = "Failed to validate the TLS peer certificate.")]
        public static partial void TlsPeerCertificateValidationFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 6, Level = LogLevel.Debug,
            Message = "Unexpected error closing the TLS connection.")]
        public static partial void TlsCloseFailed(this ILogger logger, Exception exception);

        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 7, Level = LogLevel.Information,
            Message = "The platform TLS implementation cannot authenticate with the certificate {Subject} " +
                "(public key algorithm {KeyAlgorithm}); it is not used for the TLS tunnel: {Reason}")]
        public static partial void TlsCertificateNotUsable(
            this ILogger logger,
            string subject,
            string keyAlgorithm,
            string reason);

        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 8, Level = LogLevel.Information,
            Message = "The TLS tunnel listener at {EndpointUrl} uses the certificate {Subject} " +
                "(public key algorithm {KeyAlgorithm}).")]
        public static partial void TlsListenerCertificateSelected(
            this ILogger logger,
            [NetworkAddress] Uri endpointUrl,
            string subject,
            string keyAlgorithm);

        [LoggerMessage(EventId = CoreEventIds.TlsTunnel + 9, Level = LogLevel.Error,
            Message = "The TLS tunnel listener at {EndpointUrl} has no certificate that its transport " +
                "profile permits and the platform can use for TLS; it refuses every connection.")]
        public static partial void TlsListenerCertificateSelectionFailed(
            this ILogger logger,
            Exception? exception,
            [NetworkAddress] Uri endpointUrl);
    }
}
#endif
