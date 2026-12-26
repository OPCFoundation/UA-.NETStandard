// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.WebApi;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Bindings.Https.WebApi.Tests
{
    /// <summary>
    /// The TLS handshake does not open a connection to a URL named in the certificate
    /// of the peer when the OPC UA certificate validator decides about it.
    /// </summary>
    public sealed partial class RealHttpsListenerIntegrationTests
    {
        private static readonly TimeSpan s_quietPeriod = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(30);

        [Test]
        public async Task ListenerValidatesTlsClientCertificateOfflineAsync()
        {
            await using var urls = new LoopbackConnectionCounter();
            using Certificate certificate = CreateCertificateWithIssuerUrl(urls);
            var factory = new HttpsTransportListenerFactory();
            InMemoryCertificateRegistry registry = m_certificateRegistry!;
            (HttpsTransportListener listener, int port) = await OpenListenerOnFreePortAsync(
                () => (HttpsTransportListener)factory.Create(m_telemetry!),
                p => CreateListenerSettings(registry, p, mutualTls: true),
                m_callback!).ConfigureAwait(false);
            try
            {
                await WaitForListenerReadyAsync(port).ConfigureAwait(false);
                using var client = new TcpClient();
                using var deadline = new CancellationTokenSource(s_deadline);
                // closing the connection also unblocks the synchronous handshake
                using CancellationTokenRegistration close = deadline.Token.Register(client.Dispose);
                await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token).ConfigureAwait(false);
                using Stream tls = await Task.Run(
                    () => BouncyCastleTlsPeer.Connect(client.GetStream(), certificate)).ConfigureAwait(false);
                byte[] request = System.Text.Encoding.ASCII.GetBytes(
                    "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
                await tls.WriteAsync(request, deadline.Token).ConfigureAwait(false);
                Assert.That(
                    await tls.ReadAsync(new byte[1], deadline.Token).ConfigureAwait(false),
                    Is.EqualTo(1),
                    "The listener accepts the client certificate.");

                Assert.That(await urls.WaitForConnectionAsync(s_quietPeriod).ConfigureAwait(false), Is.False);
            }
            finally
            {
                await listener.CloseAsync().ConfigureAwait(false);
                await listener.DisposeAsync().ConfigureAwait(false);
            }
        }

        [TestCase("https-binary")]
        [TestCase("wss-binary")]
        [TestCase("wss-json")]
        [TestCase("webapi-https")]
        [TestCase("webapi-wss")]
        public async Task ChannelValidatesTlsServerCertificateOfflineAsync(string binding)
        {
            await using var urls = new LoopbackConnectionCounter();
            using Certificate certificate = CreateCertificateWithIssuerUrl(urls);
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            using var deadline = new CancellationTokenSource(s_deadline);
            Task<bool> handshake = HandshakeAsync(server, certificate, deadline.Token);

            bool webSocket = binding.Contains("wss", StringComparison.Ordinal);
            var uri = new Uri(
                (webSocket ? "wss" : "https") + "://localhost:" + ((IPEndPoint)server.LocalEndpoint).Port + "/");
            var messageContext = ServiceMessageContext.Create(m_telemetry!);
            var settings = new TransportChannelSettings
            {
                Description = new EndpointDescription
                {
                    EndpointUrl = uri.AbsoluteUri,
                    SecurityMode = MessageSecurityMode.None,
                    SecurityPolicyUri = SecurityPolicies.None
                },
                Configuration = EndpointConfiguration.Create(),
                CertificateValidator = new AcceptAllCertificateValidator(),
                Factory = messageContext.Factory,
                NamespaceUris = messageContext.NamespaceUris
            };
            using ITransportChannel channel = binding switch
            {
                "https-binary" => new HttpsTransportChannel(Utils.UriSchemeHttps, m_telemetry!),
                "wss-binary" => new WssTransportChannel(m_telemetry!),
                "wss-json" => new WssJsonTransportChannel(m_telemetry!),
                "webapi-https" => new WebApiTransportChannel(m_telemetry!),
                _ => new WebApiWssTransportChannel(m_telemetry!)
            };
            Task request = SendAsync();

            Assert.That(
                await handshake.WaitAsync(deadline.Token).ConfigureAwait(false),
                Is.True,
                "The channel accepts the server certificate.");
            Assert.That(await urls.WaitForConnectionAsync(s_quietPeriod).ConfigureAwait(false), Is.False);

            // The server never answers.
            await deadline.CancelAsync().ConfigureAwait(false);
            Assert.That(async () => await request.ConfigureAwait(false), Throws.Exception);

            async Task SendAsync()
            {
                await ((ISecureChannel)channel).OpenAsync(uri, settings, deadline.Token).ConfigureAwait(false);
                await channel.SendRequestAsync(new ReadRequest(), deadline.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Accepts one TLS connection and closes it after the first request byte.
        /// </summary>
        private static async Task<bool> HandshakeAsync(
            TcpListener server,
            Certificate certificate,
            CancellationToken ct)
        {
            using TcpClient client = await server.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using CancellationTokenRegistration close = ct.Register(client.Dispose);
            try
            {
                using Stream tls = await Task.Run(
                    () => BouncyCastleTlsPeer.Accept(client.GetStream(), certificate)).ConfigureAwait(false);
                return await tls.ReadAsync(new byte[1], ct).ConfigureAwait(false) == 1;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return false;
            }
        }

        private static Certificate CreateCertificateWithIssuerUrl(LoopbackConnectionCounter urls)
        {
            using Certificate ca = CertificateBuilder.Create($"CN=Unknown CA, O={Guid.NewGuid():N}")
                .SetCAConstraint()
                .SetRSAKeySize(2048)
                .CreateForRSA();
            return CertificateBuilder.Create($"CN=localhost, O={Guid.NewGuid():N}")
                .AddExtension(new X509SubjectAltNameExtension("urn:localhost:OfflineTls", ["localhost"]))
                .AddExtension(new[] { $"http://{urls.Authority}/{Guid.NewGuid():N}" }
                    .BuildX509AuthorityInformationAccess())
                .SetIssuer(ca)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }
    }
}
