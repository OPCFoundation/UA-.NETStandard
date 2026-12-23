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

            (string type, uint status) = await server.ExchangeAsync(
                server.CreateRepeatedBlockMessage(kMaxChunkSize)).ConfigureAwait(false);

            Assert.That(type, Is.EqualTo("ERR"));
            Assert.That(status, Is.EqualTo((uint)StatusCodes.BadSecurityChecksFailed));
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

            (string type, uint status) = await server.ExchangeAsync(
                server.CreateRequest(auditEntryIdLength)).ConfigureAwait(false);

            Assert.That(type, Is.EqualTo("OPN"), $"status 0x{status:X8}");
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

            (string type, uint status) = await server.ExchangeAsync(
                server.CreateRequest(4096)).ConfigureAwait(false);

            Assert.That(type, Is.EqualTo("ERR"));
            Assert.That(status, Is.EqualTo((uint)StatusCodes.BadSecurityChecksFailed));
            Assert.That(server.DecryptCount, Is.Zero);
        }

        [Test]
        [CancelAfter(60000)]
        public async Task ClientRejectsResponseThatFillsTheChunkBeforeDecryptingAsync()
        {
            const string securityPolicyUri = SecurityPolicies.Basic256Sha256;
            using Certificate serverCertificate = CreateCertificate("CN=server", 2048);
            using Certificate clientCertificate = CreateCertificate("CN=client", 2048);
            using var clientKey = new CountingRsa(clientCertificate.GetRSAPrivateKey()!);
            using Certificate countingClient =
                clientCertificate.CopyWithDetachedPrivateKey(clientKey, ownsPrivateKey: false);
            using var clientChain = new CertificateCollection();
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var url = new Uri($"opc.tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
                Task peer = AnswerWithOversizedResponseAsync(
                    listener, securityPolicyUri, serverCertificate, clientCertificate);
                EndpointConfiguration configuration = CreateConfiguration();
                using var channel = new UaSCUaBinaryTransportChannel(new TcpByteTransportFactory(telemetry), telemetry)
                {
                    OperationTimeout = 10000
                };

                Assert.That(
                    async () => await channel.OpenAsync(
                        url,
                        new TransportChannelSettings
                        {
                            Description = CreateEndpoint(url, securityPolicyUri, serverCertificate),
                            Configuration = configuration,
                            ClientCertificate = countingClient,
                            ClientCertificateChain = clientChain,
                            ServerCertificate = serverCertificate,
                            CertificateValidator = CreateValidator(),
                            NamespaceUris = new NamespaceTable(),
                            Factory = EncodeableFactory.Create()
                        },
                        CancellationToken.None).ConfigureAwait(false),
                    Throws.InstanceOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo((StatusCode)StatusCodes.BadSecurityChecksFailed));
                await peer.ConfigureAwait(false);
                Assert.That(clientKey.DecryptCount, Is.Zero, "the private key was used for an oversized message");
            }
            finally
            {
                listener.Stop();
            }
        }

        private static async Task AnswerWithOversizedResponseAsync(
            TcpListener listener,
            string securityPolicyUri,
            Certificate serverCertificate,
            Certificate clientCertificate)
        {
            using TcpClient peer = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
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
            await ReadMessageAsync(stream).ConfigureAwait(false);
            await WriteAsync(
                stream,
                CreateRepeatedBlockMessage(
                    securityPolicyUri, serverCertificate, clientCertificate, kMaxChunkSize)).ConfigureAwait(false);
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
            int headerSize = CreateHeader(securityPolicyUri, sender, receiver, 0).Length;
            int count = (maxChunkSize - headerSize) / block.Length;
            using var message = new MemoryStream();
            byte[] header = CreateHeader(securityPolicyUri, sender, receiver, headerSize + (count * block.Length));
            message.Write(header, 0, header.Length);
            for (int ii = 0; ii < count; ii++)
            {
                message.Write(block, 0, block.Length);
            }
            return message.ToArray();
        }

        private static byte[] CreateHeader(
            string securityPolicyUri,
            Certificate sender,
            Certificate receiver,
            int messageSize)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            byte[] uri = Encoding.UTF8.GetBytes(securityPolicyUri);
            byte[] thumbprint = CoreUtils.FromHexString(receiver.Thumbprint);
            writer.Write(Encoding.ASCII.GetBytes("OPNF"));
            writer.Write(messageSize);
            writer.Write(0);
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
            {
                m_telemetry = NUnitTelemetryContext.Create();
                m_securityPolicyUri = securityPolicyUri;
                m_certificate = CreateCertificate("CN=server", keySize);
                m_clientCertificate = CreateCertificate("CN=client", keySize);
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
            /// returns the message type and error code of the answer.
            /// </summary>
            public async Task<(string Type, uint Status)> ExchangeAsync(byte[] message)
            {
                using var client = new TcpClient();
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
                Assert.That(Encoding.ASCII.GetString(acknowledge, 0, 3), Is.EqualTo("ACK"));

                await WriteAsync(stream, message).ConfigureAwait(false);
                byte[] answer = await ReadMessageAsync(stream).ConfigureAwait(false);
                string type = Encoding.ASCII.GetString(answer, 0, 3);
                return (type, type == "ERR" ? BinaryPrimitives.ReadUInt32LittleEndian(answer.AsSpan(8)) : 0u);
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
                SecurityPolicyInfo policy = SecurityPolicies.Default.GetInfo(m_securityPolicyUri)!;
                byte[] body = BinaryEncoder.EncodeMessage(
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
                        ClientNonce = Nonce.CreateNonce(policy.SecureChannelNonceLength).Data!.ToByteString(),
                        RequestedLifetime = 60000
                    },
                    ServiceMessageContext.CreateEmpty(m_telemetry));

                using RSA signingKey = m_clientCertificate.GetRSAPrivateKey()!;
                using RSA encryptingKey = m_certificate.GetRSAPublicKey()!;
                RSAEncryptionPadding padding = GetPadding(m_securityPolicyUri, out int overhead);
                int cipherBlock = encryptingKey.KeySize / 8;
                int plainBlock = cipherBlock - overhead;
                int sizeFields = encryptingKey.KeySize > 2048 ? 2 : 1;
                int signatureSize = signingKey.KeySize / 8;
                int unpadded = 8 + body.Length + sizeFields + signatureSize;
                int blocks = (unpadded + plainBlock - 1) / plainBlock;
                int paddingCount = (blocks * plainBlock) - unpadded;
                int headerSize = CreateHeader(m_securityPolicyUri, m_clientCertificate, m_certificate, 0).Length;

                using var plain = new MemoryStream();
                using var writer = new BinaryWriter(plain);
                writer.Write(CreateHeader(
                    m_securityPolicyUri,
                    m_clientCertificate,
                    m_certificate,
                    headerSize + (blocks * cipherBlock)));
                writer.Write(1);
                writer.Write(1);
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
                    m_securityPolicyUri == SecurityPolicies.Basic128Rsa15
                        ? HashAlgorithmName.SHA1
                        : HashAlgorithmName.SHA256,
                    m_securityPolicyUri == SecurityPolicies.Aes256_Sha256_RsaPss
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
