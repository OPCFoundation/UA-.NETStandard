// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Creates a transport channel with the OPC UA TLS tunnel as transport,
    /// UA-SC security and UA Binary encoding (OPC 10000-6, OPC UA TLS Tunnel).
    /// </summary>
    /// <remarks>
    /// The channel is a <see cref="TcpTransportChannel"/> whose UA-CP messages
    /// travel through a TLS 1.3 connection. The <c>SecurityPolicyUri</c>, the
    /// <c>SecurityMode</c> and every other parameter of the SecureChannel mean
    /// what they mean for <c>opc.tcp</c>; the <c>TransportProfileUri</c> of the
    /// endpoint selects the <see cref="TlsTunnelProfile"/> the TLS connection
    /// has to comply with.
    /// </remarks>
    public class TlsTransportChannel : UaSCUaBinaryTransportChannel
    {
        /// <summary>
        /// Creates a TLS tunnel transport channel.
        /// </summary>
        /// <param name="telemetry">Telemetry context to use.</param>
        public TlsTransportChannel(ITelemetryContext telemetry)
            : this(telemetry, DefaultBufferManagerFactory.Instance)
        {
        }

        /// <summary>
        /// Creates a TLS tunnel transport channel with a buffer-manager factory.
        /// </summary>
        /// <param name="telemetry">Telemetry context to use.</param>
        /// <param name="bufferManagerFactory">Factory used to create channel buffer managers.</param>
        public TlsTransportChannel(
            ITelemetryContext telemetry,
            IBufferManagerFactory bufferManagerFactory)
            : this(telemetry, bufferManagerFactory, profile: null)
        {
        }

        /// <summary>
        /// Creates a TLS tunnel transport channel that holds its TLS
        /// connections to <paramref name="profile"/>.
        /// </summary>
        /// <param name="telemetry">Telemetry context to use.</param>
        /// <param name="bufferManagerFactory">Factory used to create channel buffer managers.</param>
        /// <param name="profile">The profile the TLS connections have to comply
        /// with, or <c>null</c> to take the one the <c>TransportProfileUri</c>
        /// of the endpoint selects.</param>
        public TlsTransportChannel(
            ITelemetryContext telemetry,
            IBufferManagerFactory bufferManagerFactory,
            TlsTunnelProfile? profile)
            : this(
                new TlsByteTransportFactory(telemetry, profile),
                telemetry,
                bufferManagerFactory)
        {
        }

        private TlsTransportChannel(
            TlsByteTransportFactory factory,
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
        protected override void OnSettingsSaved(
            TransportChannelSettings settings,
            ChannelQuotas quotas)
        {
            // The TLS connection is authenticated against the trust list of the
            // application and, when the server asks for it, with the client
            // certificate of the channel.
            m_factory.SelectProfile(settings?.Description?.TransportProfileUri);
            m_factory.CertificateValidator = quotas?.CertificateValidator;
            m_factory.ClientTlsCertificate = settings?.ClientCertificate;
        }

        private readonly TlsByteTransportFactory m_factory;
    }

    /// <summary>
    /// <see cref="ITransportChannelFactory"/> for the <c>opc.tls://</c> URL
    /// scheme of the OPC UA TLS tunnel.
    /// </summary>
    public class TlsTransportChannelFactory : ITransportChannelFactory
    {
        /// <summary>
        /// Creates a factory using the default buffer-manager factory.
        /// </summary>
        public TlsTransportChannelFactory()
            : this(DefaultBufferManagerFactory.Instance)
        {
        }

        /// <summary>
        /// Creates a factory using the specified buffer-manager factory.
        /// </summary>
        /// <param name="bufferManagerFactory">Factory used to create channel buffer managers.</param>
        public TlsTransportChannelFactory(IBufferManagerFactory bufferManagerFactory)
            : this(bufferManagerFactory, profile: null)
        {
        }

        /// <summary>
        /// Creates a factory whose channels hold their TLS connections to
        /// <paramref name="profile"/>.
        /// </summary>
        /// <param name="bufferManagerFactory">Factory used to create channel buffer managers.</param>
        /// <param name="profile">The profile the TLS connections have to comply
        /// with, or <c>null</c> to take the one the <c>TransportProfileUri</c>
        /// of the endpoint selects.</param>
        public TlsTransportChannelFactory(
            IBufferManagerFactory bufferManagerFactory,
            TlsTunnelProfile? profile)
        {
            m_bufferManagerFactory = bufferManagerFactory ??
                throw new ArgumentNullException(nameof(bufferManagerFactory));
            m_profile = profile;
        }

        /// <inheritdoc/>
        public string UriScheme => Utils.UriSchemeOpcTls;

        /// <inheritdoc/>
        public ITransportChannel Create(ITelemetryContext telemetry)
        {
            return new TlsTransportChannel(telemetry, m_bufferManagerFactory, m_profile);
        }

        private readonly IBufferManagerFactory m_bufferManagerFactory;
        private readonly TlsTunnelProfile? m_profile;
    }
}
#endif
