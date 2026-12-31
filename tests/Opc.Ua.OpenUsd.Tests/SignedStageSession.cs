// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using ClientSession = Opc.Ua.Client.ISession;

namespace Opc.Ua.OpenUsd.Tests
{
    /// <summary>
    /// Runs the staged owner and the stack's signed binary channels without a network listener.
    /// Only connection establishment is substituted; requests go to the server endpoint.
    /// </summary>
    internal sealed class SignedStageSession : TcpServiceHost, IAsyncDisposable
    {
        public SignedStageSession(StagedOpenUsdHost owner)
        {
            var bindings = new DefaultTransportBindingRegistry();
            bindings.RegisterListenerFactory(this);
            m_server = new ServerFixture<StandardServer>(telemetry =>
            {
                var server = new StandardServer(telemetry);
                server.AddNodeManager(owner);
                return server;
            })
            {
                TransportBindingRegistry = bindings,
                ReuseCachedCertificates = true,
                AutoAccept = false,
                SecurityNone = false
            };
            m_owner = owner;
        }

        public override string UriScheme => Utils.UriSchemeOpcTcp;

        public override ITransportListener Create(ITelemetryContext telemetry)
        {
            var listener = new Mock<ITransportListener>();
            listener.SetupGet(l => l.UriScheme).Returns(UriScheme);
            listener.SetupGet(l => l.ListenerId).Returns(m_listenerId);
            listener.Setup(l => l.OpenAsync(It.IsAny<Uri>(), It.IsAny<TransportListenerSettings>(),
                It.IsAny<ITransportListenerCallback>(), It.IsAny<CancellationToken>()))
                .Callback<Uri, TransportListenerSettings, ITransportListenerCallback, CancellationToken>(
                    (_, settings, callback, _) =>
                    {
                        m_settings = settings;
                        m_callback = callback;
                    });
            return listener.Object;
        }

        public async Task<ClientSession> ConnectAsync()
        {
            await m_owner.InitializeAsync().ConfigureAwait(false);
            // The mock listener only advertises this endpoint; no socket or free-port probe.
            await m_server.StartAsync(m_directory.FullName, 4840).ConfigureAwait(false);
            m_client.UseSubscriptionEngineFactory(ClassicSubscriptionEngineFactory.Instance);
            await m_client.LoadClientConfigurationAsync(m_directory.FullName).ConfigureAwait(false);
            const string policy = SecurityPolicies.Basic256Sha256;
            using Certificate server = (await m_server.Config.SecurityConfiguration.FindApplicationCertificateAsync(
                policy, false, m_telemetry).ConfigureAwait(false))!;
            using Certificate client = (await m_client.Config.SecurityConfiguration.FindApplicationCertificateAsync(
                policy, false, m_telemetry).ConfigureAwait(false))!;
            string serverPin = server.Thumbprint;
            string clientPin = client.Thumbprint;
            m_server.Config.CertificateManager!.AcceptError = (cert, error) =>
                error.StatusCode == StatusCodes.BadCertificateUntrusted && cert.Thumbprint == clientPin;
            m_client.Config.SecurityConfiguration.AutoAcceptUntrustedCertificates = false;
            m_client.Config.CertificateManager!.AcceptError = (cert, error) =>
                error.StatusCode == StatusCodes.BadCertificateUntrusted && cert.Thumbprint == serverPin;

            EndpointDescription endpoint = m_settings.Descriptions!.Single(e =>
                e.SecurityPolicyUri == policy && e.SecurityMode == MessageSecurityMode.SignAndEncrypt);
            var url = new Uri(endpoint.EndpointUrl!);
            var context = new ServiceMessageContext(m_telemetry, m_settings.Factory!)
            {
                NamespaceUris = m_settings.NamespaceUris!,
                ServerUris = new StringTable()
            };
            var quotas = new ChannelQuotas(context)
            {
                CertificateValidator = m_settings.CertificateValidator,
                SecurityPolicyRegistry = m_settings.SecurityPolicyRegistry,
                SessionBindingProvider = m_settings.SessionBindingProvider,
                MaxBufferSize = m_settings.Configuration!.MaxBufferSize
            };
            var buffers = new BufferManager("Stage", quotas.MaxBufferSize, m_telemetry);
            (InProcessTransport local, InProcessTransport remote) =
                InProcessTransport.CreatePair(buffers, quotas.MaxBufferSize, m_telemetry);
            m_channel = new TcpServerChannel(m_listenerId, Mock.Of<ITcpChannelListener>(l => l.EndpointUrl == url),
                buffers, quotas, m_settings.ServerCertificates!, m_settings.Descriptions!, m_telemetry);
            byte[] serverCertificate = server.RawData;
            byte[] clientCertificate = client.RawData;
            m_channel.SetRequestReceivedCallback((channel, id, request) =>
            {
                var secure = new SecureChannelContext(channel.GlobalChannelId, channel.EndpointDescription,
                    RequestEncoding.Binary, clientCertificate, serverCertificate);
                _ = RespondAsync(secure, id, request);
            });
            m_channel.Attach(1, remote);
            ITransportWaitingConnection connection = Mock.Of<ITransportWaitingConnection>(c =>
                c.EndpointUrl == url && c.ServerUri == endpoint.Server!.ApplicationUri && c.Handle == local);
            ClientSession session = await m_client.SessionFactory.CreateAsync(m_client.Config, connection,
                new ConfiguredEndpoint(null!, endpoint), false, false, "Stage", m_client.SessionTimeout,
                null, default, CancellationToken.None).ConfigureAwait(false);
            Assert.That(session.TransportChannel.EndpointDescription.SecurityMode,
                Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
            Assert.That(session.TransportChannel.ServerChannelCertificate, Is.EqualTo(serverCertificate));
            Assert.That(session.TransportChannel.ClientChannelCertificate, Is.EqualTo(clientCertificate));
            return session;
        }

        private async Task RespondAsync(SecureChannelContext context, uint id, IServiceRequest request)
        {
            IServiceResponse response;
            try
            {
                response = await m_callback.ProcessRequestAsync(context, request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                response = EndpointBase.CreateFault(m_telemetry.CreateLogger<SignedStageSession>(), request, ex);
            }
            if (!await m_channel!.SendResponseAsync(id, response).ConfigureAwait(false))
            {
                (response as IPooledEncodeable)?.Reuse();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await m_client.DisposeAsync().ConfigureAwait(false);
            m_channel?.Dispose();
            await m_server.StopAsync().ConfigureAwait(false);
            m_directory.Delete(recursive: true);
        }

        private readonly StagedOpenUsdHost m_owner;
        private readonly ServerFixture<StandardServer> m_server;
        private readonly ITelemetryContext m_telemetry = NUnitTelemetryContext.Create();
        private readonly ClientFixture m_client = new(NUnitTelemetryContext.Create());
        private readonly string m_listenerId = Guid.NewGuid().ToString("N");

        private readonly DirectoryInfo m_directory = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "usd-pki-" + Guid.NewGuid().ToString("N")));

        private TransportListenerSettings m_settings = null!;
        private ITransportListenerCallback m_callback = null!;
        private TcpServerChannel? m_channel;
    }
}
