// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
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
    /// The encrypted part of an OpenSecureChannel message is limited to what
    /// a valid message needs, checked before the private key is used.
    /// </summary>
    [TestFixture]
    [Category("TcpTransport")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class OpenSecureChannelSizeTests
    {
        private static readonly ICertificateFactory s_certificateFactory = DefaultCertificateFactory.Instance;

        private const int kMaxChunkSize = ushort.MaxValue;

        [Test]
        [CancelAfter(60000)]
        public async Task ServerRejectsRequestThatFillsTheChunkBeforeDecryptingAsync(
            [Values(
                SecurityPolicies.Basic128Rsa15,
                SecurityPolicies.Basic256Sha256,
                SecurityPolicies.Aes256_Sha256_RsaPss)] string securityPolicyUri,
            [Values(2048, 4096)] int keySize)
        {
            if (keySize > SecurityPolicies.Default.GetInfo(securityPolicyUri)!.MaxAsymmetricKeyLength)
            {
                Assert.Ignore("The policy does not allow the key size.");
                return;
            }

            await using var server = new Server(securityPolicyUri, keySize);
            await server.StartAsync().ConfigureAwait(false);

            byte[] answer = await server.ExchangeAsync(
                server.CreateRepeatedBlockMessage(kMaxChunkSize),
                TestContext.CurrentContext.CancellationToken).ConfigureAwait(false);

            AssertSecurityChecksFailed(answer);
            Assert.That(server.DecryptCount, Is.Zero, "the private key was used for an oversized message");
        }

        [Test]
        [CancelAfter(60000)]
        public async Task ServerAcceptsRequestWithLongAuditEntryIdAsync(
            [Values(
                SecurityPolicies.Basic128Rsa15,
                SecurityPolicies.Basic256Sha256,
                SecurityPolicies.Aes256_Sha256_RsaPss)] string securityPolicyUri,
            [Values(2048, 4096)] int keySize,
            [Values(0, 1024)] int auditEntryIdLength)
        {
            if (keySize > SecurityPolicies.Default.GetInfo(securityPolicyUri)!.MaxAsymmetricKeyLength)
            {
                Assert.Ignore("The policy does not allow the key size.");
                return;
            }

            await using var server = new Server(securityPolicyUri, keySize);
            await server.StartAsync().ConfigureAwait(false);

            byte[] answer = await server.ExchangeAsync(
                server.CreateRequest(auditEntryIdLength),
                TestContext.CurrentContext.CancellationToken).ConfigureAwait(false);

            Assert.That(GetMessageType(answer), Is.EqualTo("OPN"));
            // a ServiceFault is sent as an OPN message too.
            IServiceResponse response = server.DecodeResponse(answer);
            Assert.That(
                response,
                Is.InstanceOf<OpenSecureChannelResponse>(),
                $"{response.ResponseHeader.ServiceResult}");
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(server.DecryptCount, Is.GreaterThan(0));
        }

        /// <summary>
        /// A well-formed, correctly signed request is still refused when it
        /// needs more blocks than the limit.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ServerRejectsSignedRequestAboveTheLimitBeforeDecryptingAsync()
        {
            await using var server = new Server(SecurityPolicies.Basic256Sha256, 2048);
            await server.StartAsync().ConfigureAwait(false);

            byte[] answer = await server.ExchangeAsync(
                server.CreateRequest(4096),
                TestContext.CurrentContext.CancellationToken).ConfigureAwait(false);

            AssertSecurityChecksFailed(answer);
            Assert.That(server.DecryptCount, Is.Zero);
        }

        [Test]
        [CancelAfter(60000)]
        public async Task ClientRejectsResponseThatFillsTheChunkBeforeDecryptingAsync()
        {
            using var peer = new ClientPeer(SecurityPolicies.Basic256Sha256, 2048);
            using UaSCUaBinaryTransportChannel channel = peer.CreateChannel();
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;

            Task answer = peer.AnswerAsync(_ => peer.CreateRepeatedBlockMessage(kMaxChunkSize), ct);

            Assert.That(
                async () => await peer.OpenAsync(channel, ct).ConfigureAwait(false),
                Throws.InstanceOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo((StatusCode)StatusCodes.BadSecurityChecksFailed));
            peer.Release();
            await answer.ConfigureAwait(false);
            Assert.That(peer.DecryptCount, Is.Zero, "the private key was used for an oversized message");
        }

        /// <summary>
        /// A client allows more optional fields than a server, because a
        /// response can carry diagnostics.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ClientAcceptsResponseWithLongDiagnosticsAsync(
            [Values(
                SecurityPolicies.Basic256Sha256,
                SecurityPolicies.Aes256_Sha256_RsaPss)] string securityPolicyUri,
            [Values(2048, 4096)] int keySize)
        {
            using var peer = new ClientPeer(securityPolicyUri, keySize);
            using UaSCUaBinaryTransportChannel channel = peer.CreateChannel();
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;

            Task answer = peer.AnswerAsync(request => peer.CreateResponse(request, 8192), ct);

            await peer.OpenAsync(channel, ct).ConfigureAwait(false);
            Assert.That(peer.DecryptCount, Is.GreaterThan(0));
            await channel.CloseAsync(ct).ConfigureAwait(false);
            peer.Release();
            await answer.ConfigureAwait(false);
        }

        /// <summary>
        /// The limit in blocks depends on the signature size of the sender and
        /// the block size of the receiver, so the keys differ in size.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ServerLimitsRequestToTheBlocksItsContentNeedsAsync(
            [Values(
                SecurityPolicies.Basic256Sha256,
                SecurityPolicies.Aes256_Sha256_RsaPss)] string securityPolicyUri,
            [Values(2048, 4096)] int serverKeySize,
            [Values(2048, 4096)] int clientKeySize,
            [Values(0, 1)] int extraBlocks)
        {
            await using var server = new Server(securityPolicyUri, serverKeySize, clientKeySize);
            await server.StartAsync().ConfigureAwait(false);

            byte[] answer = await server.ExchangeAsync(
                server.CreateRequestAtLimit(1024, extraBlocks),
                TestContext.CurrentContext.CancellationToken).ConfigureAwait(false);

            if (extraBlocks > 0)
            {
                AssertSecurityChecksFailed(answer);
                Assert.That(server.DecryptCount, Is.Zero);
                return;
            }
            Assert.That(GetMessageType(answer), Is.EqualTo("OPN"));
            Assert.That(server.DecodeResponse(answer), Is.InstanceOf<OpenSecureChannelResponse>());
        }

        /// <summary>
        /// The same boundary for the response a client receives.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ClientLimitsResponseToTheBlocksItsContentNeedsAsync(
            [Values(
                SecurityPolicies.Basic256Sha256,
                SecurityPolicies.Aes256_Sha256_RsaPss)] string securityPolicyUri,
            [Values(2048, 4096)] int serverKeySize,
            [Values(2048, 4096)] int clientKeySize,
            [Values(0, 1)] int extraBlocks)
        {
            using var peer = new ClientPeer(securityPolicyUri, serverKeySize, clientKeySize);
            using UaSCUaBinaryTransportChannel channel = peer.CreateChannel();
            CancellationToken ct = TestContext.CurrentContext.CancellationToken;

            Task answer = peer.AnswerAsync(
                request => peer.CreateResponseAtLimit(request, 8192, extraBlocks), ct);

            if (extraBlocks > 0)
            {
                Assert.That(
                    async () => await peer.OpenAsync(channel, ct).ConfigureAwait(false),
                    Throws.InstanceOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo((StatusCode)StatusCodes.BadSecurityChecksFailed));
                Assert.That(peer.DecryptCount, Is.Zero);
            }
            else
            {
                await peer.OpenAsync(channel, ct).ConfigureAwait(false);
                Assert.That(peer.DecryptCount, Is.GreaterThan(0));
                await channel.CloseAsync(ct).ConfigureAwait(false);
            }
            peer.Release();
            await answer.ConfigureAwait(false);
        }

        /// <summary>
        /// Returns the length of the string that makes a message fill the
        /// allowed number of blocks, plus <paramref name="extraBlocks"/>.
        /// </summary>
        private static int GetFillLength(
            string securityPolicyUri,
            Certificate sender,
            Certificate receiver,
            int bodyLengthWithoutString,
            int optionalFieldsSize,
            int extraBlocks)
        {
            using RSA signingKey = sender.GetRSAPublicKey()!;
            using RSA encryptingKey = receiver.GetRSAPublicKey()!;
            GetPadding(securityPolicyUri, out int overhead);
            int plainBlock = (encryptingKey.KeySize / 8) - overhead;
            int nonceLength = SecurityPolicies.Default.GetInfo(securityPolicyUri)!.SecureChannelNonceLength;

            // the sequence header, the padding size fields and the signature.
            int framing = 8 + (encryptingKey.KeySize > 2048 ? 2 : 1) + (signingKey.KeySize / 8);
            // 256 bytes are allowed for the fixed fields besides the nonce.
            int maxPlainText = framing + 256 + nonceLength + optionalFieldsSize;
            int maxBlocks = (maxPlainText + plainBlock - 1) / plainBlock;
            return ((maxBlocks + extraBlocks) * plainBlock) - framing - bodyLengthWithoutString;
        }

        private static void AssertSecurityChecksFailed(byte[] answer)
        {
            Assert.That(GetMessageType(answer), Is.EqualTo("ERR"));
            Assert.That(
                BinaryPrimitives.ReadUInt32LittleEndian(answer.AsSpan(8)),
                Is.EqualTo((uint)StatusCodes.BadSecurityChecksFailed));
        }

        private static string GetMessageType(byte[] message)
        {
            return Encoding.ASCII.GetString(message, 0, 3);
        }

        private static byte[] CreateRepeatedBlockMessage(
            string securityPolicyUri,
            Certificate sender,
            Certificate receiver,
            int maxChunkSize)
        {
            using RSA key = receiver.GetRSAPublicKey()!;
            RSAEncryptionPadding padding = GetPadding(securityPolicyUri, out int overhead);
            byte[] block = key.Encrypt(new byte[(key.KeySize / 8) - overhead], padding);
            int headerSize = CreateHeader(securityPolicyUri, sender, receiver, 0, 0).Length;
            int count = (maxChunkSize - headerSize) / block.Length;
            using var message = new MemoryStream();
            byte[] header = CreateHeader(
                securityPolicyUri, sender, receiver, 0, headerSize + (count * block.Length));
            message.Write(header, 0, header.Length);
            for (int ii = 0; ii < count; ii++)
            {
                message.Write(block, 0, block.Length);
            }
            return message.ToArray();
        }

        /// <summary>
        /// Signs and encrypts an encoded OpenSecureChannel message.
        /// </summary>
        private static byte[] CreateSignedMessage(
            string securityPolicyUri,
            Certificate sender,
            Certificate receiver,
            uint channelId,
            uint requestId,
            byte[] body)
        {
            using RSA signingKey = sender.GetRSAPrivateKey()!;
            using RSA encryptingKey = receiver.GetRSAPublicKey()!;
            RSAEncryptionPadding padding = GetPadding(securityPolicyUri, out int overhead);
            int cipherBlock = encryptingKey.KeySize / 8;
            int plainBlock = cipherBlock - overhead;
            int sizeFields = encryptingKey.KeySize > 2048 ? 2 : 1;
            int signatureSize = signingKey.KeySize / 8;
            int unpadded = 8 + body.Length + sizeFields + signatureSize;
            int blocks = (unpadded + plainBlock - 1) / plainBlock;
            int paddingCount = (blocks * plainBlock) - unpadded;
            int headerSize = CreateHeader(securityPolicyUri, sender, receiver, channelId, 0).Length;

            using var plain = new MemoryStream();
            using var writer = new BinaryWriter(plain);
            writer.Write(CreateHeader(
                securityPolicyUri,
                sender,
                receiver,
                channelId,
                headerSize + (blocks * cipherBlock)));
            writer.Write(1u);
            writer.Write(requestId);
            writer.Write(body);
            for (int ii = 0; ii <= paddingCount; ii++)
            {
                writer.Write((byte)paddingCount);
            }
            if (sizeFields == 2)
            {
                writer.Write((byte)(paddingCount >> 8));
            }
            writer.Flush();
            writer.Write(signingKey.SignData(
                plain.ToArray(),
                securityPolicyUri == SecurityPolicies.Basic128Rsa15
                    ? HashAlgorithmName.SHA1
                    : HashAlgorithmName.SHA256,
                securityPolicyUri == SecurityPolicies.Aes256_Sha256_RsaPss
                    ? RSASignaturePadding.Pss
                    : RSASignaturePadding.Pkcs1));
            writer.Flush();

            byte[] plainText = plain.ToArray();
            using var message = new MemoryStream();
            message.Write(plainText, 0, headerSize);
            byte[] input = new byte[plainBlock];
            for (int ii = 0; ii < blocks; ii++)
            {
                Array.Copy(plainText, headerSize + (ii * plainBlock), input, 0, plainBlock);
                message.Write(encryptingKey.Encrypt(input, padding), 0, cipherBlock);
            }
            return message.ToArray();
        }

        /// <summary>
        /// Returns the plain text of an OpenSecureChannel message: the sequence
        /// header, the body, the padding and the signature, which is not verified.
        /// </summary>
        private static byte[] DecryptMessage(string securityPolicyUri, Certificate receiver, byte[] message)
        {
            // the policy URI, the sender certificate and the receiver thumbprint.
            int offset = 12;
            for (int ii = 0; ii < 3; ii++)
            {
                offset += 4 + BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(offset));
            }

            using RSA key = receiver.GetRSAPrivateKey()!;
            RSAEncryptionPadding padding = GetPadding(securityPolicyUri, out _);
            int blockSize = key.KeySize / 8;
            using var plain = new MemoryStream();
            for (; offset < message.Length; offset += blockSize)
            {
                byte[] block = key.Decrypt(message.AsSpan(offset, blockSize).ToArray(), padding);
                plain.Write(block, 0, block.Length);
            }
            return plain.ToArray();
        }

        private static byte[] CreateHeader(
            string securityPolicyUri,
            Certificate sender,
            Certificate receiver,
            uint channelId,
            int messageSize)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            byte[] uri = Encoding.UTF8.GetBytes(securityPolicyUri);
            byte[] thumbprint = CoreUtils.FromHexString(receiver.Thumbprint);
            writer.Write(Encoding.ASCII.GetBytes("OPNF"));
            writer.Write(messageSize);
            writer.Write(channelId);
            writer.Write(uri.Length);
            writer.Write(uri);
            writer.Write(sender.RawData.Length);
            writer.Write(sender.RawData);
            writer.Write(thumbprint.Length);
            writer.Write(thumbprint);
            writer.Flush();
            return stream.ToArray();
        }

        private static RSAEncryptionPadding GetPadding(string securityPolicyUri, out int overhead)
        {
            switch (securityPolicyUri)
            {
                case SecurityPolicies.Basic128Rsa15:
                    overhead = 11;
                    return RSAEncryptionPadding.Pkcs1;
                case SecurityPolicies.Aes256_Sha256_RsaPss:
                    overhead = 66;
                    return RSAEncryptionPadding.OaepSHA256;
                default:
                    overhead = 42;
                    return RSAEncryptionPadding.OaepSHA1;
            }
        }

        private static async Task<byte[]> ReadMessageAsync(NetworkStream stream)
        {
            byte[] header = await ReadBytesAsync(stream, 8).ConfigureAwait(false);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            byte[] body = await ReadBytesAsync(stream, size - header.Length).ConfigureAwait(false);
            byte[] message = new byte[size];
            header.CopyTo(message, 0);
            body.CopyTo(message, header.Length);
            return message;
        }

        private static async Task<byte[]> ReadBytesAsync(NetworkStream stream, int count)
        {
            byte[] buffer = new byte[count];
            int read = 0;
            while (read < count)
            {
#pragma warning disable CA1835 // the Memory overload is not available on .NET Framework
                int received = await stream.ReadAsync(buffer, read, count - read).ConfigureAwait(false);
#pragma warning restore CA1835
                if (received == 0)
                {
                    throw new EndOfStreamException();
                }
                read += received;
            }
            return buffer;
        }

        private static async Task WriteAsync(NetworkStream stream, byte[] message)
        {
#pragma warning disable CA1835 // the Memory overload is not available on .NET Framework
            await stream.WriteAsync(message, 0, message.Length).ConfigureAwait(false);
#pragma warning restore CA1835
        }

        private static Certificate CreateCertificate(string subject, int keySize)
        {
            return s_certificateFactory.CreateCertificate(subject).SetRSAKeySize((ushort)keySize).CreateForRSA();
        }

        private static EndpointConfiguration CreateConfiguration()
        {
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 10000;
            configuration.MaxMessageSize = 64 * 1024;
            configuration.MaxBufferSize = kMaxChunkSize;
            configuration.ChannelLifetime = 60000;
            configuration.SecurityTokenLifetime = 60000;
            return configuration;
        }

        private static EndpointDescription CreateEndpoint(Uri url, string securityPolicyUri, Certificate certificate)
        {
            return new EndpointDescription
            {
                EndpointUrl = url.ToString(),
                SecurityMode = MessageSecurityMode.SignAndEncrypt,
                SecurityPolicyUri = securityPolicyUri,
                TransportProfileUri = Profiles.UaTcpTransport,
                ServerCertificate = certificate.RawData.ToByteString()
            };
        }

        private static ICertificateValidatorEx CreateValidator()
        {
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
            return validator.Object;
        }

        /// <summary>
        /// A listener whose private key counts its decryptions, and the raw
        /// messages a client sends to it.
        /// </summary>
        private sealed class Server : IAsyncDisposable
        {
            public Server(string securityPolicyUri, int keySize)
                : this(securityPolicyUri, keySize, keySize)
            {
            }

            public Server(string securityPolicyUri, int serverKeySize, int clientKeySize)
            {
                m_telemetry = NUnitTelemetryContext.Create();
                m_securityPolicyUri = securityPolicyUri;
                m_certificate = CreateCertificate("CN=server", serverKeySize);
                m_clientCertificate = CreateCertificate("CN=client", clientKeySize);
                m_key = new CountingRsa(m_certificate.GetRSAPrivateKey()!);
                m_countingCertificate = m_certificate.CopyWithDetachedPrivateKey(m_key, ownsPrivateKey: false);
                m_listener = new TcpTransportListener(m_telemetry);
                m_url = new Uri($"opc.tcp://127.0.0.1:{GetFreeTcpPort()}");
            }

            public int DecryptCount => m_key.DecryptCount;

            public async Task StartAsync()
            {
                var registry = new Mock<ICertificateRegistry>();
                registry.SetupGet(r => r.SendCertificateChain).Returns(false);
                registry
                    .Setup(r => r.AcquireApplicationCertificateBySecurityPolicy(m_securityPolicyUri))
                    .Returns(() => new CertificateEntry(
                        m_countingCertificate, m_chain, ObjectTypeIds.RsaSha256ApplicationCertificateType));
                await m_listener.OpenAsync(
                    m_url,
                    new TransportListenerSettings
                    {
                        Descriptions = new List<EndpointDescription>
                        {
                            CreateEndpoint(m_url, m_securityPolicyUri, m_certificate)
                        },
                        Configuration = CreateConfiguration(),
                        ServerCertificates = registry.Object,
                        CertificateValidator = CreateValidator(),
                        NamespaceUris = new NamespaceTable(),
                        Factory = EncodeableFactory.Create(),
                        MaxChannelCount = 10,
                        MaxTransportErrorDelay = TimeSpan.Zero
                    },
                    new Mock<ITransportListenerCallback>().Object,
                    CancellationToken.None).ConfigureAwait(false);
            }

            /// <summary>
            /// Opens a connection, sends one OpenSecureChannel message and
            /// returns the answer.
            /// </summary>
            public async Task<byte[]> ExchangeAsync(byte[] message, CancellationToken ct)
            {
                using var client = new TcpClient();
                // NetworkStream does not observe a token on .NET Framework.
                using CancellationTokenRegistration registration = ct.Register(client.Dispose);
                await client.ConnectAsync(IPAddress.Loopback, m_url.Port).ConfigureAwait(false);
                NetworkStream stream = client.GetStream();
                byte[] url = Encoding.UTF8.GetBytes(m_url.ToString());
                using (var hello = new MemoryStream())
                using (var writer = new BinaryWriter(hello))
                {
                    writer.Write(Encoding.ASCII.GetBytes("HELF"));
                    writer.Write(32 + url.Length);
                    writer.Write(0);
                    writer.Write(kMaxChunkSize);
                    writer.Write(kMaxChunkSize);
                    writer.Write(0);
                    writer.Write(0);
                    writer.Write(url.Length);
                    writer.Write(url);
                    await WriteAsync(stream, hello.ToArray()).ConfigureAwait(false);
                }
                byte[] acknowledge = await ReadMessageAsync(stream).ConfigureAwait(false);
                Assert.That(GetMessageType(acknowledge), Is.EqualTo("ACK"));

                await WriteAsync(stream, message).ConfigureAwait(false);
                return await ReadMessageAsync(stream).ConfigureAwait(false);
            }

            /// <summary>
            /// A message of valid cipher text blocks without a valid signature.
            /// </summary>
            public byte[] CreateRepeatedBlockMessage(int maxChunkSize)
            {
                return OpenSecureChannelSizeTests.CreateRepeatedBlockMessage(
                    m_securityPolicyUri, m_clientCertificate, m_certificate, maxChunkSize);
            }

            /// <summary>
            /// A correctly signed and encrypted Issue request.
            /// </summary>
            public byte[] CreateRequest(int auditEntryIdLength)
            {
                return CreateSignedMessage(
                    m_securityPolicyUri, m_clientCertificate, m_certificate, 0, 1, EncodeRequest(auditEntryIdLength));
            }

            /// <summary>
            /// A valid request of the allowed number of blocks plus some.
            /// </summary>
            public byte[] CreateRequestAtLimit(int optionalFieldsSize, int extraBlocks)
            {
                return CreateRequest(GetFillLength(
                    m_securityPolicyUri,
                    m_clientCertificate,
                    m_certificate,
                    EncodeRequest(1).Length - 1,
                    optionalFieldsSize,
                    extraBlocks));
            }

            private byte[] EncodeRequest(int auditEntryIdLength)
            {
                SecurityPolicyInfo policy = SecurityPolicies.Default.GetInfo(m_securityPolicyUri)!;
                return BinaryEncoder.EncodeMessage(
                    new OpenSecureChannelRequest
                    {
                        RequestHeader = new RequestHeader
                        {
                            Timestamp = DateTime.UtcNow,
                            RequestHandle = 1,
                            AuditEntryId = new string('a', auditEntryIdLength)
                        },
                        RequestType = SecurityTokenRequestType.Issue,
                        SecurityMode = MessageSecurityMode.SignAndEncrypt,
                        ClientNonce = Nonce.CreateNonce(policy).Data!.ToByteString(),
                        RequestedLifetime = 60000
                    },
                    ServiceMessageContext.CreateEmpty(m_telemetry));
            }

            /// <summary>
            /// Decrypts and decodes the answer to an OpenSecureChannel request.
            /// </summary>
            public IServiceResponse DecodeResponse(byte[] message)
            {
                byte[] plainText = DecryptMessage(m_securityPolicyUri, m_clientCertificate, message);
                return BinaryDecoder.DecodeMessage<IServiceResponse>(
                    plainText.AsSpan(8).ToArray(),
                    ServiceMessageContext.Create(m_telemetry));
            }

            public async ValueTask DisposeAsync()
            {
                await m_listener.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                await m_listener.DisposeAsync().ConfigureAwait(false);
                m_countingCertificate.Dispose();
                m_key.Dispose();
                m_certificate.Dispose();
                m_clientCertificate.Dispose();
                m_chain.Dispose();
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

            private readonly ITelemetryContext m_telemetry;
            private readonly string m_securityPolicyUri;
            private readonly Certificate m_certificate;
            private readonly Certificate m_clientCertificate;
            private readonly Certificate m_countingCertificate;
            private readonly CertificateCollection m_chain = [];
            private readonly CountingRsa m_key;
            private readonly TcpTransportListener m_listener;
            private readonly Uri m_url;
        }

        /// <summary>
        /// A raw peer that answers the OpenSecureChannel request of a client
        /// channel whose private key counts its decryptions.
        /// </summary>
        private sealed class ClientPeer : IDisposable
        {
            public ClientPeer(string securityPolicyUri, int keySize)
                : this(securityPolicyUri, keySize, keySize)
            {
            }

            public ClientPeer(string securityPolicyUri, int serverKeySize, int clientKeySize)
            {
                m_telemetry = NUnitTelemetryContext.Create();
                m_securityPolicyUri = securityPolicyUri;
                m_serverCertificate = CreateCertificate("CN=server", serverKeySize);
                m_clientCertificate = CreateCertificate("CN=client", clientKeySize);
                m_clientKey = new CountingRsa(m_clientCertificate.GetRSAPrivateKey()!);
                m_countingClient = m_clientCertificate.CopyWithDetachedPrivateKey(m_clientKey, ownsPrivateKey: false);
                m_listener = new TcpListener(IPAddress.Loopback, 0);
                m_listener.Start();
                m_url = new Uri($"opc.tcp://127.0.0.1:{((IPEndPoint)m_listener.LocalEndpoint).Port}");
            }

            public int DecryptCount => m_clientKey.DecryptCount;

            public UaSCUaBinaryTransportChannel CreateChannel()
            {
                return new UaSCUaBinaryTransportChannel(new TcpByteTransportFactory(m_telemetry), m_telemetry)
                {
                    OperationTimeout = 10000
                };
            }

            public async Task OpenAsync(UaSCUaBinaryTransportChannel channel, CancellationToken ct)
            {
                await channel.OpenAsync(
                    m_url,
                    new TransportChannelSettings
                    {
                        Description = CreateEndpoint(m_url, m_securityPolicyUri, m_serverCertificate),
                        Configuration = CreateConfiguration(),
                        ClientCertificate = m_countingClient,
                        ClientCertificateChain = m_clientChain,
                        ServerCertificate = m_serverCertificate,
                        CertificateValidator = CreateValidator(),
                        NamespaceUris = new NamespaceTable(),
                        Factory = EncodeableFactory.Create()
                    },
                    ct).ConfigureAwait(false);
            }

            /// <summary>
            /// Accepts one connection, answers its OpenSecureChannel request and
            /// keeps the connection open until <see cref="Release"/>.
            /// </summary>
            public async Task AnswerAsync(Func<byte[], byte[]> createResponse, CancellationToken ct)
            {
                // The socket calls do not observe a token on .NET Framework.
                using CancellationTokenRegistration listening = ct.Register(m_listener.Stop);
#pragma warning disable CA2016 // the overload with a token is not available on .NET Framework
                using TcpClient peer = await m_listener.AcceptTcpClientAsync().ConfigureAwait(false);
#pragma warning restore CA2016
                using CancellationTokenRegistration connected = ct.Register(peer.Dispose);
                NetworkStream stream = peer.GetStream();
                await ReadMessageAsync(stream).ConfigureAwait(false);
                using (var acknowledge = new MemoryStream())
                using (var writer = new BinaryWriter(acknowledge))
                {
                    writer.Write(Encoding.ASCII.GetBytes("ACKF"));
                    writer.Write(28);
                    writer.Write(0);
                    writer.Write(kMaxChunkSize);
                    writer.Write(kMaxChunkSize);
                    writer.Write(0);
                    writer.Write(0);
                    await WriteAsync(stream, acknowledge.ToArray()).ConfigureAwait(false);
                }
                byte[] request = await ReadMessageAsync(stream).ConfigureAwait(false);
                await WriteAsync(stream, createResponse(request)).ConfigureAwait(false);
                await m_released.Task.ConfigureAwait(false);
            }

            public void Release()
            {
                m_released.TrySetResult(true);
            }

            /// <summary>
            /// A message of valid cipher text blocks without a valid signature.
            /// </summary>
            public byte[] CreateRepeatedBlockMessage(int maxChunkSize)
            {
                return OpenSecureChannelSizeTests.CreateRepeatedBlockMessage(
                    m_securityPolicyUri, m_serverCertificate, m_clientCertificate, maxChunkSize);
            }

            /// <summary>
            /// A correctly signed and encrypted response with diagnostics.
            /// </summary>
            public byte[] CreateResponse(byte[] request, int additionalInfoLength)
            {
                byte[] requestText = DecryptMessage(m_securityPolicyUri, m_serverCertificate, request);
                uint requestId = BinaryPrimitives.ReadUInt32LittleEndian(requestText.AsSpan(4));
                return CreateSignedMessage(
                    m_securityPolicyUri,
                    m_serverCertificate,
                    m_clientCertificate,
                    1,
                    requestId,
                    EncodeResponse(additionalInfoLength));
            }

            /// <summary>
            /// A valid response of the allowed number of blocks plus some.
            /// </summary>
            public byte[] CreateResponseAtLimit(byte[] request, int optionalFieldsSize, int extraBlocks)
            {
                return CreateResponse(request, GetFillLength(
                    m_securityPolicyUri,
                    m_serverCertificate,
                    m_clientCertificate,
                    EncodeResponse(1).Length - 1,
                    optionalFieldsSize,
                    extraBlocks));
            }

            private byte[] EncodeResponse(int additionalInfoLength)
            {
                SecurityPolicyInfo policy = SecurityPolicies.Default.GetInfo(m_securityPolicyUri)!;
                return BinaryEncoder.EncodeMessage(
                    new OpenSecureChannelResponse
                    {
                        ResponseHeader = new ResponseHeader
                        {
                            Timestamp = DateTime.UtcNow,
                            ServiceDiagnostics = new DiagnosticInfo
                            {
                                AdditionalInfo = new string('a', additionalInfoLength)
                            }
                        },
                        SecurityToken = new ChannelSecurityToken
                        {
                            ChannelId = 1,
                            TokenId = 1,
                            CreatedAt = DateTime.UtcNow,
                            RevisedLifetime = 60000
                        },
                        ServerNonce = Nonce.CreateNonce(policy).Data!.ToByteString()
                    },
                    ServiceMessageContext.CreateEmpty(m_telemetry));
            }

            public void Dispose()
            {
                Release();
                m_listener.Stop();
                m_countingClient.Dispose();
                m_clientKey.Dispose();
                m_clientCertificate.Dispose();
                m_serverCertificate.Dispose();
                m_clientChain.Dispose();
            }

            private readonly ITelemetryContext m_telemetry;
            private readonly string m_securityPolicyUri;
            private readonly Certificate m_serverCertificate;
            private readonly Certificate m_clientCertificate;
            private readonly Certificate m_countingClient;
            private readonly CertificateCollection m_clientChain = [];
            private readonly CountingRsa m_clientKey;
#pragma warning disable CA2213 // stopped in Dispose; TcpListener is not disposable on .NET Framework
            private readonly TcpListener m_listener;
#pragma warning restore CA2213
            private readonly Uri m_url;
            private readonly TaskCompletionSource<bool> m_released =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>
        /// Forwards to a real key and counts the private-key decryptions.
        /// </summary>
        private sealed class CountingRsa : RSA
        {
            public CountingRsa(RSA key)
            {
                m_key = key;
                KeySizeValue = key.KeySize;
                LegalKeySizesValue = key.LegalKeySizes;
            }

            public int DecryptCount => Volatile.Read(ref m_decryptCount);

            public override RSAParameters ExportParameters(bool includePrivateParameters)
            {
                return m_key.ExportParameters(includePrivateParameters);
            }

            public override void ImportParameters(RSAParameters parameters)
            {
                throw new NotSupportedException();
            }

            public override byte[] Decrypt(byte[] data, RSAEncryptionPadding padding)
            {
                Interlocked.Increment(ref m_decryptCount);
                return m_key.Decrypt(data, padding);
            }

            public override byte[] Encrypt(byte[] data, RSAEncryptionPadding padding)
            {
                return m_key.Encrypt(data, padding);
            }

            public override byte[] SignHash(byte[] hash, HashAlgorithmName hashAlgorithm, RSASignaturePadding padding)
            {
                return m_key.SignHash(hash, hashAlgorithm, padding);
            }

            public override bool VerifyHash(
                byte[] hash,
                byte[] signature,
                HashAlgorithmName hashAlgorithm,
                RSASignaturePadding padding)
            {
                return m_key.VerifyHash(hash, signature, hashAlgorithm, padding);
            }

            protected override byte[] HashData(byte[] data, int offset, int count, HashAlgorithmName hashAlgorithm)
            {
                using var hash = IncrementalHash.CreateHash(hashAlgorithm);
                hash.AppendData(data, offset, count);
                return hash.GetHashAndReset();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    m_key.Dispose();
                }
                base.Dispose(disposing);
            }

            private readonly RSA m_key;
            private int m_decryptCount;
        }
    }
}
