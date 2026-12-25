// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Opc.Ua.Client.WebApi;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings.Https.WebApi.Tests
{
    /// <summary>
    /// TLS regression tests for <see cref="WebApiWssTransportChannel"/>.
    /// The channel must delegate server certificate validation to the
    /// configured <see cref="TransportChannelSettings.CertificateValidator"/>
    /// (or, when none is configured, fall back to the default TLS
    /// chain check). Installing an unconditional pass-through callback
    /// would silently accept any server certificate — including an
    /// attacker MITM — defeating TLS server authentication.
    /// </summary>
    /// <remarks>
    /// Each test spins up a minimal Kestrel HTTPS host on
    /// <c>127.0.0.1:0</c> with a throw-away self-signed certificate
    /// that is NOT in the OS trust store, so the default TLS chain
    /// build always fails. The expected behaviour is:
    /// <list type="bullet">
    /// <item><description>Without a configured
    /// <see cref="TransportChannelSettings.CertificateValidator"/> the
    /// channel rejects the connection (the legacy bypass would have
    /// accepted it).</description></item>
    /// <item><description>With an OPC UA
    /// <see cref="ICertificateValidatorEx"/> that explicitly accepts
    /// the test certificate, the connection succeeds — proving the
    /// validator is consulted, not ignored.</description></item>
    /// </list>
    /// </remarks>
    [TestFixture]
    [Category("WebApiWssTransportChannel")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class WebApiWssTransportChannelTlsTests
    {
        private IHost? m_host;
        private Uri m_baseUri = null!;
        private ServiceMessageContext? m_messageContext;
        private X509Certificate2? m_serverCert;
        private string[]? m_offeredProtocols;

        [SetUp]
        public async Task SetUpAsync()
        {
            m_messageContext = ServiceMessageContext.CreateEmpty(new TelemetryStub());
            m_messageContext.Factory.Builder
                .AddEncodeableTypes(typeof(ReadResponse).Assembly)
                .Commit();

            m_serverCert = CreateSelfSignedTlsCertificate("127.0.0.1");
            m_offeredProtocols = null;

            IHostBuilder hostBuilder = new HostBuilder()
                .ConfigureWebHost(webHost =>
                {
                    webHost.UseKestrel(opts => opts.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(new HttpsConnectionAdapterOptions
                    {
                        ServerCertificate = m_serverCert,
                        ClientCertificateMode = ClientCertificateMode.NoCertificate
                    })))
                        .ConfigureServices(s => { });
                    webHost.Configure(app =>
                    {
                        app.UseWebSockets();
                        app.Run(async context =>
                        {
                            if (!context.WebSockets.IsWebSocketRequest)
                            {
                                context.Response.StatusCode =
                                    Microsoft.AspNetCore.Http.StatusCodes.Status400BadRequest;
                                return;
                            }
                            m_offeredProtocols = [.. context.WebSockets.WebSocketRequestedProtocols];
                            string? sub = m_offeredProtocols.FirstOrDefault();
                            if (sub == null)
                            {
                                context.Response.StatusCode =
                                    Microsoft.AspNetCore.Http.StatusCodes.Status400BadRequest;
                                return;
                            }
                            string? selected = context.Request.Path.Value switch
                            {
                                "/omit-protocol" => null,
                                "/unoffered-protocol" => Profiles.OpcUaWsSubProtocolUaJson,
                                _ => sub
                            };
                            using WebSocket ws = await context.WebSockets
                                .AcceptWebSocketAsync(selected)
                                .ConfigureAwait(false);
                            await ws.CloseAsync(
                                WebSocketCloseStatus.NormalClosure,
                                "tls-test",
                                context.RequestAborted).ConfigureAwait(false);
                        });
                    });
                });

            m_host = hostBuilder.Build();
            await m_host.StartAsync().ConfigureAwait(false);

            IServer server = m_host.Services.GetRequiredService<IServer>();
            string baseAddress = server.Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .First();
            m_baseUri = new Uri(baseAddress.Replace("https://", "wss://", StringComparison.Ordinal));
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            if (m_host != null)
            {
                await m_host.StopAsync().ConfigureAwait(false);
                m_host.Dispose();
                m_host = null;
            }
            m_serverCert?.Dispose();
            m_serverCert = null;
        }

        [Test]
        public async Task OpenAsyncRejectsUntrustedServerCertificateByDefault()
        {
            // No CertificateValidator on the settings — the channel must
            // fall back to the default TLS chain result, which rejects
            // the self-signed test cert.
            using var channel = new WebApiWssTransportChannel(new TelemetryStub());
            TransportChannelSettings settings = CreateSettings(certificateValidator: null);

            WebSocketException? ex = await Assert.ThrowsAsync<WebSocketException>(async () =>
                await channel
                    .OpenAsync(m_baseUri, settings, CancellationToken.None)
                    .ConfigureAwait(false));
            Assert.That(ex, Is.Not.Null,
                "WebApiWssTransportChannel must not silently accept untrusted " +
                "server certificates — TLS server authentication is required.");
        }

        [Test]
        public async Task OpenAsyncSucceedsWhenValidatorAcceptsServerCertificateAsync()
        {
            // Custom validator returns IsValid=true for any cert: pins
            // that the channel actually consults the validator rather
            // than silently bypassing TLS validation.
            using var channel = new WebApiWssTransportChannel(new TelemetryStub());
            TransportChannelSettings settings = CreateSettings(
                certificateValidator: new PermissiveCertificateValidator());

            await channel
                .OpenAsync(m_baseUri, settings, CancellationToken.None)
                .ConfigureAwait(false);

            await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task OpenAsyncOffersBothOpenApiProtocolsOnlyWhenOptedInAsync(bool companionOffer)
        {
            const string token = "test.jwt.value";
            var options = new WebApiClientOptions { BearerToken = token };
            if (companionOffer)
            {
                options.OfferWssBearerAsCompanion = true;
            }
            using var channel = new WebApiWssTransportChannel(new TelemetryStub(), options);
            TransportChannelSettings settings = CreateSettings(new PermissiveCertificateValidator());

            await channel.OpenAsync(m_baseUri, settings, CancellationToken.None).ConfigureAwait(false);

            string companion = Profiles.OpcUaWsSubProtocolOpenApiBearerPrefix + token;
            Assert.That(m_offeredProtocols, Is.EqualTo(companionOffer
                ? new[] { Profiles.OpcUaWsSubProtocolOpenApi, companion }
                : new[] { companion }));
        }

        [TestCase(false, false, "/omit-protocol")]
        [TestCase(true, false, "/omit-protocol")]
        [TestCase(true, true, "/omit-protocol")]
        [TestCase(true, false, "/unoffered-protocol")]
        [TestCase(true, true, "/unoffered-protocol")]
        public async Task OpenAsyncRequiresASelectedProtocolAsync(bool bearer, bool dualOffer, string path)
        {
            var options = new WebApiClientOptions
            {
                BearerToken = bearer ? "test.jwt.value" : null,
                OfferWssBearerAsCompanion = dualOffer
            };
            using var channel = new WebApiWssTransportChannel(new TelemetryStub(), options);
            TransportChannelSettings settings = CreateSettings(new PermissiveCertificateValidator());
            var endpoint = new Uri(m_baseUri, path);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel.OpenAsync(endpoint, settings, CancellationToken.None).ConfigureAwait(false));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadNotConnected));
            Assert.That(error.Message, Does.Contain("subprotocol").IgnoreCase);
            Assert.That(error.ToString(), Does.Not.Contain("test.jwt.value"));
        }

        private TransportChannelSettings CreateSettings(ICertificateValidatorEx? certificateValidator)
        {
            return new TransportChannelSettings
            {
                Description = new EndpointDescription
                {
                    EndpointUrl = m_baseUri.AbsoluteUri,
                    TransportProfileUri = Profiles.WssOpenApiTransport,
                    ServerCertificate = ByteString.From(0x01, 0x02, 0x03)
                },
                Configuration = EndpointConfiguration.Create(),
                Factory = m_messageContext!.Factory,
                NamespaceUris = new NamespaceTable(),
                CertificateValidator = certificateValidator
            };
        }

        private static X509Certificate2 CreateSelfSignedTlsCertificate(string commonName)
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest(
                $"CN={commonName}",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(
                new X509BasicConstraintsExtension(false, false, 0, false));
            req.CertificateExtensions.Add(
                new X509KeyUsageExtension(
                    X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                    critical: false));
            req.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(
                    [new Oid("1.3.6.1.5.5.7.3.1")],
                    critical: false));
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            san.AddDnsName(commonName);
            req.CertificateExtensions.Add(san.Build());
            using X509Certificate2 cert = req.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-5),
                DateTimeOffset.UtcNow.AddHours(1));
            // Persist with the private key so Kestrel can use it for TLS.
            return X509CertificateLoader.LoadPkcs12(
                cert.Export(X509ContentType.Pfx),
                password: null,
                keyStorageFlags: X509KeyStorageFlags.Exportable);
        }

        private sealed class PermissiveCertificateValidator : ICertificateValidatorEx
        {
            public Func<Certificate, ServiceResult, bool>? AcceptError { get; set; }

            public Task<CertificateValidationResult> ValidateAsync(
                CertificateCollection chain,
                TrustListIdentifier? trustList = null,
                Security.Certificates.CertificateValidationOptions? options = null,
                CancellationToken ct = default)
            {
                return Task.FromResult(CertificateValidationResult.Success);
            }

            public Task<CertificateValidationResult> ValidateAsync(
                Certificate certificate,
                TrustListIdentifier? trustList = null,
                CancellationToken ct = default)
            {
                return Task.FromResult(CertificateValidationResult.Success);
            }
        }

        private sealed class TelemetryStub : TelemetryContextBase
        {
            public TelemetryStub()
                : base(NullLoggerFactory.Instance)
            {
            }
        }
    }
}
