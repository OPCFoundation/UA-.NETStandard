// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    [TestFixture]
    [Category("TcpTransport")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class UaSCBinaryLoopbackTests
    {
        private static readonly ICertificateFactory s_certificateFactory = DefaultCertificateFactory.Instance;

        [Test]
        [CancelAfter(15000)]
        public async Task ClientAndTcpListenerExchangeRequestAndCloseAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Uri endpointUrl = new($"opc.tcp://127.0.0.1:{GetFreeTcpPort()}");
            EndpointDescription endpoint = CreateEndpoint(endpointUrl);
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 5000;
            configuration.MaxMessageSize = 64 * 1024;
            configuration.MaxBufferSize = 64 * 1024;
            configuration.ChannelLifetime = 60000;
            configuration.SecurityTokenLifetime = 60000;
            var callback = new EchoCallback();
            var certificateRegistry = new Mock<ICertificateRegistry>();
            certificateRegistry
                .Setup(r => r.AcquireApplicationCertificateBySecurityPolicy(It.IsAny<string>()))
                .Returns((CertificateEntry?)null);

            await using var listener = new TcpTransportListener(telemetry);
            await listener.OpenAsync(
                endpointUrl,
                new TransportListenerSettings
                {
                    Descriptions = new List<EndpointDescription> { endpoint },
                    Configuration = configuration,
                    ServerCertificates = certificateRegistry.Object,
                    NamespaceUris = new NamespaceTable(),
                    Factory = EncodeableFactory.Create(),
                    MaxChannelCount = 10
                },
                callback,
                CancellationToken.None).ConfigureAwait(false);

            using var channel = new UaSCUaBinaryTransportChannel(new TcpByteTransportFactory(telemetry), telemetry)
            {
                OperationTimeout = 5000
            };
            await channel.OpenAsync(
                endpointUrl,
                new TransportChannelSettings
                {
                    Description = endpoint,
                    Configuration = configuration,
                    NamespaceUris = new NamespaceTable(),
                    Factory = EncodeableFactory.Create()
                },
                CancellationToken.None).ConfigureAwait(false);

            IServiceResponse response = await channel.SendRequestAsync(
                new ReadRequest
                {
                    RequestHeader = new RequestHeader { TimeoutHint = 5000 },
                    NodesToRead = new ArrayOf<ReadValueId>()
                },
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response, Is.InstanceOf<ReadResponse>());
            Assert.That(callback.RequestCount, Is.EqualTo(1));
            Assert.That(channel.EndpointDescription.EndpointUrl, Is.EqualTo(endpointUrl.ToString()));
            Assert.That(channel.EndpointConfiguration.OperationTimeout, Is.EqualTo(configuration.OperationTimeout));
            Assert.That(channel.MessageContext, Is.Not.Null);
            Assert.That(channel.CurrentToken, Is.Not.Null);
            Assert.That(channel.SupportedFeatures, Is.Not.EqualTo(TransportChannelFeatures.None));

            using TransportChannelBinding binding = await ((ITransportChannelBindingProvider)channel)
                .CreateTransportBindingAsync(CancellationToken.None).ConfigureAwait(false);
            await Assert.ThatAsync(
                async () => await ResponsePolicyChannel.SendAsync(
                    binding,
                    new ReadRequest(),
                    new TestResponseContextFactory(maxMessageSize: 1),
                    CancellationToken.None).ConfigureAwait(false),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            Assert.That(callback.RequestCount, Is.EqualTo(2), "The response limit must not affect request encoding.");
            Assert.That(binding.IsCurrent, Is.True);
            Assert.That(channel.MessageContext.MaxMessageSize, Is.EqualTo(configuration.MaxMessageSize));

            await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            await listener.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// The activity of a request is tagged with the service when it starts,
        /// so a sampler can tell the services apart, and it keeps its name, kind
        /// and the parent that was current when the request was sent.
        /// </summary>
        [Test]
        [CancelAfter(15000)]
        public async Task SendRequestActivityIsTaggedWithTheServiceWhenItStartsAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Uri endpointUrl = new($"opc.tcp://127.0.0.1:{GetFreeTcpPort()}");
            EndpointDescription endpoint = CreateEndpoint(endpointUrl);
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 5000;
            var certificateRegistry = new Mock<ICertificateRegistry>();
            certificateRegistry
                .Setup(r => r.AcquireApplicationCertificateBySecurityPolicy(It.IsAny<string>()))
                .Returns((CertificateEntry?)null);

            await using var listener = new TcpTransportListener(telemetry);
            await listener.OpenAsync(
                endpointUrl,
                new TransportListenerSettings
                {
                    Descriptions = new List<EndpointDescription> { endpoint },
                    Configuration = configuration,
                    ServerCertificates = certificateRegistry.Object,
                    NamespaceUris = new NamespaceTable(),
                    Factory = EncodeableFactory.Create(),
                    MaxChannelCount = 10
                },
                new EchoCallback(),
                CancellationToken.None).ConfigureAwait(false);

            using var channel = new UaSCUaBinaryTransportChannel(new TcpByteTransportFactory(telemetry), telemetry)
            {
                OperationTimeout = 5000
            };
            await channel.OpenAsync(
                endpointUrl,
                CreateChannelSettings(endpoint, configuration),
                CancellationToken.None).ConfigureAwait(false);

            using (var recorder = new RequestActivityRecorder())
            {
                await channel.SendRequestAsync(
                    new ReadRequest
                    {
                        RequestHeader = new RequestHeader { TimeoutHint = 5000 },
                        NodesToRead = new ArrayOf<ReadValueId>()
                    },
                    CancellationToken.None).ConfigureAwait(false);

                recorder.AssertSingleRequestActivity("Read");
            }

            await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            await listener.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        [TestCase(SecurityPolicies.Basic256Sha256)]
        [TestCase(SecurityPolicies.Basic256)]
        [TestCase(SecurityPolicies.Aes128_Sha256_RsaOaep)]
        [TestCase(SecurityPolicies.Aes256_Sha256_RsaPss)]
        [CancelAfter(15000)]
        public async Task SecureClientAndTcpListenerExchangeSignedEncryptedRequestAsync(string securityPolicyUri)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using Certificate serverCertificate = s_certificateFactory.CreateCertificate("CN=server").CreateForRSA();
            using Certificate clientCertificate = s_certificateFactory.CreateCertificate("CN=client").CreateForRSA();
            using var serverChain = new CertificateCollection();
            using var clientChain = new CertificateCollection();
            Uri endpointUrl = new($"opc.tcp://127.0.0.1:{GetFreeTcpPort()}");
            EndpointDescription endpoint = CreateEndpoint(endpointUrl);
            endpoint.SecurityMode = MessageSecurityMode.SignAndEncrypt;
            endpoint.SecurityPolicyUri = securityPolicyUri;
            endpoint.ServerCertificate = serverCertificate.RawData.ToByteString();
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 5000;
            configuration.MaxMessageSize = 64 * 1024;
            configuration.MaxBufferSize = 64 * 1024;
            configuration.ChannelLifetime = 60000;
            configuration.SecurityTokenLifetime = 60000;
            var callback = new EchoCallback();
            var certificateRegistry = new Mock<ICertificateRegistry>();
            certificateRegistry.SetupGet(r => r.SendCertificateChain).Returns(false);
            certificateRegistry
                .Setup(r => r.AcquireApplicationCertificateBySecurityPolicy(securityPolicyUri))
                .Returns(() => new CertificateEntry(
                    serverCertificate,
                    serverChain,
                    ObjectTypeIds.RsaSha256ApplicationCertificateType));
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
                callback,
                CancellationToken.None).ConfigureAwait(false);

            using var channel = new UaSCUaBinaryTransportChannel(new TcpByteTransportFactory(telemetry), telemetry)
            {
                OperationTimeout = 5000
            };
            await channel.OpenAsync(
                endpointUrl,
                new TransportChannelSettings
                {
                    Description = endpoint,
                    Configuration = configuration,
                    ClientCertificate = clientCertificate,
                    ClientCertificateChain = clientChain,
                    ServerCertificate = serverCertificate,
                    CertificateValidator = validator.Object,
                    NamespaceUris = new NamespaceTable(),
                    Factory = EncodeableFactory.Create()
                },
                CancellationToken.None).ConfigureAwait(false);

            IServiceResponse response = await channel.SendRequestAsync(
                new ReadRequest
                {
                    RequestHeader = new RequestHeader { TimeoutHint = 5000 },
                    NodesToRead = new ArrayOf<ReadValueId>()
                },
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response, Is.InstanceOf<ReadResponse>());
            Assert.That(callback.RequestCount, Is.EqualTo(1));
            Assert.That(channel.ClientChannelCertificate, Is.EqualTo(clientCertificate.RawData));
            Assert.That(channel.ServerChannelCertificate, Is.EqualTo(serverCertificate.RawData));
            Assert.That(channel.ChannelThumbprint, Is.Not.Empty);

            await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            await listener.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        [Test]
        [CancelAfter(30000)]
        public async Task SecureClientAndTcpListenerKeepChunkOrderUnderConcurrentRequestsAsync()
        {
            const int requestCount = 60;

            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using Certificate serverCertificate = s_certificateFactory.CreateCertificate("CN=server").CreateForRSA();
            using Certificate clientCertificate = s_certificateFactory.CreateCertificate("CN=client").CreateForRSA();
            using var serverChain = new CertificateCollection();
            using var clientChain = new CertificateCollection();
            Uri endpointUrl = new($"opc.tcp://127.0.0.1:{GetFreeTcpPort()}");
            EndpointDescription endpoint = CreateEndpoint(endpointUrl);
            endpoint.SecurityMode = MessageSecurityMode.SignAndEncrypt;
            endpoint.SecurityPolicyUri = SecurityPolicies.Basic256Sha256;
            endpoint.ServerCertificate = serverCertificate.RawData.ToByteString();
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 20000;
            configuration.MaxMessageSize = 64 * 1024;
            configuration.MaxBufferSize = 8 * 1024;
            configuration.ChannelLifetime = 60000;
            configuration.SecurityTokenLifetime = 60000;
            var callback = new EchoCallback();
            var certificateRegistry = new Mock<ICertificateRegistry>();
            certificateRegistry.SetupGet(r => r.SendCertificateChain).Returns(false);
            certificateRegistry
                .Setup(r => r.AcquireApplicationCertificateBySecurityPolicy(endpoint.SecurityPolicyUri))
                .Returns(() => new CertificateEntry(
                    serverCertificate,
                    serverChain,
                    ObjectTypeIds.RsaSha256ApplicationCertificateType));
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
                callback,
                CancellationToken.None).ConfigureAwait(false);

            using var channel = new UaSCUaBinaryTransportChannel(new TcpByteTransportFactory(telemetry), telemetry)
            {
                OperationTimeout = 20000
            };
            await channel.OpenAsync(
                endpointUrl,
                new TransportChannelSettings
                {
                    Description = endpoint,
                    Configuration = configuration,
                    ClientCertificate = clientCertificate,
                    ClientCertificateChain = clientChain,
                    ServerCertificate = serverCertificate,
                    CertificateValidator = validator.Object,
                    NamespaceUris = new NamespaceTable(),
                    Factory = EncodeableFactory.Create()
                },
                CancellationToken.None).ConfigureAwait(false);

            // Every request is large enough to be split into several chunks, and
            // they are issued together. Sequence numbers are assigned while the
            // channel gate is held, so a chunk that reaches the wire out of the
            // order in which it was numbered is rejected by the peer with
            // BadSequenceNumberInvalid and fails this test.
            var nodesToRead = new ArrayOf<ReadValueId>(
                Enumerable
                    .Range(0, 400)
                    .Select(i => new ReadValueId
                    {
                        NodeId = new NodeId($"a-node-identifier-long-enough-to-fill-chunks-{i}", 3),
                        AttributeId = Attributes.Value
                    })
                    .ToArray());

            var requests = new Task<IServiceResponse>[requestCount];
            for (int i = 0; i < requestCount; i++)
            {
                requests[i] = channel.SendRequestAsync(
                    new ReadRequest
                    {
                        RequestHeader = new RequestHeader { TimeoutHint = 20000 },
                        NodesToRead = nodesToRead
                    },
                    CancellationToken.None).AsTask();
            }

            IServiceResponse[] responses = await Task.WhenAll(requests).ConfigureAwait(false);

            Assert.That(responses, Has.Length.EqualTo(requestCount));
            Assert.That(responses, Is.All.InstanceOf<ReadResponse>());
            Assert.That(callback.RequestCount, Is.EqualTo(requestCount));

            await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            await listener.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        [Test]
        [CancelAfter(15000)]
        public async Task FailedReconnectDisposesCandidateCertificateHandlesAsync()
        {
            long createdBefore = Certificate.InstancesCreated;
            long disposedBefore = Certificate.InstancesDisposed;
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Certificate serverCertificate = s_certificateFactory
                .CreateCertificate("CN=reconnect-server")
                .CreateForRSA();
            Uri endpointUrl = new($"opc.tcp://127.0.0.1:{GetFreeTcpPort()}");
            EndpointDescription endpoint = CreateEndpoint(endpointUrl);
            endpoint.ServerCertificate = serverCertificate.RawData.ToByteString();
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 5000;
            var certificateRegistry = new Mock<ICertificateRegistry>();
            certificateRegistry
                .Setup(r => r.AcquireApplicationCertificateBySecurityPolicy(It.IsAny<string>()))
                .Returns((CertificateEntry?)null);
            await using var listener = new TcpTransportListener(telemetry);
            var channel = new UaSCUaBinaryTransportChannel(
                new TcpByteTransportFactory(telemetry),
                telemetry)
            {
                OperationTimeout = 5000
            };

            try
            {
                await listener.OpenAsync(
                    endpointUrl,
                    new TransportListenerSettings
                    {
                        Descriptions = new List<EndpointDescription> { endpoint },
                        Configuration = configuration,
                        ServerCertificates = certificateRegistry.Object,
                        NamespaceUris = new NamespaceTable(),
                        Factory = EncodeableFactory.Create(),
                        MaxChannelCount = 10
                    },
                    new EchoCallback(),
                    CancellationToken.None).ConfigureAwait(false);
                await channel.OpenAsync(
                    endpointUrl,
                    new TransportChannelSettings
                    {
                        Description = endpoint,
                        Configuration = configuration,
                        ServerCertificate = serverCertificate,
                        NamespaceUris = new NamespaceTable(),
                        Factory = EncodeableFactory.Create()
                    },
                    CancellationToken.None).ConfigureAwait(false);
                await listener.CloseAsync(CancellationToken.None).ConfigureAwait(false);

                Exception reconnectError = await CaptureExceptionAsync(
                    () => channel.ReconnectAsync(null, CancellationToken.None).AsTask())
                    .ConfigureAwait(false);

                Assert.That(reconnectError, Is.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo((uint)StatusCodes.BadNotConnected)
                    .And.Property(nameof(Exception.InnerException)).TypeOf<SocketException>());
            }
            finally
            {
                channel.Dispose();
                serverCertificate.Dispose();
            }

            Assert.That(
                Certificate.InstancesCreated - createdBefore,
                Is.EqualTo(Certificate.InstancesDisposed - disposedBefore),
                "A failed reconnect must release every AddRef handle on the server certificate.");
        }

        /// <summary>
        /// The channel holds its lock while it connects again, and its Dispose waits for the lock.
        /// The client that owns the channel ends the connect instead.
        /// </summary>
        [Test]
        [CancelAfter(30000)]
        public async Task DisposeOfASessionlessClientEndsAReconnectAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Uri endpointUrl = new($"opc.tcp://127.0.0.1:{GetFreeTcpPort()}");
            EndpointDescription endpoint = CreateEndpoint(endpointUrl);
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            var certificateRegistry = new Mock<ICertificateRegistry>();
            await using var listener = new TcpTransportListener(telemetry);
            await listener.OpenAsync(
                endpointUrl,
                new TransportListenerSettings
                {
                    Descriptions = new List<EndpointDescription> { endpoint },
                    Configuration = configuration,
                    ServerCertificates = certificateRegistry.Object,
                    NamespaceUris = new NamespaceTable(),
                    Factory = EncodeableFactory.Create(),
                    MaxChannelCount = 10
                },
                new EchoCallback(),
                CancellationToken.None).ConfigureAwait(false);

            var connectStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var stalled = new Mock<IUaSCByteTransport>();
            stalled.SetupGet(transport => transport.Implementation).Returns("Test");
            stalled
                .Setup(transport => transport.ConnectAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .Returns((Uri _, CancellationToken ct) => new ValueTask(
                    WaitForCancellationAsync(connectStarted, ct)));
            var tcp = new TcpByteTransportFactory(telemetry);
            int created = 0;
            var factory = new Mock<IUaSCByteTransportFactory>();
            factory.SetupGet(value => value.Implementation).Returns("Test");
            factory
                .Setup(value => value.Create(
                    It.IsAny<BufferManager>(),
                    It.IsAny<int>(),
                    It.IsAny<ITelemetryContext>()))
                .Returns((BufferManager buffers, int size, ITelemetryContext context) =>
                    Interlocked.Increment(ref created) == 1 ? tcp.Create(buffers, size, context) : stalled.Object);
            using var channel = new UaSCUaBinaryTransportChannel(factory.Object, telemetry)
            {
                OperationTimeout = 20000
            };
            await channel.OpenAsync(
                endpointUrl,
                CreateChannelSettings(endpoint, configuration),
                CancellationToken.None).ConfigureAwait(false);
            using var client = new SessionlessClient(channel, telemetry);
            Task reconnect = client.TransportChannel.ReconnectAsync().AsTask();
            await connectStarted.Task.ConfigureAwait(false);

            Task dispose = Task.Run(client.Dispose);
            Task first = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
            Exception failure = await CaptureExceptionAsync(() => reconnect).ConfigureAwait(false);

            Assert.That(first, Is.SameAs(dispose), "Dispose waits for the connection");
            Assert.That(failure, Is.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode))
                .EqualTo((uint)StatusCodes.BadSecureChannelClosed));
            Exception disposed = await CaptureExceptionAsync(
                () => channel.ReconnectAsync(null, CancellationToken.None).AsTask()).ConfigureAwait(false);
            Assert.That(disposed, Is.InstanceOf<ObjectDisposedException>());
        }

        [Test]
        [CancelAfter(15000)]
        public async Task CancelledInitialOpenCanRetryWithFreshTransportAsync()
        {
            var connectStarted = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var firstTransport = new Mock<IUaSCByteTransport>();
            firstTransport.SetupGet(transport => transport.Implementation).Returns("Test");
            firstTransport
                .Setup(transport => transport.ConnectAsync(
                    It.IsAny<Uri>(),
                    It.IsAny<CancellationToken>()))
                .Returns((Uri _, CancellationToken ct) => new ValueTask(
                    WaitForCancellationAsync(connectStarted, ct)));

            var expected = new InvalidOperationException("second transport reached");
            var secondTransport = new Mock<IUaSCByteTransport>();
            secondTransport.SetupGet(transport => transport.Implementation).Returns("Test");
            secondTransport
                .Setup(transport => transport.ConnectAsync(
                    It.IsAny<Uri>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask(Task.FromException(expected)));

            var factory = new Mock<IUaSCByteTransportFactory>();
            factory.SetupGet(value => value.Implementation).Returns("Test");
            factory
                .SetupSequence(value => value.Create(
                    It.IsAny<BufferManager>(),
                    It.IsAny<int>(),
                    It.IsAny<ITelemetryContext>()))
                .Returns(firstTransport.Object)
                .Returns(secondTransport.Object);

            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Uri endpointUrl = new("opc.tcp://127.0.0.1:4840");
            EndpointDescription endpoint = CreateEndpoint(endpointUrl);
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = 5000;
            using var channel = new UaSCUaBinaryTransportChannel(factory.Object, telemetry)
            {
                OperationTimeout = 5000
            };
            using var cts = new CancellationTokenSource();

            Task firstOpen = channel.OpenAsync(
                endpointUrl,
                CreateChannelSettings(endpoint, configuration),
                cts.Token).AsTask();
            await connectStarted.Task.ConfigureAwait(false);
            cts.Cancel();

            Exception cancellation = await CaptureExceptionAsync(() => firstOpen)
                .ConfigureAwait(false);
            Exception retry = await CaptureExceptionAsync(
                () => channel.OpenAsync(
                    endpointUrl,
                    CreateChannelSettings(endpoint, configuration),
                    CancellationToken.None).AsTask()).ConfigureAwait(false);

            Assert.That(cancellation, Is.InstanceOf<OperationCanceledException>());
            Assert.That(retry, Is.SameAs(expected));
            firstTransport.Verify(transport => transport.Close(), Times.AtLeastOnce);
            secondTransport.Verify(transport => transport.Close(), Times.AtLeastOnce);
        }

        private static TransportChannelSettings CreateChannelSettings(
            EndpointDescription endpoint,
            EndpointConfiguration configuration)
        {
            return new TransportChannelSettings
            {
                Description = endpoint,
                Configuration = configuration,
                NamespaceUris = new NamespaceTable(),
                Factory = EncodeableFactory.Create()
            };
        }

        private static async Task<Exception> CaptureExceptionAsync(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return ex;
            }

            throw new AssertionException("Expected the operation to fail.");
        }

        private static async Task WaitForCancellationAsync(
            TaskCompletionSource<bool> connectStarted,
            CancellationToken ct)
        {
            connectStarted.TrySetResult(true);
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }

        private static EndpointDescription CreateEndpoint(Uri endpointUrl)
        {
            return new EndpointDescription
            {
                EndpointUrl = endpointUrl.ToString(),
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None,
                TransportProfileUri = Profiles.UaTcpTransport
            };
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

        private sealed class EchoCallback : ITransportListenerCallback
        {
            public int RequestCount => Volatile.Read(ref m_requestCount);

            public ValueTask<IServiceResponse> ProcessRequestAsync(
                SecureChannelContext secureChannelContext,
                IServiceRequest request,
                CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref m_requestCount);
                Assert.That(secureChannelContext, Is.Not.Null);
                Assert.That(request, Is.InstanceOf<ReadRequest>());
                return new ValueTask<IServiceResponse>(
                    new ReadResponse { ResponseHeader = new ResponseHeader { ServiceResult = StatusCodes.Good } });
            }

            public bool TryGetSecureChannelIdForAuthenticationToken(NodeId authenticationToken, out uint channelId)
            {
                channelId = 0;
                return false;
            }

            public void ReportAuditOpenSecureChannelEvent(
                string globalChannelId,
                EndpointDescription endpointDescription,
                OpenSecureChannelRequest request,
                Certificate clientCertificate,
                Exception exception)
            {
            }

            public void ReportAuditCloseSecureChannelEvent(string globalChannelId, Exception exception)
            {
            }

            public void ReportAuditCertificateEvent(Certificate clientCertificate, Exception exception)
            {
            }

            private int m_requestCount;
        }
    }
}
