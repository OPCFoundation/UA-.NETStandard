// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// The OPC UA TLS tunnel (opc.tls): UA-CP messages of an opc.tcp
    /// connection exchanged over TLS 1.3, where a connection whose TLS
    /// handshake negotiated an algorithm the transport profile does not
    /// permit is closed.
    /// </summary>
    [TestFixture]
    [Category("TlsTunnel")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class TlsTunnelTests
    {
        private const ushort kAes256GcmSha384 = 0x1302;
        private static readonly ICertificateFactory s_certificateFactory = DefaultCertificateFactory.Instance;

        /// <summary>
        /// A profile that permits whatever a TLS 1.3 implementation without
        /// post-quantum groups negotiates, to exercise the tunnel on such a
        /// platform.
        /// </summary>
        private static readonly TlsTunnelProfile s_anyTls13 = new(
            Profiles.UaTlsTransport,
            Enum.GetValues<TlsNamedGroup>(),
            [
                TlsCipherSuite.TLS_AES_128_GCM_SHA256,
                TlsCipherSuite.TLS_AES_256_GCM_SHA384,
                TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256
            ]);

        [Test]
        public void ObserverReadsVersionCipherSuiteAndGroupOfServerHello()
        {
            var observer = new TlsHandshakeObserver();

            observer.Append(Record(22, ServerHello(kAes256GcmSha384, 0x0304, (ushort)TlsNamedGroup.X25519MLKem768)));

            Assert.That(observer.IsComplete, Is.True);
            Assert.That(observer.Handshake.ProtocolVersion, Is.EqualTo(TlsHandshakeInfo.Tls13));
            Assert.That(observer.Handshake.CipherSuite, Is.EqualTo(TlsCipherSuite.TLS_AES_256_GCM_SHA384));
            Assert.That(observer.Handshake.KeyExchangeGroup, Is.EqualTo(TlsNamedGroup.X25519MLKem768));
        }

        [Test]
        public void ObserverReadsServerHelloThatArrivesByteByByteAndIgnoresWhatFollows()
        {
            var observer = new TlsHandshakeObserver();
            byte[] stream =
            [
                .. Record(22, ServerHello(kAes256GcmSha384, 0x0304, (ushort)TlsNamedGroup.Secp384r1MLKem1024)),
                .. Record(20, [1]),
                .. Record(23, new byte[64])
            ];

            foreach (byte value in stream)
            {
                observer.Append([value]);
            }

            Assert.That(observer.IsComplete, Is.True);
            Assert.That(observer.Handshake.KeyExchangeGroup, Is.EqualTo(TlsNamedGroup.Secp384r1MLKem1024));
        }

        [Test]
        public void ObserverReadsServerHelloSplitAcrossRecords()
        {
            var observer = new TlsHandshakeObserver();
            byte[] hello = ServerHello(kAes256GcmSha384, 0x0304, (ushort)TlsNamedGroup.MLKem768);

            observer.Append(Record(22, hello[..10]));
            Assert.That(observer.IsPending, Is.True);
            observer.Append(Record(22, hello[10..]));

            Assert.That(observer.IsComplete, Is.True);
            Assert.That(observer.Handshake.KeyExchangeGroup, Is.EqualTo(TlsNamedGroup.MLKem768));
        }

        /// <summary>
        /// The group of a HelloRetryRequest is a request; what counts is the
        /// ServerHello that follows it.
        /// </summary>
        [Test]
        public void ObserverTakesTheServerHelloThatFollowsAHelloRetryRequest()
        {
            var observer = new TlsHandshakeObserver();

            observer.Append(Record(
                22,
                ServerHello(kAes256GcmSha384, 0x0304, (ushort)TlsNamedGroup.X25519MLKem768, retryRequest: true)));
            Assert.That(observer.IsPending, Is.True);
            observer.Append(Record(20, [1]));
            observer.Append(Record(22, ServerHello(kAes256GcmSha384, 0x0304, (ushort)TlsNamedGroup.Secp256r1)));

            Assert.That(observer.IsComplete, Is.True);
            Assert.That(observer.Handshake.KeyExchangeGroup, Is.EqualTo(TlsNamedGroup.Secp256r1));
        }

        [Test]
        public void ObserverReportsTls12ServerHelloWithoutAGroup()
        {
            var observer = new TlsHandshakeObserver();

            observer.Append(Record(22, ServerHello(0xC030, selectedVersion: null, group: null)));

            Assert.That(observer.IsComplete, Is.True);
            Assert.That(observer.Handshake.ProtocolVersion, Is.EqualTo(0x0303));
            Assert.That(observer.Handshake.KeyExchangeGroup, Is.EqualTo(TlsNamedGroup.None));
            Assert.That(TlsTunnelProfile.Default.GetViolation(observer.Handshake), Is.Not.Null);
        }

        [Test]
        public void ObserverFailsClosedOnAnythingButAServerHello()
        {
            var alert = new TlsHandshakeObserver();
            alert.Append(Record(21, [2, 40]));
            Assert.That(alert.IsComplete, Is.False);
            Assert.That(alert.IsPending, Is.False);

            var clientHello = new TlsHandshakeObserver();
            clientHello.Append(Record(22, [1, 0, 0, 0]));
            Assert.That(clientHello.IsComplete, Is.False);
            Assert.That(clientHello.IsPending, Is.False);

            var truncated = new TlsHandshakeObserver();
            byte[] hello = ServerHello(kAes256GcmSha384, 0x0304, (ushort)TlsNamedGroup.X25519MLKem768);
            // the handshake header announces fewer bytes than the extensions need.
            hello[3] -= 4;
            truncated.Append(Record(22, hello[..^4]));
            Assert.That(truncated.IsComplete, Is.False);
            Assert.That(truncated.IsPending, Is.False);
        }

        /// <summary>
        /// Two key shares would let the parser and the TLS implementation
        /// disagree on the group; TLS does not allow it.
        /// </summary>
        [Test]
        public void ObserverRejectsAServerHelloWithTwoKeyShares()
        {
            var observer = new TlsHandshakeObserver();

            observer.Append(Record(
                22,
                ServerHello(
                    kAes256GcmSha384,
                    0x0304,
                    (ushort)TlsNamedGroup.X25519MLKem768,
                    secondGroup: (ushort)TlsNamedGroup.Secp256r1)));

            Assert.That(observer.IsComplete, Is.False);
            Assert.That(observer.IsPending, Is.False);
        }

        [Test]
        public void DefaultProfilePermitsPostQuantumKeyExchangeOnly()
        {
            TlsTunnelProfile profile = TlsTunnelProfile.Default;

            Assert.That(profile.TransportProfileUri, Is.EqualTo(Profiles.UaTlsTransport));
            Assert.That(TlsTunnelProfile.Find(Profiles.UaTlsTransport), Is.SameAs(profile));
            Assert.That(TlsTunnelProfile.Find(Profiles.UaTcpTransport), Is.Null);
            Assert.That(TlsTunnelProfile.Find(null), Is.Null);

            foreach (TlsNamedGroup group in new[]
            {
                TlsNamedGroup.X25519MLKem768,
                TlsNamedGroup.Secp256r1MLKem768,
                TlsNamedGroup.Secp384r1MLKem1024,
                TlsNamedGroup.MLKem768,
                TlsNamedGroup.MLKem1024
            })
            {
                Assert.That(
                    profile.GetViolation(Handshake(group: group)),
                    Is.Null,
                    group.ToString());
            }
            foreach (TlsNamedGroup group in new[]
            {
                TlsNamedGroup.None,
                TlsNamedGroup.X25519,
                TlsNamedGroup.Secp256r1,
                TlsNamedGroup.Secp384r1,
                TlsNamedGroup.Secp521r1,
                TlsNamedGroup.X448,
                TlsNamedGroup.MLKem512,
                (TlsNamedGroup)0x0100
            })
            {
                Assert.That(
                    profile.GetViolation(Handshake(group: group)),
                    Is.Not.Null,
                    group.ToString());
            }
        }

        [Test]
        public void DefaultProfileRequiresTls13AndA256BitCipher()
        {
            TlsTunnelProfile profile = TlsTunnelProfile.Default;

            Assert.That(profile.GetViolation(Handshake(version: 0x0303)), Does.Contain("TLS 1.3"));
            Assert.That(profile.GetViolation(Handshake(version: 0x0305)), Is.Null);
            Assert.That(
                profile.GetViolation(Handshake(cipherSuite: TlsCipherSuite.TLS_AES_128_GCM_SHA256)),
                Does.Contain("cipher suite"));
            Assert.That(
                profile.GetViolation(Handshake(cipherSuite: TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256)),
                Is.Null);
        }

        [Test]
        public void ProfileRestrictsTheCertificateKeyAlgorithmWhenAsked()
        {
            using Certificate certificate = CreateRsaCertificate("restricted");
            using System.Security.Cryptography.X509Certificates.X509Certificate2 rsa =
                certificate.AsX509Certificate2();
            var mlDsaOnly = new TlsTunnelProfile(
                Profiles.UaTlsTransport,
                [TlsNamedGroup.X25519MLKem768],
                [TlsCipherSuite.TLS_AES_256_GCM_SHA384],
                ["2.16.840.1.101.3.4.3.18"]);

            Assert.That(mlDsaOnly.PermitsCertificate(rsa), Is.False);
            Assert.That(TlsTunnelProfile.Default.PermitsCertificate(rsa), Is.True);
            Assert.That(
                mlDsaOnly.GetViolation(Handshake(), remoteCertificate: rsa),
                Does.Contain("public key algorithm"));
        }

        [Test]
        public void TheSchemeMapsToTheTlsTunnelProfileAndBindings()
        {
            Assert.That(
                TransportProfileIdentity.GetEffective(null, "opc.tls://localhost:4840"),
                Is.EqualTo(Profiles.UaTlsTransport));
            Assert.That(Profiles.IsTlsBinary(Profiles.UaTlsTransport), Is.True);
            Assert.That(Utils.DefaultUriSchemes, Does.Contain(Utils.UriSchemeOpcTls));

            var services = new ServiceCollection();
            services.AddOpcUa().AddOpcTlsTransport();
            using ServiceProvider provider = services.BuildServiceProvider();
            ITransportBindingRegistry registry = provider.GetRequiredService<ITransportBindingRegistry>();

            Assert.That(
                registry.GetListenerFactory(Utils.UriSchemeOpcTls),
                Is.InstanceOf<TlsTransportListenerFactory>());
            Assert.That(registry.HasChannelFactory(Utils.UriSchemeOpcTls), Is.True);
            // opc.tcp stays what it was.
            Assert.That(
                registry.GetListenerFactory(Utils.UriSchemeOpcTcp),
                Is.InstanceOf<TcpTransportListenerFactory>());
        }

        /// <summary>
        /// The SecureChannel opens through the tunnel exactly as it does over
        /// opc.tcp, without security and with a classic SecurityPolicy.
        /// </summary>
        [TestCase(MessageSecurityMode.None, SecurityPolicies.None)]
        [TestCase(MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256)]
        [CancelAfter(60000)]
        public async Task ChannelOpensThroughTheTunnelAsync(MessageSecurityMode mode, string securityPolicyUri)
        {
            using Certificate server = CreateRsaCertificate("server");
            using Certificate client = CreateRsaCertificate("client");

            OpenResult result = await OpenAsync(
                server,
                client,
                serverProfile: s_anyTls13,
                clientProfile: s_anyTls13,
                mode,
                securityPolicyUri).ConfigureAwait(false);

            Assert.That(result.Error, Is.Null, result.Error?.ToString());
            Assert.That(result.Implementation, Is.EqualTo("UA-TLS"));
            Assert.That(result.Handshake, Is.Not.Null);
            Assert.That(result.Handshake!.Value.ProtocolVersion, Is.EqualTo(TlsHandshakeInfo.Tls13));
            Assert.That(result.Handshake.Value.KeyExchangeGroup, Is.Not.EqualTo(TlsNamedGroup.None));
            Assert.That(result.PeerTlsCertificate, Is.EqualTo(server.RawData));
            TestContext.Out.WriteLine($"This platform negotiated {result.Handshake}.");
        }

        /// <summary>
        /// With the profile of the transport the channel opens when the TLS
        /// implementation of the platform negotiates a post-quantum key
        /// exchange and is refused when it does not; nothing in between.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task DefaultProfileClosesAConnectionWithoutPostQuantumKeyExchangeAsync()
        {
            using Certificate server = CreateRsaCertificate("server");
            using Certificate client = CreateRsaCertificate("client");
            OpenResult platform = await OpenAsync(
                server,
                client,
                serverProfile: s_anyTls13,
                clientProfile: s_anyTls13).ConfigureAwait(false);
            Assert.That(platform.Error, Is.Null, platform.Error?.ToString());
            bool compliant = TlsTunnelProfile.Default.GetViolation(platform.Handshake!.Value) == null;
            TestContext.Out.WriteLine(
                $"This platform negotiated {platform.Handshake}; compliant with the default profile: {compliant}.");

            // the client enforces the profile, whatever the server would accept.
            OpenResult strictClient = await OpenAsync(
                server,
                client,
                serverProfile: s_anyTls13,
                clientProfile: null).ConfigureAwait(false);
            // the server enforces the profile, whatever the client would accept.
            OpenResult strictServer = await OpenAsync(
                server,
                client,
                serverProfile: TlsTunnelProfile.Default,
                clientProfile: s_anyTls13).ConfigureAwait(false);

            if (compliant)
            {
                Assert.That(strictClient.Error, Is.Null, strictClient.Error?.ToString());
                Assert.That(strictServer.Error, Is.Null, strictServer.Error?.ToString());
            }
            else
            {
                Assert.That(strictClient.Error, Is.Not.Null);
                Assert.That(strictClient.Error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityPolicyRejected));
                Assert.That(strictClient.Error.Message, Does.Contain(Profiles.UaTlsTransport));
                Assert.That(strictClient.SentChunks, Is.Zero, "a UA-CP message was sent on a refused connection");
                Assert.That(strictServer.Error, Is.Not.Null, "the server kept a connection its profile does not permit");
            }
        }

        /// <summary>
        /// A profile without the key exchange group the platform negotiates
        /// closes the connection on the side that has it, on every platform.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ProfileWithoutTheNegotiatedGroupClosesTheConnectionAsync()
        {
            using Certificate server = CreateRsaCertificate("server");
            using Certificate client = CreateRsaCertificate("client");
            OpenResult platform = await OpenAsync(
                server,
                client,
                serverProfile: s_anyTls13,
                clientProfile: s_anyTls13).ConfigureAwait(false);
            Assert.That(platform.Error, Is.Null, platform.Error?.ToString());
            TlsNamedGroup negotiated = platform.Handshake!.Value.KeyExchangeGroup;
            var otherGroups = new TlsTunnelProfile(
                Profiles.UaTlsTransport,
                Enum.GetValues<TlsNamedGroup>().Where(group => group != negotiated),
                s_anyTls13.CipherSuites);

            OpenResult strictClient = await OpenAsync(
                server,
                client,
                serverProfile: s_anyTls13,
                clientProfile: otherGroups).ConfigureAwait(false);
            OpenResult strictServer = await OpenAsync(
                server,
                client,
                serverProfile: otherGroups,
                clientProfile: s_anyTls13).ConfigureAwait(false);

            Assert.That(strictClient.Error, Is.Not.Null);
            Assert.That(strictClient.Error!.StatusCode, Is.EqualTo(StatusCodes.BadSecurityPolicyRejected));
            Assert.That(strictClient.Error.Message, Does.Contain(Profiles.UaTlsTransport));
            Assert.That(strictClient.SentChunks, Is.Zero, "a UA-CP message was sent on a refused connection");
            Assert.That(strictServer.Error, Is.Not.Null, "the server kept a connection its profile does not permit");
        }

        [Test]
        [CancelAfter(60000)]
        public async Task ClientRefusesAServerWhoseTlsCertificateIsNotTrustedAsync()
        {
            using Certificate server = CreateRsaCertificate("server");
            using Certificate client = CreateRsaCertificate("client");

            OpenResult result = await OpenAsync(
                server,
                client,
                serverProfile: s_anyTls13,
                clientProfile: s_anyTls13,
                clientTrustsServer: false).ConfigureAwait(false);

            Assert.That(result.Error, Is.Not.Null);
            Assert.That(result.Error!.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
            Assert.That(result.SentChunks, Is.Zero);
        }

        [Test]
        [CancelAfter(60000)]
        public async Task ServerRefusesAClientWhoseTlsCertificateIsNotTrustedAsync()
        {
            using Certificate server = CreateRsaCertificate("server");
            using Certificate client = CreateRsaCertificate("client");

            OpenResult result = await OpenAsync(
                server,
                client,
                serverProfile: s_anyTls13,
                clientProfile: s_anyTls13,
                serverTrustsClient: false).ConfigureAwait(false);

            Assert.That(result.Error, Is.Not.Null);
        }

        /// <summary>
        /// An opc.tcp client that reaches the port of the tunnel is not served.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ListenerDoesNotAnswerAHelloSentWithoutTlsAsync()
        {
            using Certificate server = CreateRsaCertificate("server");
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Uri endpointUrl = new($"opc.tls://127.0.0.1:{GetFreeTcpPort()}");
            await using TlsTransportListener listener = await OpenListenerAsync(
                telemetry,
                endpointUrl,
                server,
                s_anyTls13,
                trustClients: true,
                MessageSecurityMode.None,
                SecurityPolicies.None).ConfigureAwait(false);

            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, endpointUrl.Port).ConfigureAwait(false);
            byte[] url = System.Text.Encoding.UTF8.GetBytes(endpointUrl.ToString());
            byte[] hello = new byte[32 + url.Length];
            "HELF"u8.CopyTo(hello);
            BitConverter.TryWriteBytes(hello.AsSpan(4), hello.Length);
            BitConverter.TryWriteBytes(hello.AsSpan(12), 65536);
            BitConverter.TryWriteBytes(hello.AsSpan(16), 65536);
            BitConverter.TryWriteBytes(hello.AsSpan(28), url.Length);
            url.CopyTo(hello.AsSpan(32));
            await socket.SendAsync(hello).ConfigureAwait(false);

            byte[] answer = new byte[64];
            int received;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                received = await socket.ReceiveAsync(answer, cts.Token).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                received = 0;
            }

            // closed, or at most a TLS alert: never an Acknowledge.
            Assert.That(
                received < 4 || !answer.AsSpan(0, 3).SequenceEqual("ACK"u8),
                Is.True,
                "the listener answered a Hello that was not sent through TLS");
        }

        [Test]
        public async Task ListenerDoesNotSupportReverseConnectionsAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            await using var listener = new TlsTransportListener(telemetry);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await listener.OpenAsync(
                    new Uri($"opc.tls://127.0.0.1:{GetFreeTcpPort()}"),
                    new TransportListenerSettings
                    {
                        Descriptions = [],
                        Configuration = EndpointConfiguration.Create(),
                        NamespaceUris = new NamespaceTable(),
                        Factory = EncodeableFactory.Create(),
                        ReverseConnectListener = true
                    },
                    new Mock<ITransportListenerCallback>().Object,
                    CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
        }

        private static TlsHandshakeInfo Handshake(
            int version = TlsHandshakeInfo.Tls13,
            TlsCipherSuite cipherSuite = TlsCipherSuite.TLS_AES_256_GCM_SHA384,
            TlsNamedGroup group = TlsNamedGroup.X25519MLKem768)
        {
            return new TlsHandshakeInfo(version, cipherSuite, group);
        }

        /// <summary>
        /// Builds a TLS record.
        /// </summary>
        private static byte[] Record(byte contentType, byte[] fragment)
        {
            return
            [
                contentType,
                0x03,
                0x03,
                (byte)(fragment.Length >> 8),
                (byte)fragment.Length,
                .. fragment
            ];
        }

        /// <summary>
        /// Builds a ServerHello handshake message, or a HelloRetryRequest.
        /// </summary>
        private static byte[] ServerHello(
            ushort cipherSuite,
            ushort? selectedVersion,
            ushort? group,
            bool retryRequest = false,
            ushort? secondGroup = null)
        {
            var extensions = new List<byte>();
            if (selectedVersion != null)
            {
                extensions.AddRange([0, 43, 0, 2, (byte)(selectedVersion >> 8), (byte)selectedVersion]);
            }
            foreach (ushort? share in new[] { group, secondGroup })
            {
                if (share == null)
                {
                    continue;
                }
                if (retryRequest)
                {
                    extensions.AddRange([0, 51, 0, 2, (byte)(share >> 8), (byte)share]);
                }
                else
                {
                    // group, key_exchange<1..2^16-1> of 32 bytes.
                    extensions.AddRange([0, 51, 0, 36, (byte)(share >> 8), (byte)share, 0, 32]);
                    extensions.AddRange(new byte[32]);
                }
            }

            byte[] random = retryRequest
                ? Convert.FromHexString("CF21AD74E59A6111BE1D8C021E65B891C2A211167ABB8C5E079E09E2C8A8339C")
                : [.. Enumerable.Repeat((byte)0x5A, 32)];
            var body = new List<byte> { 0x03, 0x03 };
            body.AddRange(random);
            body.Add(32);
            body.AddRange(new byte[32]);
            body.AddRange([(byte)(cipherSuite >> 8), (byte)cipherSuite, 0]);
            body.AddRange([(byte)(extensions.Count >> 8), (byte)extensions.Count]);
            body.AddRange(extensions);
            return
            [
                2,
                (byte)(body.Count >> 16),
                (byte)(body.Count >> 8),
                (byte)body.Count,
                .. body
            ];
        }

        private static Certificate CreateRsaCertificate(string name)
        {
            return s_certificateFactory
                .CreateApplicationCertificate(
                    $"urn:localhost:OPCFoundation:TlsTunnelTest:{name}",
                    name,
                    $"CN=TLS Tunnel Test {name}, O=OPC Foundation",
                    ["localhost", "127.0.0.1"])
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static Mock<ICertificateValidatorEx> CreateValidator(bool trust)
        {
            CertificateValidationResult result = trust
                ? CertificateValidationResult.Success
                : new CertificateValidationResult(
                    false,
                    StatusCodes.BadCertificateUntrusted,
                    [new ServiceResult(StatusCodes.BadCertificateUntrusted)],
                    false);
            var validator = new Mock<ICertificateValidatorEx>();
            validator
                .Setup(v => v.ValidateAsync(
                    It.IsAny<Certificate>(),
                    It.IsAny<TrustListIdentifier?>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(result));
            validator
                .Setup(v => v.ValidateAsync(
                    It.IsAny<CertificateCollection>(),
                    It.IsAny<TrustListIdentifier?>(),
                    It.IsAny<Opc.Ua.Security.Certificates.CertificateValidationOptions?>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(result));
            return validator;
        }

        private static async Task<TlsTransportListener> OpenListenerAsync(
            ITelemetryContext telemetry,
            Uri endpointUrl,
            Certificate server,
            TlsTunnelProfile profile,
            bool trustClients,
            MessageSecurityMode mode,
            string securityPolicyUri)
        {
            var issuers = new CertificateCollection();
            var certificateRegistry = new Mock<ICertificateRegistry>();
            certificateRegistry
                .Setup(r => r.AcquireApplicationCertificateBySecurityPolicy(It.IsAny<string>()))
                .Returns(() => new CertificateEntry(
                    server,
                    issuers,
                    ObjectTypeIds.RsaSha256ApplicationCertificateType));
            certificateRegistry
                .Setup(r => r.SnapshotApplicationCertificates())
                .Returns(() =>
                {
                    using var entry = new CertificateEntry(
                        server,
                        issuers,
                        ObjectTypeIds.RsaSha256ApplicationCertificateType);
                    return new CertificateEntryCollection([entry]);
                });

            var listener = new TlsTransportListener(
                telemetry,
                timeProvider: null,
                DefaultBufferManagerFactory.Instance,
                profile);
            try
            {
                await listener.OpenAsync(
                    endpointUrl,
                    new TransportListenerSettings
                    {
                        Descriptions =
                        [
                            CreateEndpoint(endpointUrl, server, mode, securityPolicyUri)
                        ],
                        Configuration = CreateConfiguration(),
                        ServerCertificates = certificateRegistry.Object,
                        CertificateValidator = CreateValidator(trustClients).Object,
                        NamespaceUris = new NamespaceTable(),
                        Factory = EncodeableFactory.Create(),
                        MaxChannelCount = 10
                    },
                    new Mock<ITransportListenerCallback>().Object,
                    CancellationToken.None).ConfigureAwait(false);
                return listener;
            }
            catch
            {
                await listener.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static EndpointDescription CreateEndpoint(
            Uri endpointUrl,
            Certificate server,
            MessageSecurityMode mode,
            string securityPolicyUri)
        {
            return new EndpointDescription
            {
                EndpointUrl = endpointUrl.ToString(),
                SecurityMode = mode,
                SecurityPolicyUri = securityPolicyUri,
                TransportProfileUri = Profiles.UaTlsTransport,
                ServerCertificate = server.RawData.ToByteString()
            };
        }

        private static EndpointConfiguration CreateConfiguration()
        {
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 10000;
            configuration.ChannelLifetime = 60000;
            configuration.SecurityTokenLifetime = 60000;
            return configuration;
        }

        /// <summary>
        /// Opens a listener and a channel to it, and reports how it went.
        /// </summary>
        /// <param name="server">The certificate of the server.</param>
        /// <param name="client">The certificate of the client.</param>
        /// <param name="serverProfile">The profile of the listener.</param>
        /// <param name="clientProfile">The profile of the channel, or
        /// <c>null</c> for the one its endpoint selects.</param>
        /// <param name="mode">The security mode of the SecureChannel.</param>
        /// <param name="securityPolicyUri">The security policy of the SecureChannel.</param>
        /// <param name="clientTrustsServer">Whether the client accepts the certificates of the server.</param>
        /// <param name="serverTrustsClient">Whether the server accepts the certificates of the client.</param>
        private static async Task<OpenResult> OpenAsync(
            Certificate server,
            Certificate client,
            TlsTunnelProfile serverProfile,
            TlsTunnelProfile? clientProfile,
            MessageSecurityMode mode = MessageSecurityMode.None,
            string securityPolicyUri = SecurityPolicies.None,
            bool clientTrustsServer = true,
            bool serverTrustsClient = true)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Uri endpointUrl = new($"opc.tls://localhost:{GetFreeTcpPort()}");
            EndpointDescription endpoint = CreateEndpoint(endpointUrl, server, mode, securityPolicyUri);
            var result = new OpenResult();

            await using TlsTransportListener listener = await OpenListenerAsync(
                telemetry,
                endpointUrl,
                server,
                serverProfile,
                serverTrustsClient,
                mode,
                securityPolicyUri).ConfigureAwait(false);
            try
            {
                using var clientChain = new CertificateCollection();
                clientChain.Add(client);
                using var channel = new CountingTlsTransportChannel(telemetry, clientProfile, result)
                {
                    OperationTimeout = 10000
                };
                try
                {
                    await channel.OpenAsync(
                        endpointUrl,
                        new TransportChannelSettings
                        {
                            Description = endpoint,
                            Configuration = CreateConfiguration(),
                            // the channel disposes the certificates of its settings.
                            ClientCertificate = client.AddRef(),
                            ClientCertificateChain = clientChain.AddRef(),
                            ServerCertificate = server.AddRef(),
                            CertificateValidator = CreateValidator(clientTrustsServer).Object,
                            NamespaceUris = new NamespaceTable(),
                            Factory = EncodeableFactory.Create()
                        },
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (ServiceResultException e)
                {
                    result.Error = e;
                    return result;
                }

                await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                return result;
            }
            finally
            {
                await listener.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        private static int GetFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>
        /// What the client saw while it opened the channel.
        /// </summary>
        private sealed class OpenResult
        {
            public ServiceResultException? Error { get; set; }

            public string? Implementation { get; set; }

            public TlsHandshakeInfo? Handshake { get; set; }

            public byte[]? PeerTlsCertificate { get; set; }

            /// <summary>
            /// The UA-CP chunks the client handed to a connected transport.
            /// </summary>
            public int SentChunks;
        }

        /// <summary>
        /// A TLS tunnel channel that counts the chunks its channel sends.
        /// </summary>
        private sealed class CountingTlsTransportChannel : UaSCUaBinaryTransportChannel
        {
            public CountingTlsTransportChannel(
                ITelemetryContext telemetry,
                TlsTunnelProfile? profile,
                OpenResult result)
                : this(new CountingFactory(new TlsByteTransportFactory(telemetry, profile), result), telemetry)
            {
            }

            private CountingTlsTransportChannel(CountingFactory factory, ITelemetryContext telemetry)
                : base(factory, telemetry)
            {
                m_factory = factory;
            }

            protected override void OnSettingsSaved(TransportChannelSettings settings, ChannelQuotas quotas)
            {
                // what TlsTransportChannel does.
                m_factory.Inner.SelectProfile(settings.Description?.TransportProfileUri);
                m_factory.Inner.CertificateValidator = quotas.CertificateValidator;
                m_factory.Inner.ClientTlsCertificate = settings.ClientCertificate;
            }

            private readonly CountingFactory m_factory;
        }

        private sealed class CountingFactory : IUaSCByteTransportFactory
        {
            public CountingFactory(TlsByteTransportFactory inner, OpenResult result)
            {
                Inner = inner;
                m_result = result;
            }

            public TlsByteTransportFactory Inner { get; }

            public string Implementation => Inner.Implementation;

            public IUaSCByteTransport Create(
                BufferManager bufferManager,
                int receiveBufferSize,
                ITelemetryContext telemetry)
            {
                return new CountingTransport(
                    (TlsByteTransport)Inner.Create(bufferManager, receiveBufferSize, telemetry),
                    m_result);
            }

            private readonly OpenResult m_result;
        }

        /// <summary>
        /// Forwards to the TLS transport and counts the chunks sent.
        /// </summary>
        private sealed class CountingTransport : IUaSCByteTransport, IUaSCByteTransportLimits, IDisposable
        {
            public CountingTransport(TlsByteTransport inner, OpenResult result)
            {
                m_inner = inner;
                m_result = result;
            }

            public EndPoint? LocalEndpoint => m_inner.LocalEndpoint;

            public EndPoint? RemoteEndpoint => m_inner.RemoteEndpoint;

            public TransportChannelFeatures Features => m_inner.Features;

            public string Implementation => m_inner.Implementation;

            public async ValueTask ConnectAsync(Uri url, CancellationToken ct)
            {
                await m_inner.ConnectAsync(url, ct).ConfigureAwait(false);
                m_result.Implementation = m_inner.Implementation;
                m_result.Handshake = m_inner.Handshake;
                m_result.PeerTlsCertificate = m_inner.PeerTlsCertificate;
            }

            public ValueTask SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
            {
                Interlocked.Increment(ref m_result.SentChunks);
                return m_inner.SendChunkAsync(chunk, ct);
            }

            public ValueTask SendChunkAsync(BufferCollection buffers, CancellationToken ct)
            {
                Interlocked.Increment(ref m_result.SentChunks);
                return m_inner.SendChunkAsync(buffers, ct);
            }

            public ValueTask<ArraySegment<byte>> ReceiveChunkAsync(CancellationToken ct)
            {
                return m_inner.ReceiveChunkAsync(ct);
            }

            public void Close()
            {
                m_inner.Close();
            }

            public void Dispose()
            {
                m_inner.Dispose();
            }

            void IUaSCByteTransportLimits.SetReceiveBufferSize(int receiveBufferSize)
            {
                ((IUaSCByteTransportLimits)m_inner).SetReceiveBufferSize(receiveBufferSize);
            }

            private readonly TlsByteTransport m_inner;
            private readonly OpenResult m_result;
        }
    }
}
#endif
