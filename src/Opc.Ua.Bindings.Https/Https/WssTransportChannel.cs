// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Factory for <see cref="WebSocketClientByteTransport"/>; used by the
    /// client-side WSS transport channel.
    /// </summary>
    internal sealed class WebSocketClientByteTransportFactory : IUaSCByteTransportFactory
    {
        public WebSocketClientByteTransportFactory(ITelemetryContext telemetry)
        {
            m_telemetry = telemetry;
        }

        /// <inheritdoc/>
        public string Implementation => "UA-WSS";

        /// <summary>
        /// Optional OPC UA certificate validator invoked from the
        /// <c>RemoteCertificateValidationCallback</c> wired into every
        /// <see cref="System.Net.WebSockets.ClientWebSocket"/> the factory
        /// produces; set by <see cref="WssTransportChannel"/> after channel
        /// settings are bound.
        /// </summary>
        internal ICertificateValidatorEx? CertificateValidator { get; set; }

        /// <summary>
        /// Optional client TLS certificate added to
        /// <c>ClientWebSocketOptions.ClientCertificates</c> for servers
        /// that require mutual TLS authentication; set by
        /// <see cref="WssTransportChannel"/> after channel settings are bound.
        /// </summary>
        internal Security.Certificates.Certificate? ClientTlsCertificate { get; set; }

        /// <inheritdoc/>
        public IUaSCByteTransport Create(
            BufferManager bufferManager,
            int receiveBufferSize,
            ITelemetryContext telemetry)
        {
            return new WebSocketClientByteTransport(
                bufferManager,
                receiveBufferSize,
                telemetry ?? m_telemetry)
            {
                CertificateValidator = CertificateValidator,
                ClientTlsCertificate = ClientTlsCertificate
            };
        }

        private readonly ITelemetryContext m_telemetry;
    }

    /// <summary>
    /// Creates a transport channel with WebSocket Secure transport, UA-SC
    /// security and UA Binary encoding (the <c>opcua+uacp</c> WebSocket
    /// sub-protocol defined by OPC UA Part 6 §7.5.2).
    /// </summary>
    public class WssTransportChannel : UaSCUaBinaryTransportChannel, IServerAuthentication
    {
        /// <summary>
        /// Create a new WSS transport channel.
        /// </summary>
        public WssTransportChannel(ITelemetryContext telemetry)
            : this(telemetry, DefaultBufferManagerFactory.Instance)
        {
        }

        /// <summary>
        /// Creates a WSS channel with the specified buffer-manager factory.
        /// </summary>
        /// <param name="telemetry">Telemetry context to use.</param>
        /// <param name="bufferManagerFactory">Factory used to create channel buffer managers.</param>
        public WssTransportChannel(
            ITelemetryContext telemetry,
            IBufferManagerFactory bufferManagerFactory)
            : this(
                new WebSocketClientByteTransportFactory(telemetry),
                telemetry,
                bufferManagerFactory)
        {
        }

        private WssTransportChannel(
            WebSocketClientByteTransportFactory factory,
            ITelemetryContext telemetry,
            IBufferManagerFactory bufferManagerFactory)
            : base(
                factory,
                telemetry,
                timeProvider: null,
                bufferManagerFactory: bufferManagerFactory)
        {
            m_factory = factory;
        }

        /// <inheritdoc/>
#if NET5_0_OR_GREATER
        bool IServerAuthentication.AuthenticatesServer => true;
#else
        // TLS cannot ask the certificate validator, but the secure conversation does
        bool IServerAuthentication.AuthenticatesServer =>
            EndpointDescription.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
            !string.IsNullOrEmpty(EndpointDescription.SecurityPolicyUri) &&
            EndpointDescription.SecurityPolicyUri != SecurityPolicies.None;
#endif

        /// <inheritdoc/>
        protected override void OnSettingsSaved(
            TransportChannelSettings settings,
            ChannelQuotas quotas)
        {
            // Push the OPC UA certificate validator + (optional) client TLS
            // certificate down to the factory so every ClientWebSocket
            // produced for this channel uses them at the TLS layer.
            m_factory.CertificateValidator = quotas?.CertificateValidator;
            m_factory.ClientTlsCertificate = settings?.ClientCertificate;
        }

        private readonly WebSocketClientByteTransportFactory m_factory;
    }

    /// <summary>
    /// <see cref="ITransportChannelFactory"/> for the standard <c>wss://</c>
    /// URL scheme.
    /// </summary>
    public class WssTransportChannelFactory : ITransportChannelFactory
    {
        /// <summary>
        /// Creates a factory using the default buffer-manager factory.
        /// </summary>
        public WssTransportChannelFactory()
            : this(DefaultBufferManagerFactory.Instance)
        {
        }

        /// <summary>
        /// Creates a factory using the specified buffer-manager factory.
        /// </summary>
        /// <param name="bufferManagerFactory">Factory used to create channel buffer managers.</param>
        public WssTransportChannelFactory(IBufferManagerFactory bufferManagerFactory)
        {
            m_bufferManagerFactory = bufferManagerFactory ??
                throw new System.ArgumentNullException(nameof(bufferManagerFactory));
        }

        /// <inheritdoc/>
        public string UriScheme => Utils.UriSchemeWss;

        /// <inheritdoc/>
        public ITransportChannel Create(ITelemetryContext telemetry)
        {
            return new WssTransportChannel(telemetry, m_bufferManagerFactory);
        }

        private readonly IBufferManagerFactory m_bufferManagerFactory;
    }

    /// <summary>
    /// <see cref="ITransportChannelFactory"/> for the OPC UA <c>opc.wss://</c>
    /// URL scheme alias.
    /// </summary>
    public class OpcWssTransportChannelFactory : ITransportChannelFactory
    {
        /// <summary>
        /// Creates a factory using the default buffer-manager factory.
        /// </summary>
        public OpcWssTransportChannelFactory()
            : this(DefaultBufferManagerFactory.Instance)
        {
        }

        /// <summary>
        /// Creates a factory using the specified buffer-manager factory.
        /// </summary>
        /// <param name="bufferManagerFactory">Factory used to create channel buffer managers.</param>
        public OpcWssTransportChannelFactory(IBufferManagerFactory bufferManagerFactory)
        {
            m_bufferManagerFactory = bufferManagerFactory ??
                throw new System.ArgumentNullException(nameof(bufferManagerFactory));
        }

        /// <inheritdoc/>
        public string UriScheme => Utils.UriSchemeOpcWss;

        /// <inheritdoc/>
        public ITransportChannel Create(ITelemetryContext telemetry)
        {
            return new WssTransportChannel(telemetry, m_bufferManagerFactory);
        }

        private readonly IBufferManagerFactory m_bufferManagerFactory;
    }
}
