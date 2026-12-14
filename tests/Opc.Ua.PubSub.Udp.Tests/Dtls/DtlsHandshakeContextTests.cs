// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Opc.Ua.PubSub.Tests;
using Opc.Ua.PubSub.Udp.Dtls;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.PubSub.Udp.Tests.Dtls
{
    /// <summary>
    /// End-to-end DTLS 1.3 flight driver tests from RFC 9147 §5 and RFC 8446 §4.
    /// </summary>
    [TestFixture]
    [Category("Unit")]
    [TestSpec("RFC 9147 §5")]
    [TestSpec("RFC 9147 §5.1")]
    [TestSpec("RFC 8446 §4")]
    [TestSpec("Part 14 §7.3.2.4")]
    public sealed class DtlsHandshakeContextTests
    {
        [Test]
        public async Task HandshakeCompletesAndProtectsApplicationDatagramForNistAeadAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP384_AesGcm");
            await RunHandshakeAndApplicationRoundTripAsync(profile!).ConfigureAwait(false);
        }

        [Test]
        public async Task HandshakeCompletesAndProtectsApplicationDatagramForIntegrityOnlyAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256");
            await RunHandshakeAndApplicationRoundTripAsync(profile!).ConfigureAwait(false);
        }

        /// <summary>
        /// Both integrity hashes complete a real handshake and protect application data in each direction.
        /// </summary>
        [TestCase("ECC_nistP256")]
        [TestCase("ECC_nistP384")]
        [Category("SecurityRegression")]
        public async Task SecurityF20IntegrityOnlyHandshakeProtectsBothDirectionsAsync(string profileName)
        {
            DtlsProfile profile = ResolveOrIgnore(profileName);
            await RunHandshakeAndApplicationRoundTripAsync(profile).ConfigureAwait(false);
        }

        [Test]
        public async Task HandshakeCompletesAndProtectsApplicationDatagramForBrainpoolWhenAvailableAsync()
        {
            var registry = new DtlsProfileRegistry();
            if (!registry.TryResolve("ECC_brainpoolP256r1_AesGcm", out DtlsProfile? profile))
            {
                Assert.Ignore("Brainpool P256r1 is not available from this platform BCL.");
                return;
            }

            await RunHandshakeAndApplicationRoundTripAsync(profile!).ConfigureAwait(false);
        }

        [Test]
        public void Curve25519ProfileFailsFastBeforeHandshake()
        {
            var registry = new DtlsProfileRegistry();

            Assert.That(() => registry.Resolve("ECC_curve25519"), Throws.TypeOf<NotSupportedException>());
        }

        [Test]
        [Category("SecurityRegression")]
        public async Task ServerDropsMalformedDatagramsAndStillAcceptsHandshakeAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair =
                InMemoryDtlsDatagramChannel.CreatePair();
            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, certificate, validator.Object);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, certificate, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // Unauthenticated datagrams that are not a ClientHello for the profile:
            // too short for a handshake header, a frame of another handshake type,
            // and a ClientHello type with a truncated body. RFC 9147 §4.5.2 requires
            // the server to discard them and keep waiting.
            await pair.Client.SendAsync(new byte[] { 0x01, 0x02, 0x03 }, null, cts.Token).ConfigureAwait(false);
            await pair.Client.SendAsync(
                DtlsHandshakeCodec.EncodeFrame(DtlsHandshakeType.Finished, 0, new byte[32]),
                null,
                cts.Token).ConfigureAwait(false);
            await pair.Client.SendAsync(
                DtlsHandshakeCodec.EncodeFrame(DtlsHandshakeType.ClientHello, 0, new byte[] { 0xFE, 0xFC, 0x00 }),
                null,
                cts.Token).ConfigureAwait(false);

            await Task.WhenAll(
                client.OpenAsync(pair.Client, cts.Token).AsTask(),
                server.OpenAsync(pair.Server, cts.Token).AsTask()).ConfigureAwait(false);

            Assert.That(pair.Server.AuthenticatedPeer, Is.EqualTo(pair.Server.RemoteEndpoint));
            byte[] payload = [0x55, 0x41, 0x44, 0x50];
            ReadOnlyMemory<byte> record = await client.ProtectAsync(payload, cts.Token).ConfigureAwait(false);
            ReadOnlyMemory<byte> plaintext = await server.UnprotectAsync(record, cts.Token).ConfigureAwait(false);
            Assert.That(plaintext.ToArray(), Is.EqualTo(payload));
        }

        [Test]
        [Category("SecurityRegression")]
        public async Task ServerDiscardsForgedDatagramsDuringAnAttemptAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair =
                InMemoryDtlsDatagramChannel.CreatePair();
            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, certificate, validator.Object);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, certificate, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // The client sends ClientHello, ClientHello with cookie and Finished.
            // Before its Finished, datagrams carrying its source address arrive
            // that are malformed, of another type, or a Finished that does not
            // verify. The source address is not authenticated, so they must not
            // cost the client its handshake.
            var injecting = new InterceptingChannel(pair.Client, async (index, inner, ct) =>
            {
                if (index != 2)
                {
                    return true;
                }
                await inner.SendAsync(new byte[] { 0x01, 0x02, 0x03 }, null, ct).ConfigureAwait(false);
                await inner.SendAsync(
                    DtlsHandshakeCodec.EncodeFrame(DtlsHandshakeType.Certificate, 0, new byte[8]),
                    null,
                    ct).ConfigureAwait(false);
                await inner.SendAsync(
                    DtlsHandshakeCodec.EncodeFrame(DtlsHandshakeType.Finished, 0, new byte[32]),
                    null,
                    ct).ConfigureAwait(false);
                return true;
            });

            await Task.WhenAll(
                client.OpenAsync(injecting, cts.Token).AsTask(),
                server.OpenAsync(pair.Server, cts.Token).AsTask()).ConfigureAwait(false);

            Assert.That(pair.Server.AuthenticatedPeer, Is.EqualTo(pair.Server.RemoteEndpoint));
            byte[] payload = [0x55, 0x41, 0x44, 0x50];
            ReadOnlyMemory<byte> record = await client.ProtectAsync(payload, cts.Token).ConfigureAwait(false);
            ReadOnlyMemory<byte> plaintext = await server.UnprotectAsync(record, cts.Token).ConfigureAwait(false);
            Assert.That(plaintext.ToArray(), Is.EqualTo(payload));
        }

        [Test]
        [Category("SecurityRegression")]
        public async Task ServerKeepsClientHelloOfPeerThatArrivesDuringStalledAttemptAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            var network = new RoutedDtlsNetwork();
            IDtlsDatagramChannel stallingChannel = network.CreatePeer(new IPEndPoint(IPAddress.Loopback, 55001));
            IDtlsDatagramChannel waitingChannel = network.CreatePeer(new IPEndPoint(IPAddress.Loopback, 55002));
            using DtlsHandshakeContext stalling = CreateContext(
                profile, DtlsEndpointRole.Client, NewOptions(), validator.Object);
            using DtlsHandshakeContext waiting = CreateContext(
                profile, DtlsEndpointRole.Client, NewOptions(), validator.Object);
            using DtlsHandshakeContext server = CreateContext(
                profile, DtlsEndpointRole.Server, NewOptions(), validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            Task serverTask = server.OpenAsync(network.Server, cts.Token).AsTask();

            // A peer that sends a ClientHello and nothing else: the server
            // answers it statelessly, which must not shift the message
            // sequence of the peers that follow.
            using DtlsHandshakeContext probing = CreateContext(
                profile, DtlsEndpointRole.Client, NewOptions(), validator.Object);
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var probeAnswered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var probe = new InterceptingChannel(
                network.CreatePeer(new IPEndPoint(IPAddress.Loopback, 55000)),
                (index, _, _) =>
                {
                    if (index > 0)
                    {
                        probeAnswered.TrySetResult(true);
                    }
                    return new ValueTask<bool>(index == 0);
                });
            Task probeTask = probing.OpenAsync(probe, probeCts.Token).AsTask();
            await probeAnswered.Task.WaitAsync(cts.Token).ConfigureAwait(false);
            await probeCts.CancelAsync().ConfigureAwait(false);
            Assert.That(async () => await probeTask.ConfigureAwait(false), Throws.Exception);

            // The first peer passes the cookie exchange and then never delivers
            // its Finished, which holds the accept for one flight timeout.
            var dropFinished = new InterceptingChannel(
                stallingChannel,
                (index, _, _) => new ValueTask<bool>(index < 2));
            await stalling.OpenAsync(dropFinished, cts.Token).ConfigureAwait(false);

            // The second peer handshakes meanwhile. Its ClientHello is not
            // retransmitted, so the server must answer and keep it.
            var recordWaiting = new InterceptingChannel(
                waitingChannel,
                (_, _, _) => new ValueTask<bool>(true));
            await waiting.OpenAsync(recordWaiting, cts.Token).ConfigureAwait(false);
            await serverTask.ConfigureAwait(false);

            // RFC 9147 §5.2: every peer sees its own message sequence, with
            // the HelloRetryRequest at 0 and the flight after it starting at 1,
            // whether the peer was answered directly or waited in the queue.
            ushort[] expectedSequences = [0, 1, 2, 3, 4, 5];
            Assert.That(probe.ReceivedSequences, Is.EqualTo(new ushort[] { 0 }));
            Assert.That(dropFinished.ReceivedSequences, Is.EqualTo(expectedSequences));
            Assert.That(recordWaiting.ReceivedSequences, Is.EqualTo(expectedSequences));

            Assert.That(network.Server.AuthenticatedPeer, Is.EqualTo(new IPEndPoint(IPAddress.Loopback, 55002)));
            byte[] payload = [0x55, 0x41, 0x44, 0x50];
            ReadOnlyMemory<byte> record = await waiting.ProtectAsync(payload, cts.Token).ConfigureAwait(false);
            ReadOnlyMemory<byte> plaintext = await server.UnprotectAsync(record, cts.Token).ConfigureAwait(false);
            Assert.That(plaintext.ToArray(), Is.EqualTo(payload));

            DtlsTransportOptions NewOptions()
            {
                var options = new DtlsTransportOptions
                {
                    PeerCertificateValidator = validator.Object,
                    RequireHelloRetryRequestCookie = true,
                    InitialRetransmissionTimeout = TimeSpan.FromSeconds(1),
                    MaxRetransmissionTimeout = TimeSpan.FromSeconds(1),
                    // The expected sequences below are those of the one-way
                    // flight (no CertificateRequest).
                    RequireClientCertificate = false
                };
                options.LocalCertificates.Add(certificate);
                return options;
            }
        }

        /// <summary>
        /// The server completes one handshake at a time and keeps a few cookie-validated
        /// ClientHellos waiting. A host that stalls its handshake and fills the waiting
        /// places from many ports must not keep the publisher out: one host gets one
        /// place, so the peer at another address is served after it.
        /// </summary>
        [Test]
        [Category("SecurityRegression")]
        public async Task HostThatStallsFromManyPortsDoesNotTakeTheWaitingPlaceOfAnotherPeerAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            var network = new RoutedDtlsNetwork();
            IPAddress stallingHost = IPAddress.Parse("192.0.2.1");
            var publisherEndpoint = new IPEndPoint(IPAddress.Parse("192.0.2.2"), 4840);
            using DtlsHandshakeContext server = CreateContext(
                profile, DtlsEndpointRole.Server, NewOptions(), validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var contexts = new List<DtlsHandshakeContext>();
            var stalled = new List<Task>();
            try
            {
                Task serverTask = server.OpenAsync(network.Server, cts.Token).AsTask();

                // More ports than the server keeps ClientHellos waiting. Each passes
                // the cookie exchange and then never answers the server's flight.
                for (int port = 50000; port < 50012; port++)
                {
                    DtlsHandshakeContext context = CreateContext(
                        profile, DtlsEndpointRole.Client, NewOptions(), validator.Object);
                    contexts.Add(context);
                    var cookieSent = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    var channel = new InterceptingChannel(
                        network.CreatePeer(new IPEndPoint(stallingHost, port)),
                        (index, _, _) =>
                        {
                            if (index == 1)
                            {
                                cookieSent.TrySetResult(true);
                            }
                            return new ValueTask<bool>(index < 2);
                        });
                    stalled.Add(context.OpenAsync(channel, stallCts.Token).AsTask());
                    await cookieSent.Task.WaitAsync(cts.Token).ConfigureAwait(false);
                }

                using DtlsHandshakeContext publisher = CreateContext(
                    profile, DtlsEndpointRole.Client, NewOptions(), validator.Object);
                await publisher.OpenAsync(network.CreatePeer(publisherEndpoint), cts.Token).ConfigureAwait(false);
                await serverTask.ConfigureAwait(false);

                Assert.That(network.Server.AuthenticatedPeer, Is.EqualTo(publisherEndpoint));
                byte[] payload = [0x55, 0x41, 0x44, 0x50];
                ReadOnlyMemory<byte> record = await publisher.ProtectAsync(payload, cts.Token).ConfigureAwait(false);
                ReadOnlyMemory<byte> plaintext = await server.UnprotectAsync(record, cts.Token).ConfigureAwait(false);
                Assert.That(plaintext.ToArray(), Is.EqualTo(payload));
            }
            finally
            {
                await stallCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await Task.WhenAll(stalled).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The stalled handshakes end with the cancellation or their own timeout.
                }
                foreach (DtlsHandshakeContext context in contexts)
                {
                    context.Dispose();
                }
            }

            DtlsTransportOptions NewOptions()
            {
                var options = new DtlsTransportOptions
                {
                    PeerCertificateValidator = validator.Object,
                    RequireHelloRetryRequestCookie = true,
                    InitialRetransmissionTimeout = TimeSpan.FromMilliseconds(250),
                    MaxRetransmissionTimeout = TimeSpan.FromSeconds(4),
                    RequireClientCertificate = false
                };
                options.LocalCertificates.Add(certificate);
                return options;
            }
        }

        /// <summary>
        /// A peer that passed the cookie exchange answers the server's flight at once,
        /// so a stalled attempt holds the accept for a few initial retransmission
        /// timeouts and not for the maximum one.
        /// </summary>
        [Test]
        [Category("SecurityRegression")]
        public async Task StalledAttemptHoldsTheAcceptForInitialNotMaximumTimeoutAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            var network = new RoutedDtlsNetwork();
            using DtlsHandshakeContext stalling = CreateContext(
                profile, DtlsEndpointRole.Client, NewOptions(), validator.Object);
            using DtlsHandshakeContext waiting = CreateContext(
                profile, DtlsEndpointRole.Client, NewOptions(), validator.Object);
            using DtlsHandshakeContext server = CreateContext(
                profile, DtlsEndpointRole.Server, NewOptions(), validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            Task serverTask = server.OpenAsync(network.Server, cts.Token).AsTask();
            var dropFinished = new InterceptingChannel(
                network.CreatePeer(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 50000)),
                (index, _, _) => new ValueTask<bool>(index < 2));
            await stalling.OpenAsync(dropFinished, cts.Token).ConfigureAwait(false);

            // With the maximum timeout (60 s) as the wait, the second peer would
            // not be served before the test is cancelled.
            var waitingEndpoint = new IPEndPoint(IPAddress.Parse("192.0.2.2"), 50000);
            await waiting.OpenAsync(network.CreatePeer(waitingEndpoint), cts.Token).ConfigureAwait(false);
            await serverTask.ConfigureAwait(false);
            Assert.That(network.Server.AuthenticatedPeer, Is.EqualTo(waitingEndpoint));

            DtlsTransportOptions NewOptions()
            {
                var options = new DtlsTransportOptions
                {
                    PeerCertificateValidator = validator.Object,
                    RequireHelloRetryRequestCookie = true,
                    InitialRetransmissionTimeout = TimeSpan.FromMilliseconds(250),
                    MaxRetransmissionTimeout = TimeSpan.FromSeconds(60),
                    RequireClientCertificate = false
                };
                options.LocalCertificates.Add(certificate);
                return options;
            }
        }

        /// <summary>
        /// Waiting ClientHellos are kept one per host. A dual-stack socket reports an
        /// IPv4 peer in its IPv4-mapped IPv6 form, which is the same host.
        /// </summary>
        [TestCase("192.0.2.1", "192.0.2.1", true)]
        [TestCase("192.0.2.1", "::ffff:192.0.2.1", true)]
        [TestCase("::ffff:192.0.2.1", "192.0.2.1", true)]
        [TestCase("::ffff:192.0.2.1", "::ffff:192.0.2.2", false)]
        [TestCase("192.0.2.1", "192.0.2.2", false)]
        [TestCase("2001:db8::1", "2001:db8::1", true)]
        [TestCase("2001:db8::1", "192.0.2.1", false)]
        public void WaitingClientHellosAreCountedPerHost(string left, string right, bool sameHost)
        {
            Assert.That(
                DtlsHandshakeContext.IsSameHost(IPAddress.Parse(left), IPAddress.Parse(right)),
                Is.EqualTo(sameHost));
        }

        [Test]
        public async Task CipherDowngradeIsRejectedAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP384_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair
                = InMemoryDtlsDatagramChannel.CreatePair(serverToClientTransform: DowngradeServerCipherSuite);
            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, certificate, validator.Object);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, certificate, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            Task clientTask = client.OpenAsync(pair.Client, cts.Token).AsTask();
            Task serverTask = server.OpenAsync(pair.Server, cts.Token).AsTask();

            Assert.That(async () => await clientTask.ConfigureAwait(false), Throws.TypeOf<DtlsHandshakeException>());
            await cts.CancelAsync().ConfigureAwait(false);
            Assert.That(async () => await serverTask.ConfigureAwait(false), Throws.Exception);
        }

        [Test]
        public async Task TamperedFinishedIsRejectedAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair
                = InMemoryDtlsDatagramChannel.CreatePair(serverToClientTransform: TamperFirstFinished);
            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, certificate, validator.Object);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, certificate, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            Task clientTask = client.OpenAsync(pair.Client, cts.Token).AsTask();
            Task serverTask = server.OpenAsync(pair.Server, cts.Token).AsTask();

            Assert.That(async () => await clientTask.ConfigureAwait(false), Throws.TypeOf<DtlsHandshakeException>());
            await cts.CancelAsync().ConfigureAwait(false);
            Assert.That(async () => await serverTask.ConfigureAwait(false), Throws.Exception);
        }

        [Test]
        public async Task BadPeerCertificateIsRejectedByInjectedValidatorAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            var validator = new Mock<ICertificateValidatorEx>(MockBehavior.Strict);
            validator.Setup(v => v.ValidateAsync(
                    It.IsAny<Certificate>(),
                    It.IsAny<TrustListIdentifier?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CertificateValidationResult(
                    isValid: false,
                    statusCode: StatusCodes.BadCertificateInvalid,
                    errors: [new ServiceResult(StatusCodes.BadCertificateInvalid)],
                    isSuppressible: false));
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair = InMemoryDtlsDatagramChannel.CreatePair();
            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, certificate, validator.Object);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, certificate, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            Task clientTask = client.OpenAsync(pair.Client, cts.Token).AsTask();
            Task serverTask = server.OpenAsync(pair.Server, cts.Token).AsTask();

            Assert.That(async () => await clientTask.ConfigureAwait(false), Throws.Exception);
            await cts.CancelAsync().ConfigureAwait(false);
            Assert.That(async () => await serverTask.ConfigureAwait(false), Throws.Exception);
        }

        /// <summary>
        /// Trusted certificates for another identity cannot establish an application association.
        /// </summary>
        [TestCase("opc.dtls://subscriber.example:4843", "unrelated.example", null)]
        [TestCase("opc.dtls://subscriber.example:4843", null, "127.0.0.1")]
        [TestCase("opc.dtls://subscriber.example:4843", "subscriber", null)]
        [TestCase("opc.dtls://subscriber.example:4843", null, null)]
        [TestCase("opc.dtls://127.0.0.1:4843", "127.0.0.1", null)]
        [TestCase("opc.dtls://127.0.0.1:4843", null, "127.0.0.2")]
        [TestCase("opc.dtls://[::1]:4843", null, "::2")]
        [Category("SecurityRegression")]
        public async Task SecurityF06HandshakeRequiresConfiguredPeerIdentityAsync(
            string configuredUrl,
            string? dnsName,
            string? ipAddress)
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate serverCertificate = CreateEcdsaCertificate(
                profile.CertificateCurve, dnsName, ipAddress, commonName: "subscriber.example");
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            UdpEndpoint endpoint = CreateEndpoint(profile) with { OriginalUrl = configuredUrl };
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair =
                InMemoryDtlsDatagramChannel.CreatePair();
            using IDtlsContext client = await CreateFactoryClientAsync(profile, endpoint, validator.Object)
                .ConfigureAwait(false);
            using DtlsHandshakeContext server = CreateContext(
                profile, DtlsEndpointRole.Server, serverCertificate, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task clientTask = client.OpenAsync(pair.Client, cts.Token).AsTask();
            Task serverTask = server.OpenAsync(pair.Server, cts.Token).AsTask();
            byte[] payload = [0x55, 0x41];

            try
            {
                await Assert.ThatAsync(
                    async () => await clientTask.ConfigureAwait(false),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo(StatusCodes.BadCertificateHostNameInvalid)).ConfigureAwait(false);
                Assert.That(pair.Client.AuthenticatedPeer, Is.Null);
                await Assert.ThatAsync(
                    async () => await client.ProtectAsync(payload).ConfigureAwait(false),
                    Throws.TypeOf<InvalidOperationException>(),
                    "An unrelated trusted peer must never receive application traffic keys.");
                validator.Verify(v => v.ValidateAsync(
                    It.IsAny<Certificate>(),
                    It.IsAny<TrustListIdentifier?>(),
                    It.IsAny<CancellationToken>()), Times.Once());
            }
            finally
            {
                await CancelPeerHandshakeAsync(serverTask, cts).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Matching configured identities preserve mutual authentication and bidirectional application traffic.
        /// </summary>
        [TestCase("opc.dtls://subscriber.example:4843", "subscriber.example", null)]
        [TestCase("opc.dtls://SUBSCRIBER.example:4843", "subscriber.example", null)]
        [TestCase("opc.dtls://localhost:4843", "localhost", null)]
        [TestCase("opc.dtls://127.0.0.1:4843", null, "127.0.0.1")]
        [TestCase("opc.dtls://[::1]:4843", null, "::1")]
        [TestCase(null, null, "127.0.0.1")]
        [Category("SecurityRegression")]
        public async Task SecurityF06HandshakeAcceptsConfiguredDnsOrIpSanAsync(
            string? configuredUrl,
            string? dnsName,
            string? ipAddress)
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate clientCertificate = CreateEcdsaCertificate(
                profile.CertificateCurve, "publisher.example");
            using Certificate serverCertificate = CreateEcdsaCertificate(
                profile.CertificateCurve, dnsName, ipAddress);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            UdpEndpoint endpoint = CreateEndpoint(profile) with { OriginalUrl = configuredUrl };
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair =
                InMemoryDtlsDatagramChannel.CreatePair();
            using IDtlsContext client = await CreateFactoryClientAsync(
                profile, endpoint, validator.Object, clientCertificate).ConfigureAwait(false);
            var serverOptions = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator.Object,
                RequireClientCertificate = true
            };
            serverOptions.LocalCertificates.Add(serverCertificate);
            using DtlsHandshakeContext server = CreateContext(
                profile, DtlsEndpointRole.Server, serverOptions, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            await Task.WhenAll(
                client.OpenAsync(pair.Client, cts.Token).AsTask(),
                server.OpenAsync(pair.Server, cts.Token).AsTask()).ConfigureAwait(false);

            byte[] publisherPayload = [0x50, 0x55, 0x42];
            byte[] subscriberPayload = [0x53, 0x55, 0x42];
            ReadOnlyMemory<byte> publisherRecord = await client.ProtectAsync(publisherPayload, cts.Token)
                .ConfigureAwait(false);
            ReadOnlyMemory<byte> subscriberRecord = await server.ProtectAsync(subscriberPayload, cts.Token)
                .ConfigureAwait(false);
            ReadOnlyMemory<byte> receivedPublisherPayload = await server.UnprotectAsync(publisherRecord, cts.Token)
                .ConfigureAwait(false);
            ReadOnlyMemory<byte> receivedSubscriberPayload = await client.UnprotectAsync(subscriberRecord, cts.Token)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(pair.Client.AuthenticatedPeer, Is.EqualTo(pair.Client.RemoteEndpoint));
                Assert.That(pair.Server.AuthenticatedPeer, Is.EqualTo(pair.Server.RemoteEndpoint));
                Assert.That(receivedPublisherPayload.ToArray(), Is.EqualTo(publisherPayload));
                Assert.That(receivedSubscriberPayload.ToArray(), Is.EqualTo(subscriberPayload));
                validator.Verify(v => v.ValidateAsync(
                    It.IsAny<Certificate>(),
                    It.IsAny<TrustListIdentifier?>(),
                    It.IsAny<CancellationToken>()), Times.Exactly(2));
            });
        }

        /// <summary>
        /// A matching identity cannot replace certificate trust, CertificateVerify or Finished authentication.
        /// </summary>
        [TestCase((byte)DtlsHandshakeType.Certificate)]
        [TestCase((byte)DtlsHandshakeType.CertificateVerify)]
        [TestCase((byte)DtlsHandshakeType.Finished)]
        [Category("SecurityRegression")]
        public async Task SecurityF06MatchingIdentityStillRequiresChainAndTranscriptAuthenticationAsync(
            byte rejectedMessageType)
        {
            var rejectedMessage = (DtlsHandshakeType)rejectedMessageType;
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            if (rejectedMessage == DtlsHandshakeType.Certificate)
            {
                validator.Setup(v => v.ValidateAsync(
                        It.IsAny<Certificate>(),
                        It.IsAny<TrustListIdentifier?>(),
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new CertificateValidationResult(
                        isValid: false,
                        statusCode: StatusCodes.BadCertificateInvalid,
                        errors: [new ServiceResult(StatusCodes.BadCertificateInvalid)],
                        isSuppressible: false));
            }

            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair =
                InMemoryDtlsDatagramChannel.CreatePair(serverToClientTransform: datagram =>
                {
                    if (rejectedMessage != DtlsHandshakeType.Certificate &&
                        datagram.Length > DtlsHandshakeCodec.HandshakeHeaderLength &&
                        datagram[0] == (byte)rejectedMessage)
                    {
                        datagram[^1] ^= 0xff;
                    }
                    return datagram;
                });
            using DtlsHandshakeContext client = CreateContext(
                profile, DtlsEndpointRole.Client, certificate, validator.Object);
            using DtlsHandshakeContext server = CreateContext(
                profile, DtlsEndpointRole.Server, certificate, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task clientTask = client.OpenAsync(pair.Client, cts.Token).AsTask();
            Task serverTask = server.OpenAsync(pair.Server, cts.Token).AsTask();
            byte[] payload = [0x55, 0x41];

            try
            {
                if (rejectedMessage == DtlsHandshakeType.Certificate)
                {
                    await Assert.ThatAsync(
                        async () => await clientTask.ConfigureAwait(false),
                        Throws.TypeOf<ServiceResultException>()
                            .With.Property(nameof(ServiceResultException.StatusCode))
                            .EqualTo(StatusCodes.BadCertificateInvalid)).ConfigureAwait(false);
                }
                else
                {
                    await Assert.ThatAsync(
                        async () => await clientTask.ConfigureAwait(false),
                        Throws.TypeOf<DtlsHandshakeException>()).ConfigureAwait(false);
                }

                Assert.That(pair.Client.AuthenticatedPeer, Is.Null);
                await Assert.ThatAsync(
                    async () => await client.ProtectAsync(payload).ConfigureAwait(false),
                    Throws.TypeOf<InvalidOperationException>());
            }
            finally
            {
                await CancelPeerHandshakeAsync(serverTask, cts).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ServerSelectsLocalCertificateMatchingProfileCurveAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate nistP384 = CreateEcdsaCertificate(DtlsNamedCurve.NistP384);
            using Certificate nistP256 = CreateEcdsaCertificate(DtlsNamedCurve.NistP256);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair = InMemoryDtlsDatagramChannel.CreatePair();

            var clientOptions = new DtlsTransportOptions { PeerCertificateValidator = validator.Object };
            clientOptions.LocalCertificates.Add(nistP256);
            var serverOptions = new DtlsTransportOptions { PeerCertificateValidator = validator.Object };
            serverOptions.LocalCertificates.Add(nistP384);
            serverOptions.LocalCertificates.Add(nistP256);

            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, clientOptions, validator.Object);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, serverOptions, validator.Object);

            await Task.WhenAll(
                client.OpenAsync(pair.Client, CancellationToken.None).AsTask(),
                server.OpenAsync(pair.Server, CancellationToken.None).AsTask()).ConfigureAwait(false);

            byte[] payload = [0x55, 0x41];
            ReadOnlyMemory<byte> record = await client.ProtectAsync(payload, CancellationToken.None)
                .ConfigureAwait(false);
            ReadOnlyMemory<byte> plaintext = await server.UnprotectAsync(record, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(plaintext.ToArray(), Is.EqualTo(payload));
        }

        [Test]
        public async Task ServerSelectsLocalCertificateResolvedFromIdentifierAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate clientCertificate = CreateEcdsaCertificate(profile.CertificateCurve);
            using Certificate serverCertificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            var certificateProvider = new Mock<ICertificateProvider>(MockBehavior.Strict);
            certificateProvider
                .Setup(p => p.GetPrivateKeyCertificateAsync(
                    It.Is<CertificateIdentifier>(id => id.Thumbprint == serverCertificate.Thumbprint),
                    null,
                    null,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<Certificate?>(serverCertificate.AddRef()));
            var serverOptions = new DtlsTransportOptions { PeerCertificateValidator = validator.Object };
            serverOptions.LocalCertificateIdentifiers.Add(new CertificateIdentifier
            {
                Thumbprint = serverCertificate.Thumbprint
            });
            var factory = new DefaultDtlsContextFactory(
                Options.Create(serverOptions),
                new DtlsProfileRegistry(),
                validator.Object,
                certificateProvider.Object);
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair = InMemoryDtlsDatagramChannel.CreatePair();
            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, clientCertificate, validator.Object);
            using IDtlsContext server = await factory.CreateAsync(
                    new PubSubConnectionDataType { Name = "resolved-server" },
                    CreateEndpoint(profile),
                    profile,
                    NUnitTelemetryContext.Create(),
                    TimeProvider.System)
                .ConfigureAwait(false);

            await Task.WhenAll(
                client.OpenAsync(pair.Client, CancellationToken.None).AsTask(),
                server.OpenAsync(pair.Server, CancellationToken.None).AsTask()).ConfigureAwait(false);

            byte[] payload = [0x44, 0x54, 0x4c, 0x53];
            ReadOnlyMemory<byte> record = await client.ProtectAsync(payload, CancellationToken.None)
                .ConfigureAwait(false);
            ReadOnlyMemory<byte> plaintext = await server.UnprotectAsync(record, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(plaintext.ToArray(), Is.EqualTo(payload));
                certificateProvider.VerifyAll();
            });
        }

        [Test]
        public void ServerFailsClosedWhenNoLocalCertificateMatchesProfileCurve()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate nistP384 = CreateEcdsaCertificate(DtlsNamedCurve.NistP384);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair = InMemoryDtlsDatagramChannel.CreatePair();
            var serverOptions = new DtlsTransportOptions { PeerCertificateValidator = validator.Object };
            serverOptions.LocalCertificates.Add(nistP384);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, serverOptions, validator.Object);

            Assert.That(
                async () => await server.OpenAsync(pair.Server, CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<DtlsHandshakeException>());
        }

        [Test]
        [TestSpec("RFC 8446 §4.1.4")]
        public void ClientAbortsAfterSecondHelloRetryRequest()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, certificate, validator.Object);
            var channel = new AlwaysHelloRetryRequestChannel(profile);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            Assert.That(
                async () => await client.OpenAsync(channel, cts.Token).ConfigureAwait(false),
                Throws.TypeOf<DtlsHandshakeException>().With.Message.Contains("HelloRetryRequest"));
        }

        [Test]
        [TestSpec("RFC 8446 §4.3.2")]
        public async Task MutualAuthenticationHandshakeSucceedsWhenClientCertificateRequiredAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate clientCertificate = CreateEcdsaCertificate(profile.CertificateCurve);
            using Certificate serverCertificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair = InMemoryDtlsDatagramChannel.CreatePair();

            var clientOptions = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator.Object,
                RequireHelloRetryRequestCookie = true
            };
            clientOptions.LocalCertificates.Add(clientCertificate);
            var serverOptions = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator.Object,
                RequireHelloRetryRequestCookie = true,
                RequireClientCertificate = true
            };
            serverOptions.LocalCertificates.Add(serverCertificate);

            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, clientOptions, validator.Object);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, serverOptions, validator.Object);

            await Task.WhenAll(
                client.OpenAsync(pair.Client, CancellationToken.None).AsTask(),
                server.OpenAsync(pair.Server, CancellationToken.None).AsTask()).ConfigureAwait(false);

            byte[] payload = [0x4d, 0x41];
            ReadOnlyMemory<byte> record = await client.ProtectAsync(payload, CancellationToken.None)
                .ConfigureAwait(false);
            ReadOnlyMemory<byte> plaintext = await server.UnprotectAsync(record, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(plaintext.ToArray(), Is.EqualTo(payload));
        }

        [Test]
        [Category("SecurityRegression")]
        public async Task ServerDiscardsForgedClientAuthenticationDuringAnAttemptAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate clientCertificate = CreateEcdsaCertificate(profile.CertificateCurve);
            using Certificate serverCertificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair =
                InMemoryDtlsDatagramChannel.CreatePair();
            var clientOptions = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator.Object,
                RequireHelloRetryRequestCookie = true
            };
            clientOptions.LocalCertificates.Add(clientCertificate);
            var serverOptions = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator.Object,
                RequireHelloRetryRequestCookie = true,
                RequireClientCertificate = true
            };
            serverOptions.LocalCertificates.Add(serverCertificate);
            using DtlsHandshakeContext client = CreateContext(
                profile, DtlsEndpointRole.Client, clientOptions, validator.Object);
            using DtlsHandshakeContext server = CreateContext(
                profile, DtlsEndpointRole.Server, serverOptions, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // The client sends ClientHello, ClientHello with cookie, Certificate,
            // CertificateVerify and Finished. Ahead of its Certificate a
            // Certificate frame with a truncated body arrives under its source
            // address, and ahead of its CertificateVerify one that does not
            // verify. Neither may cost the client its handshake.
            var injecting = new InterceptingChannel(pair.Client, async (index, inner, ct) =>
            {
                if (index == 2)
                {
                    await inner.SendAsync(
                        DtlsHandshakeCodec.EncodeFrame(DtlsHandshakeType.Certificate, 2, new byte[] { 0x00, 0x00 }),
                        null,
                        ct).ConfigureAwait(false);
                }
                else if (index == 3)
                {
                    await inner.SendAsync(
                        DtlsHandshakeCodec.EncodeFrame(DtlsHandshakeType.CertificateVerify, 3, new byte[8]),
                        null,
                        ct).ConfigureAwait(false);
                }
                return true;
            });

            await Task.WhenAll(
                client.OpenAsync(injecting, cts.Token).AsTask(),
                server.OpenAsync(pair.Server, cts.Token).AsTask()).ConfigureAwait(false);

            Assert.That(pair.Server.AuthenticatedPeer, Is.EqualTo(pair.Server.RemoteEndpoint));
            byte[] payload = [0x55, 0x41, 0x44, 0x50];
            ReadOnlyMemory<byte> record = await client.ProtectAsync(payload, cts.Token).ConfigureAwait(false);
            ReadOnlyMemory<byte> plaintext = await server.UnprotectAsync(record, cts.Token).ConfigureAwait(false);
            Assert.That(plaintext.ToArray(), Is.EqualTo(payload));
        }

        [Test]
        [TestSpec("RFC 8446 §4.3.2")]
        public async Task MutualAuthenticationFailsClosedWhenClientHasNoCertificateAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate serverCertificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair = InMemoryDtlsDatagramChannel.CreatePair();

            var clientOptions = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator.Object,
                RequireHelloRetryRequestCookie = true
            };
            var serverOptions = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator.Object,
                RequireHelloRetryRequestCookie = true,
                RequireClientCertificate = true
            };
            serverOptions.LocalCertificates.Add(serverCertificate);

            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, clientOptions, validator.Object);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, serverOptions, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            Task clientTask = client.OpenAsync(pair.Client, cts.Token).AsTask();
            Task serverTask = server.OpenAsync(pair.Server, cts.Token).AsTask();

            Assert.That(async () => await clientTask.ConfigureAwait(false), Throws.TypeOf<DtlsHandshakeException>());
            await cts.CancelAsync().ConfigureAwait(false);
            Assert.That(async () => await serverTask.ConfigureAwait(false), Throws.Exception);
        }

        [Test]
        public async Task ServerRejectsHandshakeCompletionFromDifferentEndpointAsync()
        {
            DtlsProfile profile = ResolveOrIgnore("ECC_nistP256_AesGcm");
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            var spoofedEndpoint = new IPEndPoint(IPAddress.Loopback, 56000);
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair =
                InMemoryDtlsDatagramChannel.CreatePair(
                    clientToServerSourceSelector: (datagram, source) =>
                        datagram[0] == (byte)DtlsHandshakeType.ClientHello
                            ? source
                            : spoofedEndpoint);
            var clientOptions = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator.Object,
                RequireHelloRetryRequestCookie = true,
                InitialRetransmissionTimeout = TimeSpan.FromSeconds(1),
                MaxRetransmissionTimeout = TimeSpan.FromSeconds(1)
            };
            clientOptions.LocalCertificates.Add(certificate);
            var serverOptions = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator.Object,
                RequireHelloRetryRequestCookie = true,
                InitialRetransmissionTimeout = TimeSpan.FromMilliseconds(250),
                MaxRetransmissionTimeout = TimeSpan.FromMilliseconds(250)
            };
            serverOptions.LocalCertificates.Add(certificate);
            using DtlsHandshakeContext client = CreateContext(
                profile, DtlsEndpointRole.Client, clientOptions, validator.Object);
            using DtlsHandshakeContext server = CreateContext(
                profile, DtlsEndpointRole.Server, serverOptions, validator.Object);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task clientTask = client.OpenAsync(pair.Client, cts.Token).AsTask();
            Task serverTask = server.OpenAsync(pair.Server, cts.Token).AsTask();

            await clientTask.ConfigureAwait(false);
            Assert.That(
                async () => await serverTask.ConfigureAwait(false),
                Throws.TypeOf<DtlsHandshakeException>());
            Assert.That(pair.Server.AuthenticatedPeer, Is.Null);
        }

        /// <summary>
        /// Exercises both real handshake endpoints, directional traffic keys and ordinary duplicate rejection.
        /// </summary>
        private static async Task RunHandshakeAndApplicationRoundTripAsync(DtlsProfile profile)
        {
            using Certificate certificate = CreateEcdsaCertificate(profile.CertificateCurve);
            Mock<ICertificateValidatorEx> validator = CreateSuccessfulValidator();
            (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) pair = InMemoryDtlsDatagramChannel.CreatePair();
            using DtlsHandshakeContext client = CreateContext(profile, DtlsEndpointRole.Client, certificate, validator.Object);
            using DtlsHandshakeContext server = CreateContext(profile, DtlsEndpointRole.Server, certificate, validator.Object);

            await Task.WhenAll(
                client.OpenAsync(pair.Client, CancellationToken.None).AsTask(),
                server.OpenAsync(pair.Server, CancellationToken.None).AsTask()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(pair.Client.AuthenticatedPeer, Is.EqualTo(pair.Client.RemoteEndpoint));
                Assert.That(pair.Server.AuthenticatedPeer, Is.EqualTo(pair.Server.RemoteEndpoint));
            });

            byte[] payload = [0x55, 0x41, 0x44, 0x50];
            ReadOnlyMemory<byte> record = await client.ProtectAsync(payload, CancellationToken.None)
                .ConfigureAwait(false);
            ReadOnlyMemory<byte> plaintext = await server.UnprotectAsync(record, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(plaintext.ToArray(), Is.EqualTo(payload));
            Assert.That(() => server.UnprotectAsync(record, CancellationToken.None).AsTask(), Throws.Exception,
                "RFC 9147 §4.5.1 replayed records must be dropped by the anti-replay window.");

            byte[] responsePayload = [0x53, 0x55, 0x42];
            ReadOnlyMemory<byte> responseRecord = await server.ProtectAsync(responsePayload, CancellationToken.None)
                .ConfigureAwait(false);
            ReadOnlyMemory<byte> response = await client.UnprotectAsync(responseRecord, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(response.ToArray(), Is.EqualTo(responsePayload));
            await Assert.ThatAsync(
                () => client.UnprotectAsync(responseRecord, CancellationToken.None).AsTask(), Throws.Exception);
        }

        private static Mock<ICertificateValidatorEx> CreateSuccessfulValidator()
        {
            var validator = new Mock<ICertificateValidatorEx>(MockBehavior.Strict);
            validator.Setup(v => v.ValidateAsync(
                    It.IsAny<Certificate>(),
                    It.IsAny<TrustListIdentifier?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(CertificateValidationResult.Success);
            return validator;
        }

        private static byte[] DowngradeServerCipherSuite(byte[] datagram)
        {
            const int serverHelloCipherSuiteOffset = DtlsHandshakeCodec.HandshakeHeaderLength + 2 + 32 + 1 + 32;
            if (datagram.Length > serverHelloCipherSuiteOffset + 1 &&
                datagram[0] == (byte)DtlsHandshakeType.ServerHello &&
                datagram[serverHelloCipherSuiteOffset] == 0x13 &&
                datagram[serverHelloCipherSuiteOffset + 1] == 0x02)
            {
                datagram[serverHelloCipherSuiteOffset + 1] = 0x01;
            }

            return datagram;
        }

        private static byte[] TamperFirstFinished(byte[] datagram)
        {
            if (datagram.Length > DtlsHandshakeCodec.HandshakeHeaderLength &&
                datagram[0] == (byte)DtlsHandshakeType.Finished)
            {
                datagram[^1] ^= 0xff;
            }

            return datagram;
        }

        private static DtlsHandshakeContext CreateContext(
            DtlsProfile profile,
            DtlsEndpointRole role,
            Certificate certificate,
            ICertificateValidatorEx validator)
        {
            var options = new DtlsTransportOptions
            {
                PeerCertificateValidator = validator,
                RequireHelloRetryRequestCookie = true
            };
            options.LocalCertificates.Add(certificate);
            return CreateContext(profile, role, options, validator);
        }

        private static DtlsHandshakeContext CreateContext(
            DtlsProfile profile,
            DtlsEndpointRole role,
            DtlsTransportOptions options,
            ICertificateValidatorEx validator)
        {
            return new DtlsHandshakeContext(
                profile,
                options,
                validator,
                role,
                CreateEndpoint(profile),
                TimeProvider.System);
        }

        private static UdpEndpoint CreateEndpoint(DtlsProfile profile)
        {
            return new UdpEndpoint(
                IPAddress.Loopback,
                4843,
                UdpAddressType.Unicast,
                "opc.dtls://localhost:4843",
                true,
                profile.Name);
        }

        /// <summary>
        /// Creates a publisher/client through the default factory without resolving or connecting a socket.
        /// </summary>
        private static ValueTask<IDtlsContext> CreateFactoryClientAsync(
            DtlsProfile profile,
            UdpEndpoint endpoint,
            ICertificateValidatorEx validator,
            Certificate? clientCertificate = null)
        {
            var options = new DtlsTransportOptions { PeerCertificateValidator = validator };
            if (clientCertificate is not null)
            {
                options.LocalCertificates.Add(clientCertificate);
            }

            var factory = new DefaultDtlsContextFactory(
                Options.Create(options), new DtlsProfileRegistry(), validator);
            return factory.CreateAsync(
                new PubSubConnectionDataType
                {
                    Name = "identity-bound-publisher",
                    WriterGroups = [new WriterGroupDataType { Name = "publisher" }]
                },
                endpoint,
                profile,
                NUnitTelemetryContext.Create(),
                TimeProvider.System);
        }

        /// <summary>
        /// Cancels and observes the peer that is still waiting after a deliberately rejected handshake.
        /// </summary>
        private static async Task CancelPeerHandshakeAsync(Task peerTask, CancellationTokenSource cancellation)
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await peerTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        }

        private static DtlsProfile ResolveOrIgnore(string profileName)
        {
            var registry = new DtlsProfileRegistry();
            if (!registry.TryResolve(profileName, out DtlsProfile? profile))
            {
                Assert.Ignore($"DTLS profile '{profileName}' is not available from this platform BCL.");
            }
            return profile!;
        }

        /// <summary>
        /// Creates an ephemeral ECC certificate with independent DNS and IP subject alternative names.
        /// </summary>
        private static Certificate CreateEcdsaCertificate(
            DtlsNamedCurve curve,
            string? dnsName = "localhost",
            string? ipAddress = null,
            string commonName = "dtls-handshake")
        {
            using var ecdsa = ECDsa.Create(ToEccCurve(curve));
            var request = new CertificateRequest($"CN={commonName}", ecdsa, GetHash(curve));
            if (dnsName is not null || ipAddress is not null)
            {
                var subjectAltName = new SubjectAlternativeNameBuilder();
                if (dnsName is not null)
                {
                    subjectAltName.AddDnsName(dnsName);
                }
                if (ipAddress is not null)
                {
                    subjectAltName.AddIpAddress(IPAddress.Parse(ipAddress));
                }

                request.CertificateExtensions.Add(subjectAltName.Build());
            }

            return Certificate.From(request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10)));
        }

        private static ECCurve ToEccCurve(DtlsNamedCurve curve)
        {
            return curve switch
            {
                DtlsNamedCurve.NistP256 => ECCurve.NamedCurves.nistP256,
                DtlsNamedCurve.NistP384 => ECCurve.NamedCurves.nistP384,
                DtlsNamedCurve.BrainpoolP256r1 => ECCurve.CreateFromValue("1.3.36.3.3.2.8.1.1.7"),
                DtlsNamedCurve.BrainpoolP384r1 => ECCurve.CreateFromValue("1.3.36.3.3.2.8.1.1.11"),
                _ => throw new NotSupportedException("Unsupported test certificate curve.")
            };
        }

        private static HashAlgorithmName GetHash(DtlsNamedCurve curve)
        {
            return curve is DtlsNamedCurve.NistP384 or DtlsNamedCurve.BrainpoolP384r1
                ? HashAlgorithmName.SHA384
                : HashAlgorithmName.SHA256;
        }

        /// <summary>
        /// In-memory <see cref="IDtlsDatagramChannel"/> used to drive both ends of a DTLS handshake in tests.
        /// </summary>
        private sealed class InMemoryDtlsDatagramChannel :
            IDtlsDatagramChannel,
            IDtlsAuthenticatedPeerChannel
        {
            private InMemoryDtlsDatagramChannel(
                Channel<DtlsDatagram> inbound,
                Channel<DtlsDatagram> outbound,
                IPEndPoint localEndpoint,
                IPEndPoint remoteEndpoint,
                Func<byte[], byte[]>? outboundTransform,
                Func<byte[], IPEndPoint, IPEndPoint>? outboundSourceSelector)
            {
                m_inbound = inbound;
                m_outbound = outbound;
                m_localEndpoint = localEndpoint;
                RemoteEndpoint = remoteEndpoint;
                m_outboundTransform = outboundTransform;
                m_outboundSourceSelector = outboundSourceSelector;
            }

            /// <inheritdoc/>
            public IPEndPoint? RemoteEndpoint { get; }

            public IPEndPoint? AuthenticatedPeer { get; private set; }

            /// <summary>
            /// Creates a connected client/server channel pair backed by in-memory queues.
            /// </summary>
            public static (InMemoryDtlsDatagramChannel Client, InMemoryDtlsDatagramChannel Server) CreatePair(
                Func<byte[], byte[]>? clientToServerTransform = null,
                Func<byte[], byte[]>? serverToClientTransform = null,
                Func<byte[], IPEndPoint, IPEndPoint>? clientToServerSourceSelector = null,
                Func<byte[], IPEndPoint, IPEndPoint>? serverToClientSourceSelector = null)
            {
                var clientInbound = Channel.CreateUnbounded<DtlsDatagram>();
                var serverInbound = Channel.CreateUnbounded<DtlsDatagram>();
                var clientEndpoint = new IPEndPoint(IPAddress.Loopback, 55000);
                var serverEndpoint = new IPEndPoint(IPAddress.Loopback, 4843);
                var client = new InMemoryDtlsDatagramChannel(
                    clientInbound,
                    serverInbound,
                    clientEndpoint,
                    serverEndpoint,
                    clientToServerTransform,
                    clientToServerSourceSelector);
                var server = new InMemoryDtlsDatagramChannel(
                    serverInbound,
                    clientInbound,
                    serverEndpoint,
                    clientEndpoint,
                    serverToClientTransform,
                    serverToClientSourceSelector);
                return (client, server);
            }

            /// <inheritdoc/>
            public ValueTask SendAsync(
                ReadOnlyMemory<byte> datagram,
                IPEndPoint? destination = null,
                CancellationToken cancellationToken = default)
            {
                _ = destination;
                byte[] copy = datagram.ToArray();
                if (m_outboundTransform is not null)
                {
                    copy = m_outboundTransform(copy);
                }

                IPEndPoint source = m_outboundSourceSelector?.Invoke(copy, m_localEndpoint)
                    ?? m_localEndpoint;
                return m_outbound.Writer.WriteAsync(
                    new DtlsDatagram(copy, source),
                    cancellationToken);
            }

            /// <inheritdoc/>
            public ValueTask<DtlsDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
            {
                return m_inbound.Reader.ReadAsync(cancellationToken);
            }

            void IDtlsAuthenticatedPeerChannel.SetAuthenticatedPeer(IPEndPoint peer)
            {
                AuthenticatedPeer = new IPEndPoint(peer.Address, peer.Port);
            }

            private readonly Channel<DtlsDatagram> m_inbound;
            private readonly Channel<DtlsDatagram> m_outbound;
            private readonly IPEndPoint m_localEndpoint;
            private readonly Func<byte[], byte[]>? m_outboundTransform;
            private readonly Func<byte[], IPEndPoint, IPEndPoint>? m_outboundSourceSelector;
        }

        /// <summary>
        /// Channel wrapper that lets a test act before each outbound datagram
        /// of a peer; the callback returns whether the datagram is sent.
        /// </summary>
        private sealed class InterceptingChannel : IDtlsDatagramChannel
        {
            public InterceptingChannel(
                IDtlsDatagramChannel inner,
                Func<int, IDtlsDatagramChannel, CancellationToken, ValueTask<bool>> beforeSend)
            {
                m_inner = inner;
                m_beforeSend = beforeSend;
            }

            /// <inheritdoc/>
            public IPEndPoint? RemoteEndpoint => m_inner.RemoteEndpoint;

            /// <inheritdoc/>
            public async ValueTask SendAsync(
                ReadOnlyMemory<byte> datagram,
                IPEndPoint? destination = null,
                CancellationToken cancellationToken = default)
            {
                int index = m_sent++;
                if (await m_beforeSend(index, m_inner, cancellationToken).ConfigureAwait(false))
                {
                    await m_inner.SendAsync(datagram, destination, cancellationToken).ConfigureAwait(false);
                }
            }

            /// <summary>
            /// Message sequence of every handshake frame the peer received.
            /// </summary>
            public List<ushort> ReceivedSequences { get; } = [];

            /// <inheritdoc/>
            public async ValueTask<DtlsDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
            {
                DtlsDatagram datagram = await m_inner.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                ReceivedSequences.Add(DtlsHandshakeCodec.DecodeFrame(datagram.Payload.Span).MessageSequence);
                return datagram;
            }

            private readonly IDtlsDatagramChannel m_inner;
            private readonly Func<int, IDtlsDatagramChannel, CancellationToken, ValueTask<bool>> m_beforeSend;
            private int m_sent;
        }

        /// <summary>
        /// In-memory network with one server socket and any number of peers,
        /// each with its own source endpoint; the server routes by destination.
        /// </summary>
        private sealed class RoutedDtlsNetwork
        {
            public RoutedDtlsNetwork()
            {
                Server = new ServerChannel(this);
            }

            public ServerChannel Server { get; }

            public IDtlsDatagramChannel CreatePeer(IPEndPoint endpoint)
            {
                var inbound = Channel.CreateUnbounded<DtlsDatagram>();
                m_peers[endpoint] = inbound;
                return new PeerChannel(this, endpoint, inbound);
            }

            public sealed class ServerChannel : IDtlsDatagramChannel, IDtlsAuthenticatedPeerChannel
            {
                public ServerChannel(RoutedDtlsNetwork network)
                {
                    m_network = network;
                }

                /// <inheritdoc/>
                public IPEndPoint? RemoteEndpoint => null;

                public IPEndPoint? AuthenticatedPeer { get; private set; }

                /// <inheritdoc/>
                public ValueTask SendAsync(
                    ReadOnlyMemory<byte> datagram,
                    IPEndPoint? destination = null,
                    CancellationToken cancellationToken = default)
                {
                    if (destination is null ||
                        !m_network.m_peers.TryGetValue(destination, out Channel<DtlsDatagram>? peer))
                    {
                        return default;
                    }
                    return peer.Writer.WriteAsync(
                        new DtlsDatagram(datagram.ToArray(), s_serverEndpoint),
                        cancellationToken);
                }

                /// <inheritdoc/>
                public ValueTask<DtlsDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
                {
                    return m_network.m_serverInbound.Reader.ReadAsync(cancellationToken);
                }

                void IDtlsAuthenticatedPeerChannel.SetAuthenticatedPeer(IPEndPoint peer)
                {
                    AuthenticatedPeer = new IPEndPoint(peer.Address, peer.Port);
                }

                private readonly RoutedDtlsNetwork m_network;
            }

            private sealed class PeerChannel : IDtlsDatagramChannel
            {
                public PeerChannel(RoutedDtlsNetwork network, IPEndPoint endpoint, Channel<DtlsDatagram> inbound)
                {
                    m_network = network;
                    m_endpoint = endpoint;
                    m_inbound = inbound;
                }

                /// <inheritdoc/>
                public IPEndPoint? RemoteEndpoint => s_serverEndpoint;

                /// <inheritdoc/>
                public ValueTask SendAsync(
                    ReadOnlyMemory<byte> datagram,
                    IPEndPoint? destination = null,
                    CancellationToken cancellationToken = default)
                {
                    return m_network.m_serverInbound.Writer.WriteAsync(
                        new DtlsDatagram(datagram.ToArray(), m_endpoint),
                        cancellationToken);
                }

                /// <inheritdoc/>
                public ValueTask<DtlsDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
                {
                    return m_inbound.Reader.ReadAsync(cancellationToken);
                }

                private readonly RoutedDtlsNetwork m_network;
                private readonly IPEndPoint m_endpoint;
                private readonly Channel<DtlsDatagram> m_inbound;
            }

            private static readonly IPEndPoint s_serverEndpoint = new(IPAddress.Loopback, 4843);
            private readonly Channel<DtlsDatagram> m_serverInbound = Channel.CreateUnbounded<DtlsDatagram>();
            private readonly ConcurrentDictionary<IPEndPoint, Channel<DtlsDatagram>> m_peers = new();
        }

        /// <summary>
        /// Test channel that answers every ClientHello with a HelloRetryRequest so the client HRR cap
        /// (RFC 8446 §4.1.4 — at most one HelloRetryRequest) can be exercised.
        /// </summary>
        private sealed class AlwaysHelloRetryRequestChannel : IDtlsDatagramChannel
        {
            public AlwaysHelloRetryRequestChannel(DtlsProfile profile)
            {
                m_helloRetryRequest = DtlsHandshakeCodec.EncodeFrame(
                    DtlsHandshakeType.ServerHello,
                    0,
                    DtlsHandshakeCodec.EncodeServerHello(new DtlsServerHello(
                        new byte[32],
                        new byte[32],
                        profile.CipherSuite,
                        DtlsHelloExtensions.CreateDefault([profile.KeyExchangeCurve], [], new byte[16]))));
            }

            /// <inheritdoc/>
            public IPEndPoint? RemoteEndpoint => new(IPAddress.Loopback, 4843);

            /// <inheritdoc/>
            public ValueTask SendAsync(
                ReadOnlyMemory<byte> datagram,
                IPEndPoint? destination = null,
                CancellationToken cancellationToken = default)
            {
                _ = datagram;
                _ = destination;
                return default;
            }

            /// <inheritdoc/>
            public ValueTask<DtlsDatagram> ReceiveAsync(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new ValueTask<DtlsDatagram>(new DtlsDatagram(m_helloRetryRequest, RemoteEndpoint));
            }

            private readonly byte[] m_helloRetryRequest;
        }
    }
}
