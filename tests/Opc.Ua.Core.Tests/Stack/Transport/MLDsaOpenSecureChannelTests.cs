// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// OpenSecureChannel with the pure post-quantum SecurityPolicy
    /// ML_DSA_ML_KEM_AesGcm. An OpenSecureChannel message is a single chunk
    /// (OPC 10000-6 §6.7.2.2) that carries the ML-DSA certificates of the
    /// sender, the ML-KEM Nonce and a ML-DSA signature, so it is much larger
    /// than with RSA or ECC.
    /// </summary>
    [TestFixture]
    [Category("TcpTransport")]
    [Category("MLDsa")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class MLDsaOpenSecureChannelTests
    {
        private const int kMLDsa65SignatureLength = 3309;
        private const int kMLDsa87SignatureLength = 4627;
        private const int kMLKem768EncapsulationKeyLength = 1184;
        private const int kMLKem768CiphertextLength = 1088;
        private const string kPolicyUri = SecurityPolicies.ML_DSA_ML_KEM_AesGcm;
        private static readonly ICertificateFactory s_certificateFactory = DefaultCertificateFactory.Instance;

        [SetUp]
        public void SetUp()
        {
            if (SecurityPolicies.Default.GetInfo(kPolicyUri) == null)
            {
                Assert.Ignore($"{kPolicyUri} is not supported on this platform.");
            }
        }

        /// <summary>
        /// The channel opens with the default buffer size for self-signed
        /// certificates and for certificates of a one and two level CA chain,
        /// and both sides send their complete chain in the one chunk.
        /// </summary>
        [TestCase(0, MessageSecurityMode.SignAndEncrypt)]
        [TestCase(1, MessageSecurityMode.SignAndEncrypt)]
        [TestCase(2, MessageSecurityMode.SignAndEncrypt)]
        [TestCase(2, MessageSecurityMode.Sign)]
        [CancelAfter(60000)]
        public async Task ChannelOpensWithTheDefaultBufferSizeAsync(int authorityLevels, MessageSecurityMode mode)
        {
            using CertificateSet server = CertificateSet.Create("server", authorityLevels);
            using CertificateSet client = CertificateSet.Create("client", authorityLevels);

            OpenResult result = await OpenAsync(
                server,
                client,
                TcpMessageLimits.DefaultMaxBufferSize,
                mode,
                sendChain: true).ConfigureAwait(false);

            Assert.That(result.Error, Is.Null, result.Error?.ToString());
            Assert.That(result.Request, Is.Not.Null, "no OpenSecureChannel request was sent");
            Assert.That(result.Response, Is.Not.Null, "no OpenSecureChannel response was received");

            TestContext.Out.WriteLine(
                $"ML_DSA_ML_KEM_AesGcm {mode}, {authorityLevels} CA level(s): " +
                $"OpenSecureChannel request {result.Request!.Size} bytes " +
                $"(sender certificates {result.Request.SenderCertificateLength} bytes), " +
                $"response {result.Response!.Size} bytes " +
                $"(sender certificates {result.Response.SenderCertificateLength} bytes), " +
                $"leaf certificate {client.Leaf.RawData.Length} bytes.");

            // the complete chain is in the message, nothing was left out to make it fit.
            Assert.That(result.Request.SenderCertificateLength, Is.EqualTo(client.ChainLength));
            Assert.That(result.Response.SenderCertificateLength, Is.EqualTo(server.ChainLength));
            Assert.That(result.Request.SecurityPolicyUri, Is.EqualTo(kPolicyUri));
            Assert.That(result.Response.SecurityPolicyUri, Is.EqualTo(kPolicyUri));

            // certificates + signature + Nonce, and one chunk of the buffer size at most.
            Assert.That(
                result.Request.Size,
                Is.GreaterThan(client.ChainLength + kMLDsa65SignatureLength + kMLKem768EncapsulationKeyLength));
            Assert.That(
                result.Response.Size,
                Is.GreaterThan(server.ChainLength + kMLDsa65SignatureLength + kMLKem768CiphertextLength));
            Assert.That(result.Request.Size, Is.LessThanOrEqualTo(TcpMessageLimits.DefaultMaxBufferSize));
            Assert.That(result.Response.Size, Is.LessThanOrEqualTo(TcpMessageLimits.DefaultMaxBufferSize));
            Assert.That(result.Request.IsFinalChunk, Is.True);
            Assert.That(result.Response.IsFinalChunk, Is.True);
        }

        /// <summary>
        /// Without the chain only the certificate of the application is sent.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task OnlyTheApplicationCertificateIsSentWithoutSendCertificateChainAsync()
        {
            using CertificateSet server = CertificateSet.Create("server", 2);
            using CertificateSet client = CertificateSet.Create("client", 2);

            OpenResult result = await OpenAsync(
                server,
                client,
                TcpMessageLimits.DefaultMaxBufferSize,
                MessageSecurityMode.SignAndEncrypt,
                sendChain: false).ConfigureAwait(false);

            Assert.That(result.Error, Is.Null, result.Error?.ToString());
            Assert.That(result.Request!.SenderCertificateLength, Is.EqualTo(client.Leaf.RawData.Length));
            Assert.That(result.Response!.SenderCertificateLength, Is.EqualTo(server.Leaf.RawData.Length));
        }

        /// <summary>
        /// The smallest buffer of the stack (8192 bytes) cannot hold a ML-DSA
        /// certificate, a ML-DSA signature and a ML-KEM Nonce. The channel
        /// opens nevertheless: the connection is negotiated with Hello2, which
        /// gives the OpenSecureChannel messages their own chunk size of at
        /// least the MinimumChunkSize of the SecurityPolicy, while all other
        /// messages keep the 8192 byte buffers.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ChannelOpensWithTheMinimumBufferSizeAsync()
        {
            using CertificateSet server = CertificateSet.Create("server", 0);
            using CertificateSet client = CertificateSet.Create("client", 0);

            OpenResult result = await OpenAsync(
                server,
                client,
                TcpMessageLimits.MinBufferSize,
                MessageSecurityMode.SignAndEncrypt,
                sendChain: true).ConfigureAwait(false);

            Assert.That(result.Error, Is.Null, result.Error?.ToString());
            Assert.That(result.FirstSentMessageType, Is.EqualTo(TcpMessageType.Hello2));
            Assert.That(result.FirstReceivedMessageType, Is.EqualTo(TcpMessageType.Acknowledge2));
            Assert.That(result.Request!.Size, Is.GreaterThan(TcpMessageLimits.MinBufferSize));
            Assert.That(result.Response!.Size, Is.GreaterThan(TcpMessageLimits.MinBufferSize));
            Assert.That(
                result.Request.Size,
                Is.LessThanOrEqualTo(SecurityPolicyInfo.ML_DSA_ML_KEM_AesGcm.MinimumChunkSize));
            Assert.That(
                result.Response.Size,
                Is.LessThanOrEqualTo(SecurityPolicyInfo.ML_DSA_ML_KEM_AesGcm.MinimumChunkSize));
        }

        /// <summary>
        /// A buffer that holds the certificate of the application but not the
        /// CA chain still opens the channel: the chain is optional and the
        /// sender leaves out the certificates that do not fit (OPC 10000-6
        /// §6.7.2.3), it never cuts a certificate.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ChainThatDoesNotFitIsLeftOutCertificateByCertificateAsync()
        {
            using CertificateSet server = CertificateSet.Create("server", 2);
            using CertificateSet client = CertificateSet.Create("client", 2);

            OpenResult result = await OpenAsync(
                server,
                client,
                16384,
                MessageSecurityMode.SignAndEncrypt,
                sendChain: true).ConfigureAwait(false);

            Assert.That(result.Error, Is.Null, result.Error?.ToString());
            int[] wholeCertificates =
            [
                client.Leaf.RawData.Length,
                client.Leaf.RawData.Length + client.Authorities[^1].RawData.Length,
                client.ChainLength
            ];
            Assert.That(wholeCertificates, Does.Contain(result.Request!.SenderCertificateLength));
            Assert.That(result.Request.SenderCertificateLength, Is.LessThan(client.ChainLength));
            Assert.That(result.Request.Size, Is.LessThanOrEqualTo(16384));
            Assert.That(result.Response!.Size, Is.LessThanOrEqualTo(16384));
        }

        /// <summary>
        /// ML-DSA-65 is the minimum of the policy. Certificates with a ML-DSA-87
        /// key have the same certificate type and open the channel; the
        /// signatures then have the length of ML-DSA-87.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ChannelOpensWithMLDsa87CertificatesAsync()
        {
            using CertificateSet server = CertificateSet.Create("server", 1, MLDsaParameterSet.MLDsa87);
            using CertificateSet client = CertificateSet.Create("client", 1, MLDsaParameterSet.MLDsa87);
            using CertificateSet reference = CertificateSet.Create("client", 1);

            OpenResult result = await OpenAsync(
                server,
                client,
                TcpMessageLimits.DefaultMaxBufferSize,
                MessageSecurityMode.SignAndEncrypt,
                sendChain: true).ConfigureAwait(false);

            Assert.That(result.Error, Is.Null, result.Error?.ToString());
            TestContext.Out.WriteLine(
                $"ML_DSA_ML_KEM_AesGcm with ML-DSA-87 certificates, 1 CA level(s): " +
                $"OpenSecureChannel request {result.Request!.Size} bytes " +
                $"(sender certificates {result.Request.SenderCertificateLength} bytes), " +
                $"response {result.Response!.Size} bytes.");
            Assert.That(result.Request.SenderCertificateLength, Is.EqualTo(client.ChainLength));
            Assert.That(result.Response.SenderCertificateLength, Is.EqualTo(server.ChainLength));
            // the message is sized for the signature of the key of the certificate.
            Assert.That(
                result.Request.Size,
                Is.GreaterThan(client.ChainLength + kMLDsa87SignatureLength + kMLKem768EncapsulationKeyLength));
            Assert.That(client.ChainLength, Is.GreaterThan(reference.ChainLength));
        }

        /// <summary>
        /// A client and a server may have keys of different parameter sets.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ChannelOpensWithMixedParameterSetsAsync()
        {
            using CertificateSet server = CertificateSet.Create("server", 0, MLDsaParameterSet.MLDsa87);
            using CertificateSet client = CertificateSet.Create("client", 0);

            OpenResult result = await OpenAsync(
                server,
                client,
                TcpMessageLimits.DefaultMaxBufferSize,
                MessageSecurityMode.SignAndEncrypt,
                sendChain: true).ConfigureAwait(false);

            Assert.That(result.Error, Is.Null, result.Error?.ToString());
            Assert.That(result.Response!.Size, Is.GreaterThan(result.Request!.Size));
        }

        /// <summary>
        /// A certificate with a ML-DSA-44 key has the ML-DSA certificate type
        /// but is below the minimum of the policy and is rejected, as a client
        /// certificate and as a server certificate.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [CancelAfter(60000)]
        public async Task PeerWithAnMLDsa44CertificateIsRejectedAsync(bool weakClient)
        {
            using CertificateSet server = CertificateSet.Create(
                "server", 0, weakClient ? MLDsaParameterSet.MLDsa65 : MLDsaParameterSet.MLDsa44);
            using CertificateSet client = CertificateSet.Create(
                "client", 0, weakClient ? MLDsaParameterSet.MLDsa44 : MLDsaParameterSet.MLDsa65);

            OpenResult result = await OpenAsync(
                server,
                client,
                TcpMessageLimits.DefaultMaxBufferSize,
                MessageSecurityMode.SignAndEncrypt,
                sendChain: true).ConfigureAwait(false);

            Assert.That(result.Error, Is.Not.Null, "the channel opened with a ML-DSA-44 certificate");
        }

        /// <summary>
        /// The policy requires a ML-DSA key: a peer with an ECC certificate
        /// is rejected (OPC 10000-4 §6.1.3, Security Policy Check).
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ClientWithAnEccCertificateIsRejectedAsync()
        {
            using CertificateSet server = CertificateSet.Create("server", 0);
            using Certificate eccClient = s_certificateFactory
                .CreateCertificate("CN=ecc client")
                .SetECCurve(ECCurve.NamedCurves.nistP384)
                .CreateForECDsa();
            using var client = new CertificateSet(eccClient.AddRef(), []);

            OpenResult result = await OpenAsync(
                server,
                client,
                TcpMessageLimits.DefaultMaxBufferSize,
                MessageSecurityMode.SignAndEncrypt,
                sendChain: true).ConfigureAwait(false);

            Assert.That(result.Error, Is.Not.Null, "the channel opened with an ECC client certificate");
        }

        /// <summary>
        /// A client that sent Hello2 does not open the channel when the server
        /// answers with a classic Acknowledge: the connection was not negotiated
        /// with Hello2, which the SecurityPolicy needs.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ClientRejectsAClassicAcknowledgeAfterHello2Async()
        {
            using CertificateSet server = CertificateSet.Create("server", 0);
            using CertificateSet client = CertificateSet.Create("client", 0);
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();

            var tcpListener = new TcpListener(IPAddress.Loopback, 0);
            tcpListener.Start();
            using var stop = new CancellationTokenSource();
            var received = new List<uint>();

            // answers every Hello2 with a classic Acknowledge and records
            // what the client sends after it.
            Task fakeServer = Task.Run(async () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        using TcpClient connection = await tcpListener
                            .AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                        NetworkStream stream = connection.GetStream();
                        try
                        {
                            uint messageType = await ReadMessageTypeAsync(stream, stop.Token).ConfigureAwait(false);
                            lock (received)
                            {
                                received.Add(messageType);
                            }

                            byte[] acknowledge = new byte[28];
                            BinaryPrimitives.WriteUInt32LittleEndian(acknowledge, TcpMessageType.Acknowledge);
                            BinaryPrimitives.WriteUInt32LittleEndian(acknowledge.AsSpan(4), 28);
                            BinaryPrimitives.WriteUInt32LittleEndian(acknowledge.AsSpan(8), 0);
                            BinaryPrimitives.WriteUInt32LittleEndian(acknowledge.AsSpan(12), 32768);
                            BinaryPrimitives.WriteUInt32LittleEndian(acknowledge.AsSpan(16), 32768);
                            BinaryPrimitives.WriteUInt32LittleEndian(acknowledge.AsSpan(20), 4 * 64 * 1024);
                            BinaryPrimitives.WriteUInt32LittleEndian(acknowledge.AsSpan(24), 16);
                            await stream.WriteAsync(acknowledge, stop.Token).ConfigureAwait(false);

                            messageType = await ReadMessageTypeAsync(stream, stop.Token).ConfigureAwait(false);
                            lock (received)
                            {
                                received.Add(messageType);
                            }
                        }
                        catch (Exception e) when (e is System.IO.IOException or System.IO.EndOfStreamException)
                        {
                            // the client closed the connection.
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });

            try
            {
                Uri endpointUrl = new($"opc.tcp://127.0.0.1:{((IPEndPoint)tcpListener.LocalEndpoint).Port}");
                var endpoint = new EndpointDescription
                {
                    EndpointUrl = endpointUrl.ToString(),
                    SecurityMode = MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicyUri = kPolicyUri,
                    TransportProfileUri = Profiles.UaTcpTransport,
                    ServerCertificate = server.Leaf.RawData.ToByteString()
                };
                EndpointConfiguration configuration = EndpointConfiguration.Create();
                configuration.OperationTimeout = 5000;
                configuration.MaxMessageSize = 4 * 64 * 1024;
                configuration.ChannelLifetime = 60000;
                configuration.SecurityTokenLifetime = 60000;
                var validator = new Mock<ICertificateValidatorEx>();
                validator
                    .Setup(v => v.ValidateAsync(
                        It.IsAny<Certificate>(),
                        It.IsAny<TrustListIdentifier?>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(Task.FromResult(CertificateValidationResult.Success));
                validator
                    .Setup(v => v.ValidateAsync(
                        It.IsAny<CertificateCollection>(),
                        It.IsAny<TrustListIdentifier?>(),
                        It.IsAny<Opc.Ua.Security.Certificates.CertificateValidationOptions?>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(Task.FromResult(CertificateValidationResult.Success));
                using var clientChain = new CertificateCollection();
                clientChain.Add(client.Leaf);

                using var channel = new UaSCUaBinaryTransportChannel(
                    new TcpByteTransportFactory(telemetry),
                    telemetry)
                {
                    OperationTimeout = 5000
                };

                Assert.That(
                    async () => await channel.OpenAsync(
                        endpointUrl,
                        new TransportChannelSettings
                        {
                            Description = endpoint,
                            Configuration = configuration,
                            // the channel disposes the certificates of its settings.
                            ClientCertificate = client.Leaf.AddRef(),
                            ClientCertificateChain = clientChain.AddRef(),
                            ServerCertificate = server.Leaf.AddRef(),
                            CertificateValidator = validator.Object,
                            NamespaceUris = new NamespaceTable(),
                            Factory = EncodeableFactory.Create()
                        },
                        CancellationToken.None).ConfigureAwait(false),
                    Throws.InstanceOf<ServiceResultException>());
            }
            finally
            {
                stop.Cancel();
                tcpListener.Stop();
                await fakeServer.ConfigureAwait(false);
            }

            lock (received)
            {
                Assert.That(received, Does.Contain(TcpMessageType.Hello2));
                Assert.That(
                    received.Where(type => (type & TcpMessageType.MessageTypeMask) == TcpMessageType.Open),
                    Is.Empty,
                    "the client sent OpenSecureChannel after a classic Acknowledge");
            }
        }

        /// <summary>
        /// Reads one message of the connection protocol and returns its type.
        /// </summary>
        private static async Task<uint> ReadMessageTypeAsync(NetworkStream stream, CancellationToken ct)
        {
            byte[] header = new byte[8];
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            byte[] body = new byte[size - 8];
            await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
            return BinaryPrimitives.ReadUInt32LittleEndian(header);
        }

        private static async Task<OpenResult> OpenAsync(
            CertificateSet server,
            CertificateSet client,
            int bufferSize,
            MessageSecurityMode mode,
            bool sendChain)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var serverIssuers = new CertificateCollection();
            // the collections hold their own handles on the certificates.
            using var clientChain = new CertificateCollection();
            clientChain.Add(client.Leaf);
            // without SendCertificateChain the certificate registry of a server has
            // no issuers in its entries and a client has only its certificate in the chain.
            if (sendChain)
            {
                foreach (Certificate authority in Enumerable.Reverse(server.Authorities))
                {
                    serverIssuers.Add(authority);
                }
                foreach (Certificate authority in Enumerable.Reverse(client.Authorities))
                {
                    clientChain.Add(authority);
                }
            }

            Uri endpointUrl = new($"opc.tcp://127.0.0.1:{GetFreeTcpPort()}");
            var endpoint = new EndpointDescription
            {
                EndpointUrl = endpointUrl.ToString(),
                SecurityMode = mode,
                SecurityPolicyUri = kPolicyUri,
                TransportProfileUri = Profiles.UaTcpTransport,
                ServerCertificate = server.Leaf.RawData.ToByteString()
            };
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 10000;
            configuration.MaxMessageSize = 4 * 64 * 1024;
            configuration.MaxBufferSize = bufferSize;
            configuration.ChannelLifetime = 60000;
            configuration.SecurityTokenLifetime = 60000;
            var certificateRegistry = new Mock<ICertificateRegistry>();
            certificateRegistry.SetupGet(r => r.SendCertificateChain).Returns(sendChain);
            certificateRegistry
                .Setup(r => r.AcquireApplicationCertificateBySecurityPolicy(kPolicyUri))
                .Returns(() => new CertificateEntry(
                    server.Leaf,
                    serverIssuers,
                    ObjectTypeIds.PqcMlDsaApplicationCertificateType));
            var validator = new Mock<ICertificateValidatorEx>();
            validator
                .Setup(v => v.ValidateAsync(
                    It.IsAny<Certificate>(),
                    It.IsAny<TrustListIdentifier?>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(CertificateValidationResult.Success));
            validator
                .Setup(v => v.ValidateAsync(
                    It.IsAny<CertificateCollection>(),
                    It.IsAny<TrustListIdentifier?>(),
                    It.IsAny<Opc.Ua.Security.Certificates.CertificateValidationOptions?>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.FromResult(CertificateValidationResult.Success));

            var result = new OpenResult();
            await using var listener = new TcpTransportListener(telemetry);
            await listener.OpenAsync(
                endpointUrl,
                new TransportListenerSettings
                {
                    Descriptions = new List<EndpointDescription> { endpoint },
                    Configuration = configuration,
                    ServerCertificates = certificateRegistry.Object,
                    CertificateValidator = validator.Object,
                    NamespaceUris = new NamespaceTable(),
                    Factory = EncodeableFactory.Create(),
                    MaxChannelCount = 10
                },
                new Mock<ITransportListenerCallback>().Object,
                CancellationToken.None).ConfigureAwait(false);

            try
            {
                using var channel = new UaSCUaBinaryTransportChannel(
                    new RecordingByteTransportFactory(new TcpByteTransportFactory(telemetry), result),
                    telemetry)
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
                            Configuration = configuration,
                            // the channel disposes the certificates of its settings.
                            ClientCertificate = client.Leaf.AddRef(),
                            ClientCertificateChain = clientChain.AddRef(),
                            ServerCertificate = server.Leaf.AddRef(),
                            CertificateValidator = validator.Object,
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
        /// An application certificate with a ML-DSA key and the CA
        /// certificates that issued it, the root CA first.
        /// </summary>
        private sealed class CertificateSet : IDisposable
        {
            public CertificateSet(Certificate leaf, Certificate[] authorities)
            {
                Leaf = leaf;
                Authorities = authorities;
            }

            public Certificate Leaf { get; }

            public Certificate[] Authorities { get; }

            /// <summary>
            /// The length of the certificate followed by all its CA certificates.
            /// </summary>
            public int ChainLength => Leaf.RawData.Length + Authorities.Sum(a => a.RawData.Length);

            public static CertificateSet Create(
                string name,
                int authorityLevels,
                MLDsaParameterSet parameterSet = MLDsaParameterSet.MLDsa65)
            {
                var authorities = new List<Certificate>();
                for (int level = 0; level < authorityLevels; level++)
                {
                    ICertificateBuilder builder = s_certificateFactory
                        .CreateCertificate(
                            $"CN=PQC Test {(level == 0 ? "Root" : "Intermediate")} CA {name}, O=OPC Foundation")
                        .SetCAConstraint(authorityLevels - level - 1);
                    authorities.Add(level == 0
                        ? builder.SetMLDsaParameterSet(parameterSet).CreateForMLDsa()
                        : builder
                            .SetIssuer(authorities[level - 1])
                            .SetMLDsaParameterSet(parameterSet)
                            .CreateForMLDsa());
                }

                ICertificateBuilder leafBuilder = s_certificateFactory.CreateApplicationCertificate(
                    $"urn:localhost:OPCFoundation:PqcTest:{name}",
                    name,
                    $"CN=PQC Test {name}, O=OPC Foundation",
                    ["localhost", "127.0.0.1"]);
                Certificate leaf = authorities.Count == 0
                    ? leafBuilder.SetMLDsaParameterSet(parameterSet).CreateForMLDsa()
                    : leafBuilder
                        .SetIssuer(authorities[^1])
                        .SetMLDsaParameterSet(parameterSet)
                        .CreateForMLDsa();
                return new CertificateSet(leaf, [.. authorities]);
            }

            public void Dispose()
            {
                Leaf.Dispose();
                foreach (Certificate authority in Authorities)
                {
                    authority.Dispose();
                }
            }
        }

        /// <summary>
        /// What the client observed on the wire while it opened the channel.
        /// </summary>
        private sealed class OpenResult
        {
            public ServiceResultException? Error { get; set; }

            /// <summary>
            /// The type of the first message the client sent and received.
            /// </summary>
            public uint? FirstSentMessageType { get; set; }

            /// <inheritdoc cref="FirstSentMessageType"/>
            public uint? FirstReceivedMessageType { get; set; }

            /// <summary>
            /// The first OpenSecureChannel message the client sent.
            /// </summary>
            public OpenSecureChannelMessage? Request { get; set; }

            /// <summary>
            /// The first OpenSecureChannel message the client received.
            /// </summary>
            public OpenSecureChannelMessage? Response { get; set; }
        }

        /// <summary>
        /// The sizes in the header of an OpenSecureChannel message chunk.
        /// </summary>
        private sealed record OpenSecureChannelMessage(
            int Size,
            bool IsFinalChunk,
            string SecurityPolicyUri,
            int SenderCertificateLength)
        {
            /// <summary>
            /// Parses the message header and the asymmetric security header of
            /// a chunk, or returns null if it is not an OpenSecureChannel chunk.
            /// </summary>
            public static OpenSecureChannelMessage? TryParse(ReadOnlySpan<byte> chunk)
            {
                if (chunk.Length < 20 || chunk[0] != (byte)'O' || chunk[1] != (byte)'P' || chunk[2] != (byte)'N')
                {
                    return null;
                }

                int size = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
                // MessageType (3), IsFinal (1), MessageSize (4), SecureChannelId (4).
                int position = 12;
                int policyLength = BinaryPrimitives.ReadInt32LittleEndian(chunk[position..]);
                position += 4;
                string policy = Encoding.UTF8.GetString(chunk.Slice(position, Math.Max(policyLength, 0)).ToArray());
                position += Math.Max(policyLength, 0);
                int certificateLength = BinaryPrimitives.ReadInt32LittleEndian(chunk[position..]);
                return new OpenSecureChannelMessage(size, chunk[3] == (byte)'F', policy, certificateLength);
            }
        }

        /// <summary>
        /// Creates TCP transports that record the OpenSecureChannel messages.
        /// </summary>
        private sealed class RecordingByteTransportFactory : IUaSCByteTransportFactory
        {
            public RecordingByteTransportFactory(IUaSCByteTransportFactory inner, OpenResult result)
            {
                m_inner = inner;
                m_result = result;
            }

            public string Implementation => m_inner.Implementation;

            public IUaSCByteTransport Create(
                BufferManager bufferManager,
                int receiveBufferSize,
                ITelemetryContext telemetry)
            {
                return new RecordingByteTransport(
                    m_inner.Create(bufferManager, receiveBufferSize, telemetry),
                    m_result);
            }

            private readonly IUaSCByteTransportFactory m_inner;
            private readonly OpenResult m_result;
        }

        /// <summary>
        /// Forwards to a transport and records the first OpenSecureChannel
        /// message in each direction.
        /// </summary>
        private sealed class RecordingByteTransport : IUaSCByteTransport, IUaSCByteTransportLimits, IDisposable
        {
            public RecordingByteTransport(IUaSCByteTransport inner, OpenResult result)
            {
                m_inner = inner;
                m_result = result;
            }

            public EndPoint? LocalEndpoint => m_inner.LocalEndpoint;

            public EndPoint? RemoteEndpoint => m_inner.RemoteEndpoint;

            public TransportChannelFeatures Features => m_inner.Features;

            public string Implementation => m_inner.Implementation;

            public ValueTask ConnectAsync(Uri url, CancellationToken ct)
            {
                return m_inner.ConnectAsync(url, ct);
            }

            public ValueTask SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
            {
                m_result.FirstSentMessageType ??= BinaryPrimitives.ReadUInt32LittleEndian(chunk.Span);
                m_result.Request ??= OpenSecureChannelMessage.TryParse(chunk.Span);
                return m_inner.SendChunkAsync(chunk, ct);
            }

            public ValueTask SendChunkAsync(BufferCollection buffers, CancellationToken ct)
            {
                foreach (ArraySegment<byte> buffer in buffers)
                {
                    m_result.FirstSentMessageType ??= BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                    m_result.Request ??= OpenSecureChannelMessage.TryParse(buffer);
                }
                return m_inner.SendChunkAsync(buffers, ct);
            }

            public async ValueTask<ArraySegment<byte>> ReceiveChunkAsync(CancellationToken ct)
            {
                ArraySegment<byte> chunk = await m_inner.ReceiveChunkAsync(ct).ConfigureAwait(false);
                if (chunk.Count >= 4)
                {
                    m_result.FirstReceivedMessageType ??= BinaryPrimitives.ReadUInt32LittleEndian(chunk);
                }
                m_result.Response ??= OpenSecureChannelMessage.TryParse(chunk);
                return chunk;
            }

            public void Close()
            {
                m_inner.Close();
            }

            public void Dispose()
            {
                (m_inner as IDisposable)?.Dispose();
            }

            void IUaSCByteTransportLimits.SetReceiveBufferSize(int receiveBufferSize)
            {
                (m_inner as IUaSCByteTransportLimits)?.SetReceiveBufferSize(receiveBufferSize);
            }

            private readonly IUaSCByteTransport m_inner;
            private readonly OpenResult m_result;
        }
    }
}
