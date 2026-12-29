// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if HAS_KESTREL_TCP_LISTENER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    [TestFixture]
    [NonParallelizable]
    public sealed class KestrelAdmissionTests
    {
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task StartupCompletesRestHandshakeBeforeContributorsButPreservesUacpDeadlineAsync(
            bool sharedHost,
            bool uacp)
        {
            var provider = new CountingIsolationProvider();
            var clock = new FakeTimeProvider();
            var admission = new UaScConnectionAdmission(2, null, provider, timeProvider: clock);
            bool contributorCalled = false;
            var contributor = new Mock<IHttpsListenerStartupContributor>();
            contributor.Setup(value => value.Configure(
                It.IsAny<IApplicationBuilder>(), It.IsAny<HttpsTransportListener>()))
                .Callback<IApplicationBuilder, HttpsTransportListener>((branch, _) =>
                    branch.Run(context =>
                    {
                        contributorCalled = true;
                        Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                        Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.EqualTo(uacp ? 1 : 0));
                        context.Response.StatusCode = (int)HttpStatusCode.NoContent;
                        return Task.CompletedTask;
                    }));
            await using var listener = new HttpsTransportListener(
                Utils.UriSchemeHttps, NUnitTelemetryContext.Create(), [contributor.Object]);
            using ServiceProvider services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
            var application = new ApplicationBuilder(services);
            if (sharedHost)
            {
                var shared = new SharedKestrelHost(new SharedHostKey("localhost", 48443), "test-certificate");
                shared.AddListener("/rest", listener);
                new SharedHostStartup().Configure(application, new SharedHostAccessor { Instance = shared });
            }
            else
            {
                new Startup().Configure(application, listener);
            }
            RequestDelegate pipeline = application.Build();
            await using var connection = new TestConnectionContext
            {
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1234)
            };
            await HttpsTransportListener.RunHttpsConnectionAsync(connection, async physical =>
            {
                physical.Features.Set<IHttpRequestFeature>(new HttpRequestFeature());
                physical.Features.Set<IHttpResponseFeature>(new HttpResponseFeature());
                var http = new DefaultHttpContext(physical.Features);
                http.Request.Path = "/rest";
                http.Request.Method = "GET";
                var webSocket = new Mock<IHttpWebSocketFeature>();
                webSocket.SetupGet(value => value.IsWebSocketRequest).Returns(uacp);
                http.Features.Set(webSocket.Object);
                if (uacp)
                {
                    http.Request.Headers["Sec-WebSocket-Protocol"] = Profiles.OpcUaWsSubProtocolUacp;
                }
                await pipeline(http).ConfigureAwait(false);
                Assert.That(contributorCalled, Is.True);
                clock.Advance(TimeSpan.FromMinutes(3));
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(uacp ? 0 : 1));
                if (uacp)
                {
                    await AssertAbortedAsync(connection).ConfigureAwait(false);
                }
                else
                {
                    Assert.That(connection.ConnectionClosed.IsCancellationRequested, Is.False);
                }
            }, admission).ConfigureAwait(false);
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
        }

        [Test]
        public async Task HttpsPhysicalAdmissionPrecedesTlsAndDoesNotCountHttpRequestsAsConnectionsAsync()
        {
            var provider = new CountingIsolationProvider();
            var limiter = new UaScConnectionAdmissionTests.SwitchableLimiter();
            var admission = new UaScConnectionAdmission(2, limiter, provider);
            await using var connection = new TestConnectionContext
            {
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1234)
            };
            await HttpsTransportListener.RunHttpsConnectionAsync(connection, physical =>
            {
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.EqualTo(1));
                var http = new DefaultHttpContext(physical.Features);
                HttpsTransportListener.CompleteHttpHandshake(http);
                Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                HttpsTransportListener.CompleteHttpHandshake(http);
                Assert.That(limiter.Calls, Is.EqualTo(1));
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                return Task.CompletedTask;
            }, admission).ConfigureAwait(false);
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
        }

        [Test]
        public async Task HttpsRuntimeRejectionNeverEntersTlsOrConsumesLegacyTokensAsync()
        {
            var provider = new CountingIsolationProvider(rejectedStage: ResourceIsolationStage.Handshake);
            var limiter = new UaScConnectionAdmissionTests.SwitchableLimiter();
            var admission = new UaScConnectionAdmission(2, limiter, provider);
            await using var connection = new TestConnectionContext();
            int tlsCalls = 0;
            await HttpsTransportListener.RunHttpsConnectionAsync(connection, _ =>
            {
                tlsCalls++;
                return Task.CompletedTask;
            }, admission).ConfigureAwait(false);
            Assert.That(tlsCalls, Is.Zero);
            Assert.That(limiter.Calls, Is.Zero);
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            await AssertAbortedAsync(connection).ConfigureAwait(false);
        }

        [Test]
        public async Task RuntimeOwnerRejectionPrecedesLegacyLimiterAndChannelAllocationAsync()
        {
            var provider = new CountingIsolationProvider(connectionLimit: 2, ownerLimit: 1);
            var limiter = new UaScConnectionAdmissionTests.SwitchableLimiter();
            await using var harness = new HandlerHarness(limiter, provider: provider);
            await using var first = new TestConnectionContext
            {
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1234)
            };
            Task running = harness.Handler.OnConnectedAsync(first);
            try
            {
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.EqualTo(1));
                await using var rejected = new TestConnectionContext
                {
                    RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 5678)
                };
                await harness.Handler.OnConnectedAsync(rejected).ConfigureAwait(false);
                await AssertAbortedAsync(rejected).ConfigureAwait(false);
                Assert.That(limiter.Calls, Is.EqualTo(1));
                Assert.That(harness.Channels, Has.Count.EqualTo(1));
            }
            finally
            {
                first.Abort();
                await running.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
        }

        [Test]
        public async Task RejectAllLimiterPreventsChannelAllocationAsync()
        {
            var limiter = new UaScConnectionAdmissionTests.SwitchableLimiter { Allow = false };
            await using var harness = new HandlerHarness(limiter);
            await using var first = new TestConnectionContext();
            await using var second = new TestConnectionContext();
            await harness.Handler.OnConnectedAsync(first).ConfigureAwait(false);
            await harness.Handler.OnConnectedAsync(second).ConfigureAwait(false);
            Assert.That(limiter.Calls, Is.EqualTo(2));
            Assert.That(harness.Channels, Is.Empty);
            await AssertAbortedAsync(first).ConfigureAwait(false);
            await AssertAbortedAsync(second).ConfigureAwait(false);
        }

        [Test]
        public async Task ConcurrentHandlersReserveOneSlotAndCancellationRecoversItAsync()
        {
            await using var harness = new HandlerHarness();
            await using var first = new TestConnectionContext();
            Task firstHandler = harness.Handler.OnConnectedAsync(first);
            try
            {
                Assert.That(harness.Channels, Has.Count.EqualTo(1));
                await using var second = new TestConnectionContext();
                await harness.Handler.OnConnectedAsync(second).WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                await AssertAbortedAsync(second).ConfigureAwait(false);
                Assert.That(firstHandler.IsCompleted, Is.False);
                Assert.That(harness.Channels, Has.Count.EqualTo(1));
                first.Abort();
                await firstHandler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await using var healthy = new TestConnectionContext();
                Task healthyHandler = harness.Handler.OnConnectedAsync(healthy);
                Assert.That(healthyHandler.IsCompleted, Is.False);
                Assert.That(harness.Channels, Has.Count.EqualTo(1));
                healthy.Abort();
                await healthyHandler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            finally
            {
                first.Abort();
                await firstHandler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ChannelConstructionFailureReturnsReservedCapacityAsync()
        {
            await using var listener = new KestrelTcpTransportListener(NUnitTelemetryContext.Create());
            var admission = new UaScConnectionAdmission(1, null);
            SetField(listener, "m_admission", admission);
            await using var connection = new TestConnectionContext();
            await new KestrelTcpConnectionHandler(listener).OnConnectedAsync(connection)
                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(admission.TryAcquire(null, out UaScConnectionAdmission.Lease? recovered), Is.True);
            recovered!.Dispose();
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReverseHandoffRetainsCapacityUntilTransportCloseOrStopAsync(bool stopListener)
        {
            var provider = new CountingIsolationProvider();
            var clock = new FakeTimeProvider();
            await using var harness = new HandlerHarness(reverse: true, provider: provider, clock: clock);
            await using var connection = new TestConnectionContext();
            var adoption = new TaskCompletionSource<IUaSCByteTransport>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            harness.Listener.ConnectionWaiting += (_, args) =>
            {
                adoption.TrySetResult(((TcpConnectionWaitingEventArgs)args).Transport);
                args.Accepted = true;
                return Task.CompletedTask;
            };
            Task handler = harness.Handler.OnConnectedAsync(connection);
            try
            {
                await connection.SendFrameAsync(WssAdmissionTests.CreateReverseHello()).ConfigureAwait(false);
                IUaSCByteTransport adopted = await adoption.Task.WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
                try
                {
                    await provider.WaitForHandshakeCompletionAsync().ConfigureAwait(false);
                    clock.Advance(TimeSpan.FromMinutes(3));
                    Assert.That(harness.Channels, Is.Empty);
                    Assert.That(handler.IsCompleted, Is.False);
                    Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
                    Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                    Assert.That(harness.Listener.TryAdmitConnection(null, out _), Is.False);
                    if (stopListener)
                    {
                        await harness.Listener.StopAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        adopted.Close();
                    }
                    await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    await AssertAbortedAsync(connection).ConfigureAwait(false);
                    Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
                    if (!stopListener)
                    {
                        Assert.That(harness.Listener.TryAdmitConnection(
                            null, out UaScConnectionAdmission.Lease? recovered), Is.True);
                        recovered!.Dispose();
                    }
                }
                finally
                {
                    adopted.Close();
                }
            }
            finally
            {
                connection.Abort();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ReverseCallbackFailureClosesDetachedTransportAndRecoversCapacityAsync()
        {
            await using var harness = new HandlerHarness(reverse: true);
            await using var connection = new TestConnectionContext();
            harness.Listener.ConnectionWaiting += (_, _) => throw new InvalidOperationException("handoff failed");
            Task handler = harness.Handler.OnConnectedAsync(connection);
            uint id = harness.Channels.Keys.Single();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await harness.Listener.TransferListenerChannelAsync(
                    id, "urn:test:server", new Uri("opc.tcp://localhost:4840")).ConfigureAwait(false));
            await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await AssertAbortedAsync(connection).ConfigureAwait(false);
            Assert.That(harness.Listener.TryAdmitConnection(
                null, out UaScConnectionAdmission.Lease? recovered), Is.True);
            recovered!.Dispose();
        }

        [Test]
        public async Task ConnectionDisposalWaitsForQueuedAbortCallbacksAsync()
        {
            await using var connection = new TestConnectionContext();
            using var release = new ManualResetEventSlim();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = connection.ConnectionClosed.Register(() =>
            {
                entered.TrySetResult(true);
                Assert.That(release.Wait(TimeSpan.FromSeconds(5)), Is.True);
            });
            connection.Abort();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Task disposal = connection.DisposeAsync().AsTask();
                try
                {
                    Assert.That(disposal.IsCompleted, Is.False);
                    connection.Abort();
                    Assert.That(disposal.IsCompleted, Is.False);
                }
                finally
                {
                    release.Set();
                    await disposal.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            finally
            {
                release.Set();
            }
        }

        [Test]
        public async Task LoopbackRejectsLimitedConnectionsThenAcceptsHealthyHelloAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var limiter = new UaScConnectionAdmissionTests.SwitchableLimiter { Allow = false };
            await using var listener = new KestrelTcpTransportListener(telemetry);
            var url = new Uri("opc.tcp://127.0.0.1:0");
            ServiceMessageContext context = ServiceMessageContext.Create(telemetry);
            await listener.OpenAsync(url, new TransportListenerSettings
            {
                Configuration = EndpointConfiguration.Create(),
                Factory = context.Factory,
                NamespaceUris = context.NamespaceUris,
                ServerCertificates = Mock.Of<ICertificateRegistry>(),
                Descriptions = [CreateEndpoint(url)],
                MaxChannelCount = 1,
                ConnectionRateLimiter = limiter
            }, Mock.Of<ITransportListenerCallback>()).ConfigureAwait(false);
            IHost host = GetField<IHost>(listener, "m_host");
            IServer server = host.Services.GetRequiredService<IServer>();
            int port = new Uri(server.Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            for (int i = 0; i < 2; i++)
            {
                await AssertRejectedAsync(port, deadline.Token).ConfigureAwait(false);
            }
            Assert.That(limiter.Calls, Is.EqualTo(2));

            limiter.Allow = true;
            using var healthy = new TcpClient();
            await healthy.ConnectAsync(IPAddress.Loopback, port, deadline.Token).ConfigureAwait(false);
            byte[] hello = CreateHello(context, url);
            await healthy.GetStream().WriteAsync(hello, deadline.Token).ConfigureAwait(false);
            byte[] header = new byte[8];
            await healthy.GetStream().ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
            Assert.That(BitConverter.ToUInt32(header), Is.EqualTo(TcpMessageType.Acknowledge));
            Assert.That(limiter.Calls, Is.EqualTo(3));
            await AssertRejectedAsync(port, deadline.Token).ConfigureAwait(false);
            Assert.That(limiter.Calls, Is.EqualTo(4));
        }

        /// <summary>
        /// OPC 10000-4 5.6.2.1: at MaxChannelCount the server closes the oldest
        /// unused SecureChannel without a Session instead of refusing new clients.
        /// </summary>
        [Test]
        public async Task IdleNoneChannelsAtMaxChannelCountAreReclaimedForANewClientAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            await using var listener = new KestrelTcpTransportListener(telemetry);
            var url = new Uri("opc.tcp://127.0.0.1:0");
            ServiceMessageContext context = ServiceMessageContext.Create(telemetry);
            int port = await OpenLoopbackListenerAsync(listener, url, context, maxChannelCount: 2)
                .ConfigureAwait(false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            using var first = new TcpClient();
            using var second = new TcpClient();
            await OpenNoneChannelAsync(first, port, context, url, deadline.Token).ConfigureAwait(false);
            await OpenNoneChannelAsync(second, port, context, url, deadline.Token).ConfigureAwait(false);

            using var third = new TcpClient();
            await third.ConnectAsync(IPAddress.Loopback, port, deadline.Token).ConfigureAwait(false);
            await third.GetStream().WriteAsync(CreateHello(context, url), deadline.Token).ConfigureAwait(false);
            byte[] header = new byte[8];
            await third.GetStream().ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
            Assert.That(BitConverter.ToUInt32(header), Is.EqualTo(TcpMessageType.Acknowledge));

            // The least recently active channel (the first) was closed to make room.
            await AssertClosedAsync(first.GetStream(), deadline.Token).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Security Basic 128Rsa15 | 008")]
        public async Task IdleOpenChannelIsClosedAfterChannelLifetimeAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            await using var listener = new KestrelTcpTransportListener(telemetry);
            var url = new Uri("opc.tcp://127.0.0.1:0");
            ServiceMessageContext context = ServiceMessageContext.Create(telemetry);
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.ChannelLifetime = 500;
            int port = await OpenLoopbackListenerAsync(listener, url, context, 0, configuration)
                .ConfigureAwait(false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            using var idle = new TcpClient();
            await OpenNoneChannelAsync(idle, port, context, url, deadline.Token).ConfigureAwait(false);
            await AssertClosedAsync(idle.GetStream(), deadline.Token).ConfigureAwait(false);
        }

        [TestCase(0, 0)]
        [TestCase(-1, 0)]
        [TestCase(1, 1000)]
        [TestCase(500, 1000)]
        [TestCase(600000, 300000)]
        public void InactivityDetectPeriodIsDisabledOrBoundedForChannelLifetime(int channelLifetime, int expected)
        {
            Assert.That(
                KestrelTcpTransportListener.GetInactivityDetectPeriod(channelLifetime),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// A ChannelLifetime that is not positive means "unset", as for
        /// TcpTransportListener: no sweep runs and idle channels stay open.
        /// </summary>
        [Test]
        public async Task IdleOpenChannelIsKeptWhenChannelLifetimeIsZeroAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            await using var listener = new KestrelTcpTransportListener(telemetry);
            var url = new Uri("opc.tcp://127.0.0.1:0");
            ServiceMessageContext context = ServiceMessageContext.Create(telemetry);
            EndpointConfiguration configuration = EndpointConfiguration.Create();
            configuration.ChannelLifetime = 0;
            int port = await OpenLoopbackListenerAsync(listener, url, context, 0, configuration)
                .ConfigureAwait(false);
            Assert.That(GetField<ITimer?>(listener, "m_inactivityDetectionTimer"), Is.Null);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            using var idle = new TcpClient();
            await OpenNoneChannelAsync(idle, port, context, url, deadline.Token).ConfigureAwait(false);
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            quiet.CancelAfter(TimeSpan.FromMilliseconds(500));
            Assert.That(
                async () => await idle.GetStream().ReadAsync(new byte[1], quiet.Token).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(
                GetField<ConcurrentDictionary<uint, (TcpListenerChannel Channel, TaskCompletionSource<bool> Done)>>(
                    listener, "m_channels"),
                Has.Count.EqualTo(1));
        }

        /// <summary>
        /// OPC 10000-4 6.5.5: OpenSecureChannel raises an audit event on the
        /// Kestrel-hosted opc.tcp transport like on the raw-socket one.
        /// </summary>
        [Test]
        public async Task OpenSecureChannelReportsAuditEventAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            await using var listener = new KestrelTcpTransportListener(telemetry);
            var url = new Uri("opc.tcp://127.0.0.1:0");
            ServiceMessageContext context = ServiceMessageContext.Create(telemetry);
            var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callback = new Mock<ITransportListenerCallback>();
            callback.Setup(value => value.ReportAuditOpenSecureChannelEvent(
                    It.IsAny<string>(), It.IsAny<EndpointDescription>(), It.IsAny<OpenSecureChannelRequest>(),
                    It.IsAny<Certificate>(), It.IsAny<Exception>()))
                .Callback<string, EndpointDescription, OpenSecureChannelRequest, Certificate, Exception>(
                    (channelId, _, _, _, _) => reported.TrySetResult(channelId));
            int port = await OpenLoopbackListenerAsync(listener, url, context, 0, callback: callback.Object)
                .ConfigureAwait(false);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            using var client = new TcpClient();
            await OpenNoneChannelAsync(client, port, context, url, deadline.Token).ConfigureAwait(false);
            string globalChannelId = await reported.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            Assert.That(globalChannelId, Does.StartWith(listener.ListenerId));
        }

        private static async Task<int> OpenLoopbackListenerAsync(
            KestrelTcpTransportListener listener,
            Uri url,
            ServiceMessageContext context,
            int maxChannelCount,
            EndpointConfiguration? configuration = null,
            ITransportListenerCallback? callback = null)
        {
            await listener.OpenAsync(url, new TransportListenerSettings
            {
                Configuration = configuration ?? EndpointConfiguration.Create(),
                Factory = context.Factory,
                NamespaceUris = context.NamespaceUris,
                ServerCertificates = Mock.Of<ICertificateRegistry>(),
                Descriptions = [CreateEndpoint(url)],
                MaxChannelCount = maxChannelCount
            }, callback ?? Mock.Of<ITransportListenerCallback>()).ConfigureAwait(false);
            IHost host = GetField<IHost>(listener, "m_host");
            IServer server = host.Services.GetRequiredService<IServer>();
            return new Uri(server.Features.Get<IServerAddressesFeature>()!.Addresses.Single()).Port;
        }

        private static async Task OpenNoneChannelAsync(
            TcpClient client,
            int port,
            IServiceMessageContext context,
            Uri url,
            CancellationToken ct)
        {
            await client.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(CreateHello(context, url), ct).ConfigureAwait(false);
            byte[] header = new byte[8];
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            Assert.That(BitConverter.ToUInt32(header), Is.EqualTo(TcpMessageType.Acknowledge));
            await stream.ReadExactlyAsync(new byte[BitConverter.ToInt32(header, 4) - 8], ct).ConfigureAwait(false);

            await stream.WriteAsync(CreateOpenChunk(context), ct).ConfigureAwait(false);
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            Assert.That(BitConverter.ToUInt32(header), Is.EqualTo(TcpMessageType.Open | TcpMessageType.Final));
            await stream.ReadExactlyAsync(new byte[BitConverter.ToInt32(header, 4) - 8], ct).ConfigureAwait(false);
        }

        private static byte[] CreateOpenChunk(IServiceMessageContext context)
        {
            using var body = new MemoryStream();
            BinaryEncoder.EncodeMessage(new OpenSecureChannelRequest
            {
                RequestHeader = new RequestHeader { RequestHandle = 1 },
                RequestType = SecurityTokenRequestType.Issue,
                SecurityMode = MessageSecurityMode.None,
                RequestedLifetime = 60000
            }, body, context, true);
            byte[] buffer = new byte[8192];
            using var encoder = new BinaryEncoder(buffer, 0, buffer.Length, context);
            encoder.WriteUInt32(null, TcpMessageType.Open | TcpMessageType.Final);
            encoder.WriteUInt32(null, 0);
            encoder.WriteUInt32(null, 0);
            encoder.WriteString(null, SecurityPolicies.None);
            encoder.WriteByteString(null, ByteString.Empty);
            encoder.WriteByteString(null, ByteString.Empty);
            encoder.WriteUInt32(null, 1);
            encoder.WriteUInt32(null, 1);
            byte[] encoded = body.ToArray();
            encoder.WriteRawBytes(encoded, 0, encoded.Length);
            int count = encoder.Close();
            BitConverter.GetBytes(count).CopyTo(buffer, 4);
            return buffer.AsSpan(0, count).ToArray();
        }

        private static async Task AssertRejectedAsync(int port, CancellationToken ct)
        {
            using var rejected = new TcpClient();
            try
            {
                await rejected.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or
                SocketError.ConnectionAborted)
            {
                // The rejection may reset the connection before ConnectAsync completes.
                return;
            }
            await AssertClosedAsync(rejected.GetStream(), ct).ConfigureAwait(false);
        }

        private static async Task AssertClosedAsync(NetworkStream stream, CancellationToken ct)
        {
            try
            {
                Assert.That(await stream.ReadAsync(new byte[1], ct).ConfigureAwait(false), Is.Zero);
            }
            catch (IOException ex) when (ex.InnerException is SocketException socket &&
                socket.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
                // Kestrel may reset rather than gracefully close a rejected TCP connection.
            }
        }

        /// <summary>
        /// An HTTP keep-alive connection holds its admission lease between
        /// requests. At capacity, the connection idle longest is closed for a
        /// new one instead of the new one being refused.
        /// </summary>
        [Test]
        public async Task IdleKeepAliveConnectionIsReclaimedForANewConnectionAsync()
        {
            var provider = new CountingIsolationProvider(connectionLimit: 2);
            var admission = new UaScConnectionAdmission(0, null, provider);
            var clock = new FakeTimeProvider();
            var connections = new HttpConnectionActivityRegistry(clock);
            await using var older = new TestConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1) };
            await using var newer = new TestConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 2) };
            await using var incoming = new TestConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 3) };

            Task olderRun = RunKeepAliveConnectionAsync(older, admission, connections, out Task olderServed);
            await olderServed.ConfigureAwait(false);
            clock.Advance(TimeSpan.FromSeconds(1));
            Task newerRun = RunKeepAliveConnectionAsync(newer, admission, connections, out Task newerServed);
            await newerServed.ConfigureAwait(false);
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(2));
            Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);

            bool admitted = false;
            await HttpsTransportListener.RunHttpsConnectionAsync(incoming, _ =>
            {
                admitted = true;
                return Task.CompletedTask;
            }, admission, connections.TryReclaimIdle, null, connections).ConfigureAwait(false);

            Assert.That(admitted, Is.True);
            await AssertAbortedAsync(older).ConfigureAwait(false);
            Assert.That(newer.ConnectionClosed.IsCancellationRequested, Is.False);
            await olderRun.ConfigureAwait(false);
            newer.Abort();
            await newerRun.ConfigureAwait(false);
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            Assert.That(connections.Count, Is.Zero);
        }

        /// <summary>
        /// A connection with a request in flight (an HTTP request, or the
        /// upgrade request of a WebSocket for the socket's lifetime) is never
        /// reclaimed as an idle HTTP connection.
        /// </summary>
        [Test]
        public async Task ConnectionWithRequestInFlightIsNotReclaimedAsync()
        {
            var provider = new CountingIsolationProvider(connectionLimit: 1);
            var admission = new UaScConnectionAdmission(0, null, provider);
            var connections = new HttpConnectionActivityRegistry();
            await using var busy = new TestConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1) };
            await using var incoming = new TestConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 2) };
            var inFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            Task busyRun = HttpsTransportListener.RunHttpsConnectionAsync(busy, physical =>
                HttpsTransportListener.RunHttpRequestAsync(new DefaultHttpContext(physical.Features), () =>
                {
                    inFlight.TrySetResult(true);
                    return release.Task;
                }), admission, connections.TryReclaimIdle, null, connections);
            await inFlight.Task.ConfigureAwait(false);

            bool admitted = false;
            await HttpsTransportListener.RunHttpsConnectionAsync(incoming, _ =>
            {
                admitted = true;
                return Task.CompletedTask;
            }, admission, connections.TryReclaimIdle, null, connections).ConfigureAwait(false);

            Assert.That(admitted, Is.False);
            await AssertAbortedAsync(incoming).ConfigureAwait(false);
            Assert.That(busy.ConnectionClosed.IsCancellationRequested, Is.False);
            release.TrySetResult(true);
            await busyRun.ConfigureAwait(false);
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
        }

        /// <summary>
        /// A request whose headers arrive after its idle connection was
        /// reclaimed is not processed.
        /// </summary>
        [Test]
        public async Task RequestOnReclaimedConnectionIsNotProcessedAsync()
        {
            var admission = new UaScConnectionAdmission(0, null, new CountingIsolationProvider());
            var connections = new HttpConnectionActivityRegistry();
            await using var connection = new TestConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1) };
            bool processed = false;
            await HttpsTransportListener.RunHttpsConnectionAsync(connection, physical =>
            {
                Assert.That(connections.TryReclaimIdle(), Is.True);
                return HttpsTransportListener.RunHttpRequestAsync(new DefaultHttpContext(physical.Features), () =>
                {
                    processed = true;
                    return Task.CompletedTask;
                });
            }, admission, connections.TryReclaimIdle, null, connections).ConfigureAwait(false);

            Assert.That(processed, Is.False);
            await AssertAbortedAsync(connection).ConfigureAwait(false);
        }

        /// <summary>
        /// The provider's connection capacity is shared by all listeners of a
        /// server. When it is exhausted by connections of one listener that are
        /// reclaimable, another listener reclaims one of them instead of
        /// refusing its own new connection.
        /// </summary>
        [Test]
        public async Task SharedCapacityIsReclaimedFromAnotherListenerAsync()
        {
            var provider = new CountingIsolationProvider(connectionLimit: 1);
            var https = new UaScConnectionAdmission(0, null, provider);
            var tcp = new UaScConnectionAdmission(0, null, provider);
            var connections = new HttpConnectionActivityRegistry();
            https.SetSharedCapacityReclaimer(connections.TryReclaimIdle);
            try
            {
                await using var idle = new TestConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1) };
                Task idleRun = RunKeepAliveConnectionAsync(idle, https, connections, out Task served);
                await served.ConfigureAwait(false);

                Assert.That(tcp.TryAcquire(new IPEndPoint(IPAddress.Loopback, 2), out UaScConnectionAdmission.Lease? lease), Is.True);
                using (lease)
                {
                    await AssertAbortedAsync(idle).ConfigureAwait(false);
                    await idleRun.ConfigureAwait(false);
                    Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                }
            }
            finally
            {
                https.Stop();
                tcp.Stop();
            }
        }

        /// <summary>
        /// A scope's own channel ceiling cannot be relieved by another listener,
        /// so no other listener's connection is closed for it, also when the
        /// provider capacity is exhausted too; neither is one of a stopped listener.
        /// </summary>
        [Test]
        public void OwnCeilingOrStoppedScopeDoesNotReclaimFromOtherListeners()
        {
            var provider = new CountingIsolationProvider(connectionLimit: 2);
            var https = new UaScConnectionAdmission(0, null, provider);
            var tcp = new UaScConnectionAdmission(1, null, provider);
            var httpsLeases = new List<UaScConnectionAdmission.Lease>();
            int reclaims = 0;
            // Would release a connection of the other listener each time it is asked.
            https.SetSharedCapacityReclaimer(() =>
            {
                reclaims++;
                if (httpsLeases.Count == 0)
                {
                    return false;
                }
                httpsLeases[0].Dispose();
                httpsLeases.RemoveAt(0);
                return true;
            });
            try
            {
                Assert.That(tcp.TryAcquire(new IPEndPoint(IPAddress.Loopback, 1), out UaScConnectionAdmission.Lease? first), Is.True);
                // Established connections, which hold connection capacity only.
                first!.CompleteHandshake();
                using (first)
                {
                    // Only the scope's own ceiling is reached, which another scope cannot relieve.
                    Assert.That(tcp.TryAcquire(new IPEndPoint(IPAddress.Loopback, 2), out _), Is.False);
                    Assert.That(reclaims, Is.Zero);

                    Assert.That(https.TryAcquire(new IPEndPoint(IPAddress.Loopback, 3), out UaScConnectionAdmission.Lease? second), Is.True);
                    second!.CompleteHandshake();
                    httpsLeases.Add(second);
                    // Provider capacity and the own ceiling are both exhausted:
                    // closing the other listener's connection would not admit this one.
                    Assert.That(tcp.TryAcquire(new IPEndPoint(IPAddress.Loopback, 4), out _), Is.False);
                    Assert.That(reclaims, Is.Zero);
                    Assert.That(httpsLeases, Has.Count.EqualTo(1));
                }

                // With headroom under its own ceiling, the other listener is asked.
                Assert.That(https.TryAcquire(new IPEndPoint(IPAddress.Loopback, 5), out UaScConnectionAdmission.Lease? third), Is.True);
                third!.CompleteHandshake();
                httpsLeases.Add(third);
                Assert.That(tcp.TryAcquire(new IPEndPoint(IPAddress.Loopback, 6), out UaScConnectionAdmission.Lease? reclaimed), Is.True);
                using (reclaimed)
                {
                    Assert.That(reclaims, Is.EqualTo(1));
                    Assert.That(httpsLeases, Has.Count.EqualTo(1));
                }

                https.Stop();
                httpsLeases.Clear();
                var other = new UaScConnectionAdmission(0, null, provider);
                Assert.That(other.TryAcquire(new IPEndPoint(IPAddress.Loopback, 7), out UaScConnectionAdmission.Lease? a), Is.True);
                Assert.That(other.TryAcquire(new IPEndPoint(IPAddress.Loopback, 8), out UaScConnectionAdmission.Lease? b), Is.True);
                using (a)
                using (b)
                {
                    Assert.That(tcp.TryAcquire(new IPEndPoint(IPAddress.Loopback, 9), out _), Is.False);
                    Assert.That(reclaims, Is.EqualTo(1), "a stopped scope is no longer asked");
                }
            }
            finally
            {
                https.Stop();
                tcp.Stop();
            }
        }

        /// <summary>
        /// A connection admitted entirely from a protected floor frees no
        /// shared capacity when it closes, so it is not reclaimed for another
        /// owner's connection.
        /// </summary>
        [Test]
        public async Task ProtectedConnectionIsNotReclaimedForSharedCapacityAsync()
        {
            var provider = new CountingIsolationProvider(connectionLimit: 1, protectedOwnerKey: "127.0.0.2");
            var https = new UaScConnectionAdmission(0, null, provider);
            var tcp = new UaScConnectionAdmission(0, null, provider);
            var connections = new HttpConnectionActivityRegistry();
            https.SetSharedCapacityReclaimer(connections.TryReclaimIdle);
            try
            {
                await using var idle = new TestConnectionContext
                {
                    RemoteEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.2"), 1)
                };
                Task idleRun = RunKeepAliveConnectionAsync(idle, https, connections, out Task served);
                await served.ConfigureAwait(false);

                Assert.That(tcp.TryAcquire(new IPEndPoint(IPAddress.Loopback, 2), out _), Is.False);
                Assert.That(connections.TryReclaimIdle(), Is.False);
                Assert.That(idle.ConnectionClosed.IsCancellationRequested, Is.False);

                idle.Abort();
                await idleRun.ConfigureAwait(false);
            }
            finally
            {
                https.Stop();
                tcp.Stop();
            }
        }

        /// <summary>
        /// A listener's own ceiling is relieved by any of its idle connections,
        /// including one admitted from a protected floor.
        /// </summary>
        [Test]
        public async Task ProtectedIdleConnectionRelievesTheListenerCeilingAsync()
        {
            var provider = new CountingIsolationProvider(protectedOwnerKey: "127.0.0.2");
            var admission = new UaScConnectionAdmission(1, null, provider);
            var connections = new HttpConnectionActivityRegistry();
            await using var idle = new TestConnectionContext
            {
                RemoteEndPoint = new IPEndPoint(IPAddress.Parse("127.0.0.2"), 1)
            };
            await using var incoming = new TestConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 2) };
            Task idleRun = RunKeepAliveConnectionAsync(idle, admission, connections, out Task served);
            await served.ConfigureAwait(false);

            bool admitted = false;
            await HttpsTransportListener.RunHttpsConnectionAsync(incoming, _ =>
            {
                admitted = true;
                return Task.CompletedTask;
            }, admission, null, null, connections).ConfigureAwait(false);

            Assert.That(admitted, Is.True);
            await AssertAbortedAsync(idle).ConfigureAwait(false);
            await idleRun.ConfigureAwait(false);
        }

        /// <summary>
        /// Only a channel behind an admission lease that holds shared capacity
        /// is reclaimed for shared capacity; an outbound reverse connection has
        /// no lease and holds none.
        /// </summary>
        [Test]
        public void OnlyLeasedSharedConnectionsRelieveSharedCapacity()
        {
            var provider = new CountingIsolationProvider(protectedOwnerKey: "127.0.0.2");
            var admission = new UaScConnectionAdmission(0, null, provider);
            try
            {
                Assert.That(UaScConnectionAdmission.Lease.CanRelieveSharedCapacity(null), Is.False);
                Assert.That(
                    UaScConnectionAdmission.Lease.CanRelieveSharedCapacity(new Mock<IUaSCByteTransport>().Object),
                    Is.False);
                Assert.That(admission.TryAcquire(new IPEndPoint(IPAddress.Loopback, 1), out UaScConnectionAdmission.Lease? shared), Is.True);
                Assert.That(admission.TryAcquire(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 1), out UaScConnectionAdmission.Lease? floor), Is.True);
                using (shared)
                using (floor)
                {
                    Assert.That(UaScConnectionAdmission.Lease.CanRelieveSharedCapacity(shared), Is.True);
                    Assert.That(UaScConnectionAdmission.Lease.CanRelieveSharedCapacity(floor), Is.False);
                }
            }
            finally
            {
                admission.Stop();
            }
        }

        /// <summary>
        /// A listener that enforces a limit after admission, such as its channel
        /// table, does not reclaim another listener's connection while that
        /// limit would refuse the new connection anyway.
        /// </summary>
        [Test]
        public void ListenerCapacityCheckPrecedesCrossListenerReclaim()
        {
            var provider = new CountingIsolationProvider(connectionLimit: 1);
            var https = new UaScConnectionAdmission(0, null, provider);
            var tcp = new UaScConnectionAdmission(0, null, provider);
            UaScConnectionAdmission.Lease? held = null;
            int reclaims = 0;
            https.SetSharedCapacityReclaimer(() =>
            {
                reclaims++;
                held?.Dispose();
                return held != null;
            });
            bool tableHasRoom = false;
            tcp.SetListenerCapacityCheck(() => tableHasRoom);
            try
            {
                Assert.That(https.TryAcquire(new IPEndPoint(IPAddress.Loopback, 1), out held), Is.True);
                held!.CompleteHandshake();

                Assert.That(tcp.TryAcquire(new IPEndPoint(IPAddress.Loopback, 2), out _), Is.False);
                Assert.That(reclaims, Is.Zero);

                tableHasRoom = true;
                Assert.That(tcp.TryAcquire(new IPEndPoint(IPAddress.Loopback, 3), out UaScConnectionAdmission.Lease? admitted), Is.True);
                admitted!.Dispose();
                Assert.That(reclaims, Is.EqualTo(1));
            }
            finally
            {
                https.Stop();
                tcp.Stop();
            }
        }

        /// <summary>
        /// When only the handshake capacity is exhausted, closing an established
        /// connection frees nothing the new connection needs, so none is closed.
        /// </summary>
        [Test]
        public void HandshakeCapacityOnlyDoesNotReclaimEstablishedConnections()
        {
            var provider = new CountingIsolationProvider(rejectedStage: ResourceIsolationStage.Handshake);
            var https = new UaScConnectionAdmission(0, null, provider);
            var tcp = new UaScConnectionAdmission(0, null, provider);
            int sharedReclaims = 0;
            int idleReclaims = 0;
            https.SetSharedCapacityReclaimer(() =>
            {
                sharedReclaims++;
                return true;
            });
            try
            {
                Assert.That(
                    tcp.TryAcquire(
                        new IPEndPoint(IPAddress.Loopback, 1),
                        out _,
                        tryReclaimIdleConnection: _ =>
                        {
                            idleReclaims++;
                            return true;
                        }),
                    Is.False);
                Assert.That(sharedReclaims, Is.Zero);
                Assert.That(idleReclaims, Is.Zero);
            }
            finally
            {
                https.Stop();
                tcp.Stop();
            }
        }

        /// <summary>
        /// A request stays in flight until its response is complete, not only
        /// until the application pipeline returns, so that its connection is
        /// not reclaimed while the host still finishes the response.
        /// </summary>
        [Test]
        public async Task RequestStaysInFlightUntilResponseCompletedAsync()
        {
            var admission = new UaScConnectionAdmission(0, null, new CountingIsolationProvider());
            var connections = new HttpConnectionActivityRegistry();
            await using var connection = new TestConnectionContext { RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1) };
            var response = new CompletableResponseFeature();
            await HttpsTransportListener.RunHttpsConnectionAsync(connection, async physical =>
            {
                var features = new FeatureCollection(physical.Features);
                features.Set<IHttpResponseFeature>(response);
                await HttpsTransportListener.RunHttpRequestAsync(
                    new DefaultHttpContext(features),
                    () => Task.CompletedTask).ConfigureAwait(false);

                Assert.That(connections.TryReclaimIdle(), Is.False, "the response is not complete yet");
                await response.CompleteAsync().ConfigureAwait(false);
                Assert.That(connections.TryReclaimIdle(), Is.True);
            }, admission, null, null, connections).ConfigureAwait(false);
            await AssertAbortedAsync(connection).ConfigureAwait(false);
        }

        /// <summary>
        /// A response feature that runs its completion callbacks on request.
        /// </summary>
        private sealed class CompletableResponseFeature : HttpResponseFeature
        {
            public override void OnCompleted(Func<object, Task> callback, object state)
            {
                m_completed.Add((callback, state));
            }

            public async Task CompleteAsync()
            {
                foreach ((Func<object, Task> callback, object state) in m_completed)
                {
                    await callback(state).ConfigureAwait(false);
                }
            }

            private readonly List<(Func<object, Task>, object)> m_completed = [];
        }

        /// <summary>
        /// Admits a connection, serves one request on it and keeps it open
        /// like an HTTP keep-alive connection until it is aborted.
        /// </summary>
        private static Task RunKeepAliveConnectionAsync(
            TestConnectionContext connection,
            UaScConnectionAdmission admission,
            HttpConnectionActivityRegistry connections,
            out Task served)
        {
            var requestServed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            served = requestServed.Task;
            return HttpsTransportListener.RunHttpsConnectionAsync(connection, async physical =>
            {
                await HttpsTransportListener.RunHttpRequestAsync(
                    new DefaultHttpContext(physical.Features),
                    () => Task.CompletedTask).ConfigureAwait(false);
                requestServed.TrySetResult(true);
                var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (physical.ConnectionClosed.Register(() => closed.TrySetResult(true)))
                {
                    await closed.Task.ConfigureAwait(false);
                }
            }, admission, connections.TryReclaimIdle, null, connections);
        }

        private static async Task AssertAbortedAsync(ConnectionContext connection)
        {
            var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (connection.ConnectionClosed.Register(() => closed.TrySetResult(true)))
            {
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            Assert.That(connection.ConnectionClosed.IsCancellationRequested, Is.True);
        }

        private static EndpointDescription CreateEndpoint(Uri url)
        {
            return new EndpointDescription
            {
                EndpointUrl = url.ToString(),
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None,
                TransportProfileUri = Profiles.UaTcpTransport
            };
        }

        private static byte[] CreateHello(IServiceMessageContext context, Uri url)
        {
            byte[] buffer = new byte[256];
            using var encoder = new BinaryEncoder(buffer, 0, buffer.Length, context);
            encoder.WriteUInt32(null, TcpMessageType.Hello);
            encoder.WriteUInt32(null, 0);
            encoder.WriteUInt32(null, 0);
            encoder.WriteUInt32(null, 8192);
            encoder.WriteUInt32(null, 8192);
            encoder.WriteUInt32(null, 0);
            encoder.WriteUInt32(null, 0);
            encoder.WriteString(null, url.ToString());
            int count = encoder.Close();
            BitConverter.GetBytes(count).CopyTo(buffer, 4);
            return buffer.AsSpan(0, count).ToArray();
        }

        private static void SetField<T>(KestrelTcpTransportListener listener, string name, T value)
        {
            typeof(KestrelTcpTransportListener).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(listener, value);
        }

        private static T GetField<T>(KestrelTcpTransportListener listener, string name)
        {
            return (T)typeof(KestrelTcpTransportListener)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(listener)!;
        }

        private sealed class HandlerHarness : IAsyncDisposable
        {
            public HandlerHarness(
                IConnectionRateLimiter? limiter = null,
                bool reverse = false,
                IServerResourceIsolationProvider? provider = null,
                TimeProvider? clock = null)
            {
                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                ServiceMessageContext context = ServiceMessageContext.Create(telemetry);
                Listener = new KestrelTcpTransportListener(telemetry);
                SetField(Listener, "m_admission", new UaScConnectionAdmission(
                    1, limiter, provider, timeProvider: clock));
                SetField(Listener, "m_quotas", new ChannelQuotas(context)
                {
                    ResourceIsolationProvider = provider
                });
                SetField(Listener, "m_bufferManager", new BufferManager(DefaultBufferManagerFactory.Instance
                    .Create("kestrel-admission", 65536, telemetry)));
                SetField(Listener, "m_channels", Channels);
                SetField(Listener, "m_descriptions", new List<EndpointDescription>
                {
                    CreateEndpoint(new Uri("opc.tcp://localhost:4840"))
                });
                SetField(Listener, "m_serverCertificates", Mock.Of<ICertificateRegistry>());
                SetField(Listener, "m_reverseConnectListener", reverse);
                Handler = new KestrelTcpConnectionHandler(Listener);
            }

            public KestrelTcpTransportListener Listener { get; }
            public KestrelTcpConnectionHandler Handler { get; }

            public ConcurrentDictionary<uint, (TcpListenerChannel Channel, TaskCompletionSource<bool> Done)> Channels
                { get; } = new();

            public ValueTask DisposeAsync()
            {
                return Listener.DisposeAsync();
            }
        }

        private sealed class DuplexPipe(PipeReader input, PipeWriter output) : IDuplexPipe
        {
            public PipeReader Input { get; } = input;
            public PipeWriter Output { get; } = output;
        }

        /// <summary>
        /// Owns cancellation completion so disposal cannot race queued abort callbacks.
        /// </summary>
        private sealed class TestConnectionContext : DefaultConnectionContext
        {
            public TestConnectionContext()
            {
                ConnectionClosed = m_closed.Token;
                Transport = new DuplexPipe(m_input.Reader, m_output.Writer);
            }

            public override void Abort(ConnectionAbortedException abortReason)
            {
                if (Interlocked.Exchange(ref m_aborting, 1) == 0)
                {
                    _ = CancelConnectionAsync();
                }
            }

            public async ValueTask SendFrameAsync(ReadOnlyMemory<byte> frame)
            {
                await m_input.Writer.WriteAsync(frame).ConfigureAwait(false);
            }

            public override async ValueTask DisposeAsync()
            {
                Abort();
                try
                {
                    await m_abortCompleted.Task.ConfigureAwait(false);
                }
                finally
                {
                    m_closed.Dispose();
                    await m_input.Writer.CompleteAsync().ConfigureAwait(false);
                    await m_input.Reader.CompleteAsync().ConfigureAwait(false);
                    await m_output.Writer.CompleteAsync().ConfigureAwait(false);
                    await m_output.Reader.CompleteAsync().ConfigureAwait(false);
                    await base.DisposeAsync().ConfigureAwait(false);
                }
            }

            private async Task CancelConnectionAsync()
            {
                try
                {
                    await m_closed.CancelAsync().ConfigureAwait(false);
                    m_abortCompleted.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    m_abortCompleted.TrySetException(ex);
                }
            }

            private readonly CancellationTokenSource m_closed = new();

            private readonly TaskCompletionSource<bool> m_abortCompleted =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly Pipe m_input = new();
            private readonly Pipe m_output = new();
            private int m_aborting;
        }
    }
}
#endif
