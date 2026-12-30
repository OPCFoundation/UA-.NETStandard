// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Net.Sockets;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Creates <see cref="TlsTransportListener"/>s for the <c>opc.tls://</c>
    /// base addresses of a server (OPC 10000-6, OPC UA TLS Tunnel).
    /// </summary>
    public class TlsTransportListenerFactory : TcpServiceHost
    {
        /// <summary>
        /// Creates a listener factory using the default buffer-manager factory.
        /// </summary>
        public TlsTransportListenerFactory()
            : this(DefaultBufferManagerFactory.Instance)
        {
        }

        /// <summary>
        /// Creates a listener factory using the specified buffer-manager factory.
        /// </summary>
        /// <param name="bufferManagerFactory">Factory used to create listener buffer managers.</param>
        public TlsTransportListenerFactory(IBufferManagerFactory bufferManagerFactory)
            : this(bufferManagerFactory, TlsTunnelProfile.Default)
        {
        }

        /// <summary>
        /// Creates a listener factory whose listeners hold their TLS
        /// connections to <paramref name="profile"/>.
        /// </summary>
        /// <param name="bufferManagerFactory">Factory used to create listener buffer managers.</param>
        /// <param name="profile">The profile the endpoints advertise and the
        /// TLS connections have to comply with.</param>
        public TlsTransportListenerFactory(
            IBufferManagerFactory bufferManagerFactory,
            TlsTunnelProfile profile)
        {
            m_bufferManagerFactory = bufferManagerFactory ??
                throw new ArgumentNullException(nameof(bufferManagerFactory));
            m_profile = profile ?? throw new ArgumentNullException(nameof(profile));
        }

        /// <inheritdoc/>
        public override string UriScheme => Utils.UriSchemeOpcTls;

        /// <inheritdoc/>
        protected override string TransportProfileUri => m_profile.TransportProfileUri;

        /// <inheritdoc/>
        protected override string HostName => "/Tls";

        /// <inheritdoc/>
        public override ITransportListener Create(ITelemetryContext telemetry)
        {
            return new TlsTransportListener(
                telemetry,
                timeProvider: null,
                m_bufferManagerFactory,
                m_profile);
        }

        private readonly IBufferManagerFactory m_bufferManagerFactory;
        private readonly TlsTunnelProfile m_profile;
    }

    /// <summary>
    /// Manages the transport for a server reached through the OPC UA TLS
    /// tunnel: a <see cref="TcpTransportListener"/> whose accepted connections
    /// complete a TLS 1.3 handshake before the first UA-CP message.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything above the byte transport is the <c>opc.tcp</c> listener:
    /// the Hello and Acknowledge, the SecureChannel with its
    /// <c>SecurityPolicy</c> and <c>SecurityMode</c>, the connection admission
    /// and the handshake deadline, which also bounds the TLS handshake.
    /// </para>
    /// <para>
    /// A connection whose TLS handshake negotiated an algorithm the
    /// <see cref="TlsTunnelProfile"/> of the listener does not permit is
    /// closed. Reverse connections are not supported.
    /// </para>
    /// </remarks>
    public class TlsTransportListener : TcpTransportListener
    {
        /// <summary>
        /// Creates a listener for <see cref="TlsTunnelProfile.Default"/>.
        /// </summary>
        /// <param name="telemetry">Telemetry context to use.</param>
        public TlsTransportListener(ITelemetryContext telemetry)
            : this(telemetry, null, DefaultBufferManagerFactory.Instance, TlsTunnelProfile.Default)
        {
        }

        /// <summary>
        /// Creates a listener with explicit time and buffer-manager providers.
        /// </summary>
        /// <param name="telemetry">Telemetry context to use.</param>
        /// <param name="timeProvider">Time provider to use for timers and durations.</param>
        /// <param name="bufferManagerFactory">Factory used to create listener buffer managers.</param>
        /// <param name="profile">The profile the TLS connections have to comply with.</param>
        public TlsTransportListener(
            ITelemetryContext telemetry,
            TimeProvider? timeProvider,
            IBufferManagerFactory bufferManagerFactory,
            TlsTunnelProfile profile)
            : base(telemetry, timeProvider, bufferManagerFactory)
        {
            m_telemetry = telemetry;
            m_logger = telemetry.CreateLogger<TlsTransportListener>();
            Profile = profile ?? throw new ArgumentNullException(nameof(profile));
        }

        /// <inheritdoc/>
        public override string UriScheme => Utils.UriSchemeOpcTls;

        /// <summary>
        /// The profile the TLS connections of the listener have to comply with.
        /// </summary>
        public TlsTunnelProfile Profile { get; }

        /// <inheritdoc/>
        private protected override bool SupportsReverseConnect => false;

        /// <inheritdoc/>
        private protected override void OnOpening(TransportListenerSettings settings)
        {
            if (settings.ReverseConnectListener)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadNotSupported,
                    "The {0} listener does not support reverse connections.",
                    UriScheme);
            }
            if (settings.ServerCertificates == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The {0} listener requires the certificates of the server.",
                    UriScheme);
            }
            ReplaceCredentials(settings.CertificateValidator, settings.ServerCertificates);
        }

        /// <inheritdoc/>
        private protected override void OnCertificateUpdated(
            ICertificateValidatorEx validator,
            ICertificateRegistry serverCertificates)
        {
            ReplaceCredentials(validator, serverCertificates);
        }

        /// <inheritdoc/>
        private protected override IUaSCByteTransport? CreateAcceptedTransport(
            Socket socket,
            BufferManager bufferManager,
            int receiveBufferSize)
        {
            TlsTunnelServerCredentials credentials = Volatile.Read(ref m_credentials) ??
                throw ServiceResultException.Create(
                    StatusCodes.BadServerHalted,
                    "The {0} listener is closed.",
                    UriScheme);
            return new TlsByteTransport(
                socket,
                bufferManager,
                receiveBufferSize,
                m_telemetry,
                Profile,
                credentials);
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                Interlocked.Exchange(ref m_credentials, null)?.Dispose();
            }
        }

        private void ReplaceCredentials(
            ICertificateValidatorEx? validator,
            ICertificateRegistry serverCertificates)
        {
            var credentials = new TlsTunnelServerCredentials(
                serverCertificates,
                validator,
                Profile,
                EndpointUrl,
                m_logger);
            Interlocked.Exchange(ref m_credentials, credentials)?.Dispose();
        }

        private readonly ITelemetryContext m_telemetry;
        private readonly ILogger m_logger;
        private TlsTunnelServerCredentials? m_credentials;
    }
}
#endif
