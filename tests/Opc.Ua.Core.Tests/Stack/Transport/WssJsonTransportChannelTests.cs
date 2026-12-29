// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// Unit tests for <see cref="WssJsonTransportChannel"/> and
    /// <see cref="WssJsonTransportChannelFactory"/>. Covers constructor,
    /// lifecycle (Open / Close / Reconnect / Dispose), property accessors,
    /// and the factory entry-point without exercising the live network.
    /// </summary>
    [TestFixture]
    [Category("WssJsonTransportChannel")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class WssJsonTransportChannelTests
    {
#if NET5_0_OR_GREATER
        private static readonly TimeSpan s_clientWaitTimeout = TimeSpan.FromSeconds(10);
#endif

        private ITelemetryContext m_telemetry = null!;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
        }

        /// <summary>
        /// Constructor must succeed and produce a non-null channel.
        /// </summary>
        [Test]
        public void ConstructorCreatesValidInstance()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            Assert.That(channel, Is.Not.Null);
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannel.UriScheme"/> must equal
        /// the internal pseudo-scheme constant used by <c>ClientChannelManager</c>.
        /// </summary>
        [Test]
        public void UriSchemeMatchesPseudoSchemeConstant()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            Assert.That(channel.UriScheme, Is.EqualTo(WssJsonTransportChannel.PseudoScheme));
        }

        /// <summary>
        /// Before <c>Open</c> is called the channel must report no supported
        /// features (no persistent connection to reconnect over).
        /// </summary>
        [Test]
        public void SupportedFeaturesIsNoneBeforeOpen()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            Assert.That(channel.SupportedFeatures, Is.EqualTo(TransportChannelFeatures.None));
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannel.CurrentToken"/> must return a
        /// value (non-null struct) even before Open.
        /// </summary>
        [Test]
        public void CurrentTokenIsNonNullBeforeOpen()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            ChannelToken token = channel.CurrentToken;
            Assert.That(token, Is.Not.Null);
        }

        /// <summary>
        /// Certificate thumbprints must be empty arrays (not null) before Open.
        /// </summary>
        [Test]
        public void ThumbprintPropertiesReturnEmptyArraysBeforeOpen()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            Assert.That(channel.ChannelThumbprint, Is.Not.Null.And.Empty);
            Assert.That(channel.ClientChannelCertificate, Is.Not.Null.And.Empty);
            Assert.That(channel.ServerChannelCertificate, Is.Not.Null.And.Empty);
        }

        /// <summary>
        /// Accessing <see cref="WssJsonTransportChannel.EndpointDescription"/>
        /// before Open must throw a <see cref="ServiceResultException"/> with
        /// <see cref="StatusCodes.BadNotConnected"/>.
        /// </summary>
        [Test]
        public void EndpointDescriptionBeforeOpenThrowsBadNotConnected()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => _ = channel.EndpointDescription)!;
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNotConnected));
        }

        /// <summary>
        /// Accessing <see cref="WssJsonTransportChannel.EndpointConfiguration"/>
        /// before Open must throw a <see cref="ServiceResultException"/> with
        /// <see cref="StatusCodes.BadNotConnected"/>.
        /// </summary>
        [Test]
        public void EndpointConfigurationBeforeOpenThrowsBadNotConnected()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => _ = channel.EndpointConfiguration)!;
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNotConnected));
        }

        /// <summary>
        /// Accessing <see cref="WssJsonTransportChannel.MessageContext"/>
        /// before Open must throw a <see cref="ServiceResultException"/> with
        /// <see cref="StatusCodes.BadNotConnected"/>.
        /// </summary>
        [Test]
        public void MessageContextBeforeOpenThrowsBadNotConnected()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => _ = channel.MessageContext)!;
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNotConnected));
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannel.SendRequestAsync"/> before Open
        /// must throw <see cref="StatusCodes.BadNotConnected"/>.
        /// </summary>
        [Test]
        public async Task SendRequestAsyncBeforeOpenThrowsBadNotConnected()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel.SendRequestAsync(
                    new ReadRequest(),
                    CancellationToken.None).ConfigureAwait(false)))!;
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNotConnected));
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannel.CloseAsync"/> on a never-opened
        /// channel must complete without throwing.
        /// </summary>
        [Test]
        public async Task CloseAsyncOnNeverOpenedChannelDoesNotThrowAsync()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannel.ReconnectAsync"/> must complete
        /// without throwing (the channel opens fresh connections per-request
        /// so there is nothing persistent to reconnect).
        /// </summary>
        [Test]
        public async Task ReconnectAsyncIsNoopAsync()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            await channel.ReconnectAsync(
                connection: null,
                ct: CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>
        /// Dispose must not throw even when called before Open.
        /// </summary>
        [Test]
        public void DisposeBeforeOpenDoesNotThrow()
        {
            var channel = new WssJsonTransportChannel(m_telemetry);
            Assert.DoesNotThrow(channel.Dispose);
        }

        /// <summary>
        /// Calling Dispose twice must not throw (idempotent contract).
        /// </summary>
        [Test]
        public void DoubleDisposeDoesNotThrow()
        {
            var channel = new WssJsonTransportChannel(m_telemetry);
            channel.Dispose();
            Assert.DoesNotThrow(channel.Dispose);
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannel.OperationTimeout"/> property
        /// must be readable and writable before Open.
        /// </summary>
        [Test]
        public void OperationTimeoutIsReadWriteBeforeOpen()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            channel.OperationTimeout = 5000;
            Assert.That(channel.OperationTimeout, Is.EqualTo(5000));
        }

        /// <summary>
        /// The OnTokenActivated event add/remove accessors must not throw.
        /// </summary>
        [Test]
        public void OnTokenActivatedEventIsAddRemoveSafe()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            ChannelTokenActivatedEventHandler handler = (_, _, _) => { };
            Assert.DoesNotThrow(() => channel.OnTokenActivated += handler);
            Assert.DoesNotThrow(() => channel.OnTokenActivated -= handler);
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannel.OpenAsync(Uri, TransportChannelSettings, CancellationToken)"/>
        /// followed by a property access must return the configured endpoint
        /// description and configuration.
        /// </summary>
        [Test]
        public async Task OpenAsyncStoresSettingsAndExposesPropertiesAsync()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            var url = new Uri("opc.wss://localhost:4840/UA");
            var desc = new EndpointDescription { EndpointUrl = url.ToString() };
            var config = EndpointConfiguration.Create();
            var settings = new TransportChannelSettings
            {
                Description = desc,
                Configuration = config,
                Factory = ServiceMessageContext.CreateEmpty(m_telemetry).Factory,
                NamespaceUris = new NamespaceTable()
            };

            await channel.OpenAsync(url, settings, CancellationToken.None).ConfigureAwait(false);

            Assert.That(channel.EndpointDescription, Is.SameAs(desc));
            Assert.That(channel.EndpointConfiguration, Is.SameAs(config));
            Assert.That(channel.MessageContext, Is.Not.Null);
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannel.OpenAsync(ITransportWaitingConnection, TransportChannelSettings, CancellationToken)"/>
        /// stores settings exactly like the Uri overload.
        /// </summary>
        [Test]
        public async Task OpenAsyncConnectionOverloadStoresSettingsAsync()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            var url = new Uri("opc.wss://localhost:4840/UA");
            var desc = new EndpointDescription { EndpointUrl = url.ToString() };
            var config = EndpointConfiguration.Create();
            var settings = new TransportChannelSettings
            {
                Description = desc,
                Configuration = config,
                Factory = ServiceMessageContext.CreateEmpty(m_telemetry).Factory,
                NamespaceUris = new NamespaceTable()
            };

            var connection = new FakeWaitingConnection(url);
            await channel.OpenAsync(connection, settings, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(channel.EndpointDescription, Is.SameAs(desc));
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannelFactory.UriScheme"/> must equal
        /// the WssJsonTransportChannel pseudo-scheme.
        /// </summary>
        [Test]
        public void FactoryUriSchemeMatchesPseudoScheme()
        {
            var factory = new WssJsonTransportChannelFactory();
            Assert.That(factory.UriScheme, Is.EqualTo(WssJsonTransportChannel.PseudoScheme));
        }

        /// <summary>
        /// <see cref="WssJsonTransportChannelFactory.Create"/> must return
        /// a <see cref="WssJsonTransportChannel"/> instance.
        /// </summary>
        [Test]
        public void FactoryCreateReturnsWssJsonTransportChannel()
        {
            var factory = new WssJsonTransportChannelFactory();
            using ITransportChannel channel = factory.Create(m_telemetry);
            Assert.That(channel, Is.InstanceOf<WssJsonTransportChannel>());
        }

        /// <summary>
        /// <c>OperationTimeout</c> is picked up from the EndpointConfiguration
        /// during <see cref="WssJsonTransportChannel.OpenAsync"/>.
        /// </summary>
        [Test]
        public async Task OpenAsyncSetsOperationTimeoutFromConfigurationAsync()
        {
            using var channel = new WssJsonTransportChannel(m_telemetry);
            var url = new Uri("opc.wss://localhost:4840/UA");
            var config = EndpointConfiguration.Create();
            config.OperationTimeout = 12345;
            var settings = new TransportChannelSettings
            {
                Description = new EndpointDescription { EndpointUrl = url.ToString() },
                Configuration = config,
                Factory = ServiceMessageContext.CreateEmpty(m_telemetry).Factory,
                NamespaceUris = new NamespaceTable()
            };

            await channel.OpenAsync(url, settings, CancellationToken.None).ConfigureAwait(false);

            Assert.That(channel.OperationTimeout, Is.EqualTo(12345));
        }

        /// <summary>
        /// A response that never ends its WebSocket message must be rejected
        /// once it exceeds MaxMessageSize, not buffered until the timeout.
        /// OPC 10000-6 §7.5.2: the connection is closed with status 1009
        /// (MessageTooBig) before the socket is aborted.
        /// </summary>
        [Test]
        public async Task ReceiveMessageAsyncStopsAtMaxMessageSize()
        {
            using var ws = new StreamingWebSocket(endAfter: int.MaxValue);

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WssJsonTransportChannel
                    .ReceiveMessageAsync(ws, 64 * 1024, CancellationToken.None)
                    .ConfigureAwait(false));

            Assert.Multiple(() =>
            {
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(ws.Receives, Is.LessThanOrEqualTo(9));
                Assert.That(ws.SentCloseStatus, Is.EqualTo(WebSocketCloseStatus.MessageTooBig));
                Assert.That(ws.State, Is.EqualTo(WebSocketState.Aborted));
            });
        }

        /// <summary>
        /// A peer that does not take the 1009 Close frame must not hold up the
        /// rejection: the close is bounded and the socket is aborted anyway.
        /// </summary>
        [Test]
        public async Task ReceiveMessageAsyncAbortsWhenTheMessageTooBigCloseStalls()
        {
            using var ws = new StreamingWebSocket(endAfter: int.MaxValue, stallClose: true);

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WssJsonTransportChannel
                    .ReceiveMessageAsync(ws, 64 * 1024, CancellationToken.None)
                    .ConfigureAwait(false));

            Assert.Multiple(() =>
            {
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(ws.SentCloseStatus, Is.EqualTo(WebSocketCloseStatus.MessageTooBig));
                Assert.That(ws.State, Is.EqualTo(WebSocketState.Aborted));
            });
        }

        /// <summary>
        /// A message within the limit, or with no limit, is returned whole.
        /// </summary>
        [TestCase(0)]
        [TestCase(3 * 8192)]
        public async Task ReceiveMessageAsyncReturnsTheWholeMessageAsync(int maxMessageSize)
        {
            using var ws = new StreamingWebSocket(endAfter: 3);

            byte[] message = await WssJsonTransportChannel
                .ReceiveMessageAsync(ws, maxMessageSize, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(message, Has.Length.EqualTo(3 * 8192));
        }

        /// <summary>
        /// Cancelling between two socket operations aborts the socket, so the next operation
        /// fails with a <see cref="WebSocketException"/>. The caller must still see its own
        /// cancellation.
        /// </summary>
        [Test]
        public async Task CancellingBetweenSendAndReceiveThrowsOperationCanceledAsync()
        {
            using var cancellation = new CancellationTokenSource();
            using var ws = new AbortedBetweenOperationsWebSocket(cancellation.Cancel);
            using var channel = new WssJsonTransportChannel(m_telemetry, () => ws);
            await OpenChannelAsync(channel, operationTimeout: 0).ConfigureAwait(false);

            OperationCanceledException ex = (await Assert.CatchAsync<OperationCanceledException>(
                async () => await channel
                    .SendRequestAsync(new ReadRequest(), cancellation.Token)
                    .ConfigureAwait(false)))!;

            Assert.Multiple(() =>
            {
                Assert.That(ws.Receives, Is.EqualTo(1));
                Assert.That(ex.CancellationToken, Is.EqualTo(cancellation.Token));
                Assert.That(ex.InnerException, Is.InstanceOf<WebSocketException>());
            });
        }

        /// <summary>
        /// A request after the connection was closed fails before it is encoded, so that it is
        /// known not to be sent.
        /// </summary>
        [Test]
        public async Task ARequestWithoutAConnectionIsNotEncodedAsync()
        {
            using var cancellation = new CancellationTokenSource();
            using var ws = new AbortedBetweenOperationsWebSocket(cancellation.Cancel);
            using var channel = new WssJsonTransportChannel(m_telemetry, () => ws);
            await OpenChannelAsync(channel, operationTimeout: 0).ConfigureAwait(false);
            await Assert.CatchAsync<OperationCanceledException>(
                async () => await channel
                    .SendRequestAsync(new ReadRequest(), cancellation.Token)
                    .ConfigureAwait(false));
            var body = new SessionlessInvokeBody(
                new WriteRequest(), ServiceMessageContext.Create(m_telemetry), null, null);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel
                    .SendRequestAsync(
                        new SessionlessInvokeRequest { ServiceId = DataTypes.WriteRequest, Request = body },
                        CancellationToken.None)
                    .ConfigureAwait(false)))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNotConnected));
            Assert.That(body.IsEncoded, Is.False);
        }

        /// <summary>
        /// The operation timeout elapsing between two socket operations is reported as a
        /// timeout, not as the connection loss that the aborted socket reports.
        /// </summary>
        [Test]
        public async Task TimingOutBetweenSendAndReceiveThrowsBadRequestTimeoutAsync()
        {
            using var ws = new AbortedBetweenOperationsWebSocket();
            using var channel = new WssJsonTransportChannel(m_telemetry, () => ws);
            await OpenChannelAsync(channel, operationTimeout: 3000).ConfigureAwait(false);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel
                    .SendRequestAsync(new ReadRequest(), CancellationToken.None)
                    .ConfigureAwait(false)))!;

            Assert.Multiple(() =>
            {
                Assert.That(ws.Receives, Is.EqualTo(1));
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadRequestTimeout));
                Assert.That(ex.InnerException, Is.InstanceOf<WebSocketException>());
            });
        }

        /// <summary>
        /// A connection lost without a cancellation or timeout stays BadConnectionClosed.
        /// </summary>
        [Test]
        public async Task LosingTheConnectionThrowsBadConnectionClosedAsync()
        {
            using var cancellation = new CancellationTokenSource();
            using var ws = new AbortedBetweenOperationsWebSocket(waitForCancellation: false);
            using var channel = new WssJsonTransportChannel(m_telemetry, () => ws);
            await OpenChannelAsync(channel, operationTimeout: 60000).ConfigureAwait(false);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel
                    .SendRequestAsync(new ReadRequest(), cancellation.Token)
                    .ConfigureAwait(false)))!;

            Assert.Multiple(() =>
            {
                Assert.That(ws.Receives, Is.EqualTo(1));
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadConnectionClosed));
            });
        }

        /// <summary>
        /// An exceeded message size keeps its status even when the caller cancels meanwhile.
        /// </summary>
        [Test]
        public async Task CancellingKeepsTheStatusOfAnExceededMessageSizeAsync()
        {
            using var cancellation = new CancellationTokenSource();
            using var ws = new StreamingWebSocket(endAfter: int.MaxValue, onCloseOutput: cancellation.Cancel);
            using var channel = new WssJsonTransportChannel(m_telemetry, () => ws);
            await OpenChannelAsync(channel, operationTimeout: 0, maxMessageSize: 64 * 1024).ConfigureAwait(false);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await channel
                    .SendRequestAsync(new ReadRequest(), cancellation.Token)
                    .ConfigureAwait(false)))!;

            Assert.Multiple(() =>
            {
                Assert.That(cancellation.IsCancellationRequested, Is.True);
                Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            });
        }

#if NET5_0_OR_GREATER
        /// <summary>
        /// Cancelling an in-flight exchange invalidates its socket and prevents a later request
        /// from opening a replacement connection.
        /// </summary>
        [Test]
        public async Task CancellingInFlightExchangePreventsSubsequentConnectionAsync()
        {
            await using var server = new StalledWssJsonServer(holdFirstResponse: true);
            using var channel = new WssJsonTransportChannel(m_telemetry);
            await OpenChannelAsync(channel, server.EndpointUrl, operationTimeout: 0).ConfigureAwait(false);
            using var cancellation = new CancellationTokenSource();

            Task<IServiceResponse> exchange = channel
                .SendRequestAsync(new ReadRequest(), cancellation.Token)
                .AsTask();
            await server.WaitForRequestAsync(1).ConfigureAwait(false);
            cancellation.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(
                async () => await WaitForClientAsync(exchange).ConfigureAwait(false));
            server.ReleaseFirstResponse();

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WaitForClientAsync(channel
                    .SendRequestAsync(new ReadRequest(), CancellationToken.None)
                    .AsTask()).ConfigureAwait(false)))!;

            Assert.Multiple(() =>
            {
                Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadNotConnected));
                Assert.That(server.AcceptedConnections, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// Timing out an in-flight exchange invalidates its socket and prevents a later request
        /// from opening a replacement connection.
        /// </summary>
        [Test]
        public async Task TimingOutInFlightExchangePreventsSubsequentConnectionAsync()
        {
            await using var server = new StalledWssJsonServer(holdFirstResponse: true);
            using var channel = new WssJsonTransportChannel(m_telemetry);
            await OpenChannelAsync(channel, server.EndpointUrl, operationTimeout: 3000).ConfigureAwait(false);

            Task<IServiceResponse> exchange = channel
                .SendRequestAsync(new ReadRequest(), CancellationToken.None)
                .AsTask();
            await server.WaitForRequestAsync(1).ConfigureAwait(false);

            ServiceResultException timeout = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WaitForClientAsync(exchange).ConfigureAwait(false)))!;
            server.ReleaseFirstResponse();
            ServiceResultException subsequent = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WaitForClientAsync(channel
                    .SendRequestAsync(new ReadRequest(), CancellationToken.None)
                    .AsTask()).ConfigureAwait(false)))!;

            Assert.Multiple(() =>
            {
                Assert.That(timeout.StatusCode, Is.EqualTo((uint)StatusCodes.BadRequestTimeout));
                Assert.That(subsequent.StatusCode, Is.EqualTo((uint)StatusCodes.BadNotConnected));
                Assert.That(server.AcceptedConnections, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// Cancelling a request queued behind an active exchange leaves the active exchange and
        /// its socket usable for both the active response and a subsequent request.
        /// </summary>
        [Test]
        public async Task CancellingRequestWaitingAtGateLeavesActiveSocketUsableAsync()
        {
            await using var server = new StalledWssJsonServer(holdFirstResponse: true);
            using var channel = new WssJsonTransportChannel(m_telemetry);
            await OpenChannelAsync(channel, server.EndpointUrl, operationTimeout: 0).ConfigureAwait(false);

            Task<IServiceResponse> exchange = channel
                .SendRequestAsync(new ReadRequest(), CancellationToken.None)
                .AsTask();
            await server.WaitForRequestAsync(1).ConfigureAwait(false);

            using var cancellation = new CancellationTokenSource();
            Task<IServiceResponse> waitingRequest = channel
                .SendRequestAsync(new ReadRequest(), cancellation.Token)
                .AsTask();
            cancellation.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(
                async () => await WaitForClientAsync(waitingRequest).ConfigureAwait(false));

            Assert.That(exchange.IsCompleted, Is.False);
            server.ReleaseFirstResponse();
            IServiceResponse response = await WaitForClientAsync(exchange).ConfigureAwait(false);
            Task<IServiceResponse> subsequentRequest = channel
                .SendRequestAsync(new ReadRequest(), CancellationToken.None)
                .AsTask();
            await server.WaitForRequestAsync(2).ConfigureAwait(false);
            IServiceResponse subsequentResponse = await WaitForClientAsync(subsequentRequest)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(response, Is.InstanceOf<ReadResponse>());
                Assert.That(subsequentResponse, Is.InstanceOf<ReadResponse>());
                Assert.That(server.AcceptedConnections, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// A request that waits behind an exchange that fails is not sent over another connection.
        /// So what it says about the state of the server stays right, like the version of the
        /// tables it was encoded for.
        /// </summary>
        [Test]
        public async Task ARequestWaitingBehindAFailedExchangeIsNotSentAsync()
        {
            await using var server = new StalledWssJsonServer(holdFirstResponse: true);
            using var channel = new WssJsonTransportChannel(m_telemetry);
            await OpenChannelAsync(channel, server.EndpointUrl, operationTimeout: 0).ConfigureAwait(false);

            Task<IServiceResponse> active = channel.SendRequestAsync(new ReadRequest()).AsTask();
            await server.WaitForRequestAsync(1).ConfigureAwait(false);
            Task<IServiceResponse> queued = channel.SendRequestAsync(new WriteRequest()).AsTask();
            Assert.That(queued.IsCompleted, Is.False);

            server.DropConnection();

            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WaitForClientAsync(active).ConfigureAwait(false));
            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WaitForClientAsync(queued).ConfigureAwait(false)))!;
            Assert.Multiple(() =>
            {
                Assert.That(failure.StatusCode, Is.EqualTo((uint)StatusCodes.BadNotConnected));
                Assert.That(server.AcceptedConnections, Is.EqualTo(1));
                Assert.That(server.ReceivedRequests, Is.EqualTo(1));
            });
        }

        /// <summary>
        /// Shutdown interrupts the active exchange and drains queued requests without disposing
        /// the gate while they can still wait on or release it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ShutdownWithActiveAndQueuedRequestsAsync(bool dispose)
        {
            await using var server = new StalledWssJsonServer(holdFirstResponse: true);
            using var channel = new WssJsonTransportChannel(m_telemetry);
            await OpenChannelAsync(channel, server.EndpointUrl, operationTimeout: 0).ConfigureAwait(false);

            Task<IServiceResponse> active = channel.SendRequestAsync(new ReadRequest()).AsTask();
            await server.WaitForRequestAsync(1).ConfigureAwait(false);
            Task<IServiceResponse> queued = channel.SendRequestAsync(new ReadRequest()).AsTask();
            Assert.That(queued.IsCompleted, Is.False);

            if (dispose)
            {
                channel.Dispose();
            }
            else
            {
                await channel.CloseAsync().AsTask().WaitAsync(s_clientWaitTimeout).ConfigureAwait(false);
                channel.Dispose();
            }

            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WaitForClientAsync(active).ConfigureAwait(false));
            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WaitForClientAsync(queued).ConfigureAwait(false)))!;
            ServiceResultException subsequent = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await WaitForClientAsync(channel.SendRequestAsync(new ReadRequest()).AsTask())
                    .ConfigureAwait(false)))!;

            await channel.CloseAsync().ConfigureAwait(false);
            channel.Dispose();
            Assert.Multiple(() =>
            {
                Assert.That(failure.StatusCode, Is.EqualTo((uint)StatusCodes.BadNotConnected));
                Assert.That(subsequent.StatusCode, Is.EqualTo((uint)StatusCodes.BadNotConnected));
                Assert.That(server.AcceptedConnections, Is.EqualTo(1));
            });
        }
#endif

        private ValueTask OpenChannelAsync(
            WssJsonTransportChannel channel,
            int operationTimeout,
            int maxMessageSize = 0)
        {
            var url = new Uri("wss://localhost:4843/UA");
            return channel.OpenAsync(
                url,
                CreateSettings(url, operationTimeout, maxMessageSize),
                CancellationToken.None);
        }

        private TransportChannelSettings CreateSettings(
            Uri url,
            int operationTimeout,
            int? maxMessageSize = null)
        {
            var configuration = EndpointConfiguration.Create();
            configuration.OperationTimeout = operationTimeout;
            configuration.MaxMessageSize = maxMessageSize ?? configuration.MaxMessageSize;
            return new TransportChannelSettings
            {
                Description = new EndpointDescription { EndpointUrl = url.ToString() },
                Configuration = configuration,
                Factory = ServiceMessageContext.Create(m_telemetry).Factory,
                NamespaceUris = new NamespaceTable()
            };
        }

#if NET5_0_OR_GREATER
        private async Task OpenChannelAsync(
            WssJsonTransportChannel channel,
            Uri url,
            int operationTimeout)
        {
            TransportChannelSettings settings = CreateSettings(url, operationTimeout);
            await channel.OpenAsync(url, settings, CancellationToken.None).AsTask()
                .WaitAsync(s_clientWaitTimeout).ConfigureAwait(false);
        }

        private static Task<T> WaitForClientAsync<T>(Task<T> task)
        {
            return task.WaitAsync(s_clientWaitTimeout);
        }
#endif

        /// <summary>
        /// WebSocket that returns full text frames and ends the message after
        /// a given number of receives.
        /// </summary>
        private sealed class StreamingWebSocket : WebSocket
        {
            private readonly int m_endAfter;
            private readonly bool m_stallClose;
            private readonly Action? m_onCloseOutput;
            private bool m_aborted;

            internal StreamingWebSocket(
                int endAfter,
                bool stallClose = false,
                Action? onCloseOutput = null)
            {
                m_onCloseOutput = onCloseOutput;
                m_endAfter = endAfter;
                m_stallClose = stallClose;
            }

            public int Receives { get; private set; }

            public WebSocketCloseStatus? SentCloseStatus { get; private set; }

            public override WebSocketCloseStatus? CloseStatus => null;

            public override string? CloseStatusDescription => null;

            public override WebSocketState State => m_aborted
                ? WebSocketState.Aborted
                : WebSocketState.Open;

            public override string? SubProtocol => null;

            public override void Abort()
            {
                m_aborted = true;
            }

            public override Task CloseAsync(
                WebSocketCloseStatus closeStatus,
                string? statusDescription,
                CancellationToken cancellationToken)
            {
                return Task.CompletedTask;
            }

            public override Task CloseOutputAsync(
                WebSocketCloseStatus closeStatus,
                string? statusDescription,
                CancellationToken cancellationToken)
            {
                SentCloseStatus = closeStatus;
                m_onCloseOutput?.Invoke();
                return m_stallClose
                    ? Task.Delay(Timeout.Infinite, cancellationToken)
                    : Task.CompletedTask;
            }

            public override void Dispose()
            {
            }

            public override Task<WebSocketReceiveResult> ReceiveAsync(
                ArraySegment<byte> buffer,
                CancellationToken cancellationToken)
            {
                Receives++;
                return Task.FromResult(new WebSocketReceiveResult(
                    buffer.Count,
                    WebSocketMessageType.Text,
                    Receives >= m_endAfter));
            }

            public override Task SendAsync(
                ArraySegment<byte> buffer,
                WebSocketMessageType messageType,
                bool endOfMessage,
                CancellationToken cancellationToken)
            {
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// WebSocket whose send succeeds, but which is aborted before the receive starts, as
        /// when the token is cancelled between the two operations.
        /// </summary>
        private sealed class AbortedBetweenOperationsWebSocket : WebSocket
        {
            private readonly Action? m_cancel;
            private readonly bool m_waitForCancellation;
            private WebSocketState m_state = WebSocketState.Open;

            internal AbortedBetweenOperationsWebSocket(
                Action? cancel = null,
                bool waitForCancellation = true)
            {
                m_cancel = cancel;
                m_waitForCancellation = waitForCancellation;
            }

            public int Receives { get; private set; }

            public override WebSocketCloseStatus? CloseStatus => null;

            public override string? CloseStatusDescription => null;

            public override WebSocketState State => m_state;

            public override string? SubProtocol => null;

            public override void Abort()
            {
                m_state = WebSocketState.Aborted;
            }

            public override Task CloseAsync(
                WebSocketCloseStatus closeStatus,
                string? statusDescription,
                CancellationToken cancellationToken)
            {
                return Task.CompletedTask;
            }

            public override Task CloseOutputAsync(
                WebSocketCloseStatus closeStatus,
                string? statusDescription,
                CancellationToken cancellationToken)
            {
                return Task.CompletedTask;
            }

            public override void Dispose()
            {
            }

            public override Task<WebSocketReceiveResult> ReceiveAsync(
                ArraySegment<byte> buffer,
                CancellationToken cancellationToken)
            {
                Receives++;
                return Task.FromException<WebSocketReceiveResult>(new WebSocketException(
                    WebSocketError.InvalidState,
                    $"The WebSocket is in an invalid state ('{m_state}')."));
            }

            public override async Task SendAsync(
                ArraySegment<byte> buffer,
                WebSocketMessageType messageType,
                bool endOfMessage,
                CancellationToken cancellationToken)
            {
                if (m_waitForCancellation)
                {
                    var cancelled = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    using CancellationTokenRegistration registration = cancellationToken.Register(
                        () => cancelled.TrySetResult(true));
                    m_cancel?.Invoke();
                    await cancelled.Task.ConfigureAwait(false);
                }
                Abort();
            }
        }

#if NET5_0_OR_GREATER
        /// <summary>
        /// Local WebSocket peer that can hold its first response to make request lifecycle races
        /// deterministic without relying on a remote server or timing delays.
        /// </summary>
        private sealed class StalledWssJsonServer : IAsyncDisposable
        {
            private static readonly TimeSpan s_waitTimeout = TimeSpan.FromSeconds(10);

            private readonly HttpListener m_listener;
            private readonly TaskCompletionSource<bool>[] m_requestsReceived =
            [
                NewSignal(),
                NewSignal()
            ];
            private readonly TaskCompletionSource<bool> m_releaseFirstResponse = NewSignal();
            private readonly bool m_holdFirstResponse;
            private readonly byte[] m_response;
            private readonly Task m_serverTask;
            private WebSocket? m_socket;
            private int m_acceptedConnections;
            private int m_requestCount;
            private int m_stopping;

            internal StalledWssJsonServer(bool holdFirstResponse)
            {
                m_holdFirstResponse = holdFirstResponse;
                (HttpListener listener, int port) = StartListener();
                m_listener = listener;
                EndpointUrl = new Uri($"ws://127.0.0.1:{port}/UA");
                m_response = CreateReadResponse();
                m_serverTask = HandleConnectionAsync();
            }

            internal Uri EndpointUrl { get; }

            internal int AcceptedConnections => Volatile.Read(ref m_acceptedConnections);

            internal int ReceivedRequests => Volatile.Read(ref m_requestCount);

            /// <summary>
            /// Drops the connection without a response. The next one can be accepted.
            /// </summary>
            internal void DropConnection()
            {
                m_socket?.Abort();
                ReleaseFirstResponse();
            }

            internal void ReleaseFirstResponse()
            {
                m_releaseFirstResponse.TrySetResult(true);
            }

            internal async Task WaitForRequestAsync(int requestCount)
            {
                Assert.That(requestCount, Is.InRange(1, m_requestsReceived.Length));
                await m_requestsReceived[requestCount - 1].Task
                    .WaitAsync(s_waitTimeout)
                    .ConfigureAwait(false);
            }

            public async ValueTask DisposeAsync()
            {
                Interlocked.Exchange(ref m_stopping, 1);
                ReleaseFirstResponse();
                m_socket?.Abort();
                m_listener.Stop();
                m_listener.Close();
                await m_serverTask.WaitAsync(s_clientWaitTimeout).ConfigureAwait(false);
                m_socket?.Dispose();
            }

            private async Task HandleConnectionAsync()
            {
                try
                {
                    while (Volatile.Read(ref m_stopping) == 0)
                    {
                        HttpListenerContext context = await m_listener.GetContextAsync().ConfigureAwait(false);
                        HttpListenerWebSocketContext webSocketContext = await context
                            .AcceptWebSocketAsync(Profiles.OpcUaWsSubProtocolUaJson)
                            .ConfigureAwait(false);
                        using WebSocket socket = webSocketContext.WebSocket;
                        m_socket = socket;
                        Interlocked.Increment(ref m_acceptedConnections);
                        try
                        {
                            await HandleSocketAsync(socket).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (
                            ex is WebSocketException or System.IO.IOException or ObjectDisposedException)
                        {
                            _ = ex;
                        }
                        finally
                        {
                            if (ReferenceEquals(m_socket, socket))
                            {
                                m_socket = null;
                            }
                        }
                    }
                }
                catch (Exception ex) when (Volatile.Read(ref m_stopping) != 0)
                {
                    _ = ex;
                }
                catch (Exception ex)
                {
                    foreach (TaskCompletionSource<bool> requestReceived in m_requestsReceived)
                    {
                        requestReceived.TrySetException(ex);
                    }
                }
            }

            private async Task HandleSocketAsync(WebSocket socket)
            {
                while (socket.State == WebSocketState.Open)
                {
                    if (!await ReceiveRequestAsync(socket).ConfigureAwait(false))
                    {
                        return;
                    }

                    int requestCount = Interlocked.Increment(ref m_requestCount);
                    if (requestCount <= m_requestsReceived.Length)
                    {
                        m_requestsReceived[requestCount - 1].TrySetResult(true);
                    }
                    if (requestCount == 1 && m_holdFirstResponse)
                    {
                        await m_releaseFirstResponse.Task.ConfigureAwait(false);
                    }

                    await socket.SendAsync(
                        new ArraySegment<byte>(m_response),
                        WebSocketMessageType.Text,
                        endOfMessage: true,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }

            private static async Task<bool> ReceiveRequestAsync(WebSocket socket)
            {
                byte[] buffer = new byte[8192];
                System.Net.WebSockets.ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(
                        new Memory<byte>(buffer),
                        CancellationToken.None).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return false;
                    }
                }
                while (!result.EndOfMessage);

                return true;
            }

            private static (HttpListener Listener, int Port) StartListener()
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    using var portListener = new TcpListener(IPAddress.Loopback, 0);
                    portListener.Start();
                    int port = ((IPEndPoint)portListener.LocalEndpoint).Port;
                    portListener.Stop();

                    var listener = new HttpListener();
                    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                    try
                    {
                        listener.Start();
                        return (listener, port);
                    }
                    catch (HttpListenerException) when (attempt < 4)
                    {
                        listener.Close();
                    }
                }

                throw new InvalidOperationException("Could not start the local WebSocket test listener.");
            }

            private static byte[] CreateReadResponse()
            {
                using var stream = new System.IO.MemoryStream();
                IServiceMessageContext messageContext = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
                using (var encoder = new JsonEncoder(stream, messageContext, JsonEncoderOptions.Compact))
                {
                    var response = new ReadResponse
                    {
                        ResponseHeader = new ResponseHeader { RequestHandle = 1 }
                    };
                    encoder.EncodeMessage(response, response.TypeId);
                }
                return stream.ToArray();
            }

            private static TaskCompletionSource<bool> NewSignal()
            {
                return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
#endif

        /// <summary>
        /// Minimal stub for <see cref="ITransportWaitingConnection"/> used by
        /// the connection-overload Open test.
        /// </summary>
        private sealed class FakeWaitingConnection : ITransportWaitingConnection
        {
            internal FakeWaitingConnection(Uri url)
            {
                EndpointUrl = url;
            }

            public string ServerUri => string.Empty;

            public Uri EndpointUrl { get; }

#pragma warning disable CS8603 // Possible null reference return.
            public object Handle => null!;
#pragma warning restore CS8603
        }
    }
}
