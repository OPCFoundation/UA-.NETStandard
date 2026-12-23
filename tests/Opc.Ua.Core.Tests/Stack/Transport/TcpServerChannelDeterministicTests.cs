// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// Socket-free, timer-free deterministic unit tests for
    /// <see cref="TcpServerChannel"/>. Every test drives the channel with a
    /// mocked <see cref="ITcpChannelListener"/>, crafted in-memory chunks and a
    /// fake byte transport that records emitted bytes. A
    /// <see cref="FakeTimeProvider"/> neutralizes activity timers so no
    /// wall-clock, socket, or accept-loop behaviour is ever exercised.
    /// </summary>
    [TestFixture]
    [Category("TransportChannelDeterministic")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class TcpServerChannelDeterministicTests
    {
        private ITelemetryContext m_telemetry = null!;
        private BufferManager m_buffers = null!;
        private ChannelQuotas m_quotas = null!;
        private ServiceMessageContext m_context = null!;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            // The buffer manager must accommodate the channel's negotiated send
            // buffer (quotas.MaxBufferSize) or the reverse-hello / error writes
            // throw from BufferManager.TakeBuffer.
            m_buffers = new BufferManager(
                "server-det-test", TcpMessageLimits.MaxBufferSize, m_telemetry);
            m_context = ServiceMessageContext.Create(m_telemetry);
            m_quotas = new ChannelQuotas(m_context);
        }

        [Test]
        public void ChannelNameReturnsTcpServerChannelLiteral()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();

            using TestServerChannel channel = BuildChannel(listenerMock);

            Assert.That(channel.ChannelName, Is.EqualTo("TCPSERVERCHANNEL"));
        }

        [Test]
        public void DisposeReleasesClientCertificate()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            TestServerChannel channel = BuildChannel(listenerMock);
            Certificate certificate = CreateSmallCertificate();
            channel.SelectedClientCertificate = certificate;

            channel.Dispose();

            // Dispose nulls the reference and releases the underlying handle, so
            // a subsequent AddRef on the released core must fail.
            Assert.That(channel.SelectedClientCertificate, Is.Null);
            Assert.That(() => certificate.AddRef(), Throws.TypeOf<ObjectDisposedException>());
        }

        [Test]
        public void BeginReverseConnectWithNullTransportThrowsArgumentNull()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            using TestServerChannel channel = BuildChannel(listenerMock);

            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(
                () => channel.BeginReverseConnect(
                    channelId: 1u,
                    endpointUrl: new Uri("opc.tcp://localhost:4840"),
                    transport: null!,
                    callback: null!,
                    callbackData: null!,
                    timeout: 0))!;
            Assert.That(ex.ParamName, Is.EqualTo("transport"));
        }

        [Test]
        public void EndReverseConnectWithInvalidResultThrowsArgumentException()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            using TestServerChannel channel = BuildChannel(listenerMock);

            // Task implements IAsyncResult but is not a ReverseConnectAsyncResult.
            ArgumentException ex = Assert.Throws<ArgumentException>(
                () => channel.EndReverseConnect(Task.CompletedTask))!;
            Assert.That(ex.ParamName, Is.EqualTo("result"));
        }

        [Test]
        public void SendResponseWithNullResponseThrowsArgumentNull()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            using TestServerChannel channel = BuildChannel(listenerMock);

            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(
                () => channel.SendResponse(1u, null!))!;
            Assert.That(ex.ParamName, Is.EqualTo("response"));
        }

        [Test]
        public void SendResponseOnClosedChannelThrowsBadSecureChannelClosed()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.CurrentState = TcpChannelState.Closed;

            ServiceResultException ex = Assert.Throws<ServiceResultException>(
                () => channel.SendResponse(1u, Mock.Of<IServiceResponse>()))!;
            Assert.That(ex.StatusCode, Is.EqualTo((uint)StatusCodes.BadSecureChannelClosed));
        }

        [Test]
        public async Task ProcessHelloMessageWithOversizedEndpointUrlSendsErrorAndFaultsAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new RecordingByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Connecting;

            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello,
                new ArraySegment<byte>(BuildHelloWithUrlLength(5000))).ConfigureAwait(false);

            Assert.That(
                await CompletesWithinAsync(transport.FirstSendTask, 30).ConfigureAwait(false),
                Is.True,
                "channel never emitted the error message");
            Assert.That(
                DecodeErrorStatusCode(transport.LastSent),
                Is.EqualTo((uint)StatusCodes.BadTcpEndpointUrlInvalid));
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
            listenerMock.Verify(l => l.ChannelClosed(0u), Times.Once());
        }

        /// <summary>
        /// OPC 10000-6 §7.1.2.3/§7.1.2.4: a client may request buffers down to 1024 bytes (ECC); the Acknowledge
        /// never returns a SendBufferSize above the client's ReceiveBufferSize nor a ReceiveBufferSize above the
        /// client's SendBufferSize.
        /// </summary>
        [TestCase(1024u, 1024u, 1024u, 1024u)]
        [TestCase(2000u, 3000u, 3000u, 2000u)]
        [TestCase(8192u, 65535u, 65535u, 8192u)]
        public async Task ProcessHelloMessageHonoursClientBufferSizesAsync(
            uint clientReceiveBufferSize,
            uint clientSendBufferSize,
            uint expectedReceiveBufferSize,
            uint expectedSendBufferSize)
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new RecordingByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Connecting;

            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello,
                new ArraySegment<byte>(BuildHello(clientReceiveBufferSize, clientSendBufferSize)))
                .ConfigureAwait(false);

            Assert.That(
                await CompletesWithinAsync(transport.FirstSendTask, 30).ConfigureAwait(false),
                Is.True,
                "channel never sent the Acknowledge message");
            byte[] acknowledge = transport.LastSent;
            Assert.That(BitConverter.ToUInt32(acknowledge, 0), Is.EqualTo(TcpMessageType.Acknowledge));
            Assert.That(BitConverter.ToUInt32(acknowledge, 12), Is.EqualTo(expectedReceiveBufferSize));
            Assert.That(BitConverter.ToUInt32(acknowledge, 16), Is.EqualTo(expectedSendBufferSize));
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Opening));
        }

        /// <summary>
        /// OPC 10000-6 §7.1.2.3: buffer sizes below 1024 bytes are never valid and are rejected instead
        /// of being raised to a size the client did not agree to. §7.1.5: the rejection is an Error
        /// message with Bad_TcpInternalError (not an Acknowledge) followed by the close.
        /// </summary>
        [TestCase(1023u, 8192u)]
        [TestCase(8192u, 1023u)]
        public async Task ProcessHelloMessageRejectsBufferSizesBelowTheMinimumAsync(
            uint clientReceiveBufferSize,
            uint clientSendBufferSize)
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new RecordingByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Connecting;

            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello,
                new ArraySegment<byte>(BuildHello(clientReceiveBufferSize, clientSendBufferSize)))
                .ConfigureAwait(false);

            Assert.That(
                await CompletesWithinAsync(transport.FirstSendTask, 30).ConfigureAwait(false),
                Is.True,
                "channel never emitted the error message");
            Assert.That(
                BitConverter.ToUInt32(transport.LastSent, 0),
                Is.EqualTo(TcpMessageType.Error),
                "no Acknowledge may be sent");
            Assert.That(
                DecodeErrorStatusCode(transport.LastSent),
                Is.EqualTo((uint)StatusCodes.BadTcpInternalError));
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
            listenerMock.Verify(l => l.ChannelClosed(0u), Times.Once());
        }

        [Test]
        public async Task ProcessHelloMessageWhileNotConnectingSendsErrorAndFaultsAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new RecordingByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.SetTransport(transport);
            // A Hello is only valid in the Connecting state; Opening triggers a fault.
            channel.CurrentState = TcpChannelState.Opening;

            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello, new ArraySegment<byte>([])).ConfigureAwait(false);

            Assert.That(
                await CompletesWithinAsync(transport.FirstSendTask, 30).ConfigureAwait(false),
                Is.True,
                "channel never emitted the error message");
            Assert.That(
                DecodeErrorStatusCode(transport.LastSent),
                Is.EqualTo((uint)StatusCodes.BadTcpMessageTypeInvalid));
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
            listenerMock.Verify(l => l.ChannelClosed(0u), Times.Once());
        }

        /// <summary>
        /// The terminal error message can wait for the transport's send lock, for
        /// example while the writer still finishes the Acknowledge. Closing the
        /// transport at once would cancel it and the peer would only see the
        /// connection drop (BadConnectionClosed instead of the reason). Like
        /// TcpTransportListener, the listener disposes the channel as soon as it
        /// is removed, so the Dispose path must wait for the send too.
        /// </summary>
        [Test]
        public async Task FaultClosesTheTransportOnlyAfterTheErrorMessageWasSentAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            TestServerChannel? removed = null;
            listenerMock.Setup(l => l.ChannelClosed(It.IsAny<uint>()))
                .Callback(() => removed?.Dispose());
            var transport = new GatedSendByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            removed = channel;
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Opening;

            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello, new ArraySegment<byte>([])).ConfigureAwait(false);

            Assert.That(
                await CompletesWithinAsync(transport.SendStarted, 30).ConfigureAwait(false),
                Is.True,
                "channel never started the error message");
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
            listenerMock.Verify(l => l.ChannelClosed(0u), Times.Once());
            Assert.That(transport.Closed.IsCompleted, Is.False,
                "transport closed while the error message was still being sent");

            transport.ReleaseSend();

            Assert.That(
                await CompletesWithinAsync(transport.Closed, 30).ConfigureAwait(false),
                Is.True,
                "transport never closed after the error message was sent");
            Assert.That(transport.SentBeforeClose, Is.True);
            Assert.That(
                DecodeErrorStatusCode(transport.LastSent),
                Is.EqualTo((uint)StatusCodes.BadTcpMessageTypeInvalid));
        }

        /// <summary>
        /// The connection left the channel table with the fault, so the listener must count it
        /// through the delay until the socket is closed, also while the Error message is sent.
        /// </summary>
        [Test]
        public async Task DelayedCloseIsCountedUntilTheTransportClosesAsync()
        {
            var time = new FakeTimeProvider();
            var second = TimeSpan.FromSeconds(1);
            var delay = new TransportErrorDelay(second, second, time);
            m_quotas.TransportErrorDelay = delay;
            var transport = new GatedSendByteTransport();
            using TestServerChannel channel = BuildChannel(CreateListenerMock(), time);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Opening;

            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello, new ArraySegment<byte>([])).ConfigureAwait(false);
            Assert.That(delay.PendingCloses, Is.EqualTo(1));
            Assert.That(transport.SendStarted.IsCompleted, Is.False);

            time.Advance(second);
            Assert.That(await CompletesWithinAsync(transport.SendStarted, 30).ConfigureAwait(false), Is.True);
            Assert.That(transport.Closed.IsCompleted, Is.False);
            Assert.That(delay.PendingCloses, Is.EqualTo(1), "the socket is open while the Error message is sent");

            transport.ReleaseSend();
            Assert.That(await CompletesWithinAsync(transport.Closed, 30).ConfigureAwait(false), Is.True);
            Assert.That(
                await CompletesWithinAsync(WaitForNoPendingCloseAsync(delay), 30).ConfigureAwait(false), Is.True);
        }

        /// <summary>
        /// A channel kept for a reconnect leaves the channel table when it is reclaimed, and its
        /// socket is not a pending close. It must close at once, also when the delay elapsed
        /// and the peer does not read the Error message.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ReclaimedKeptChannelClosesItsTransportAtOnceAsync(bool delayElapsed)
        {
            var time = new FakeTimeProvider();
            var second = TimeSpan.FromSeconds(1);
            var delay = new TransportErrorDelay(second, second, time);
            m_quotas.TransportErrorDelay = delay;
            var transport = new GatedSendByteTransport();
            using TestServerChannel channel = BuildChannel(CreateListenerMock(), time);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Open;

            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello, new ArraySegment<byte>([])).ConfigureAwait(false);
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
            Assert.That(delay.PendingCloses, Is.Zero, "the channel is kept for a reconnect");

            if (delayElapsed)
            {
                time.Advance(second);
                Assert.That(
                    await CompletesWithinAsync(transport.SendStarted, 30).ConfigureAwait(false),
                    Is.True,
                    "the Error message is being sent");
            }
            Assert.That(transport.Closed.IsCompleted, Is.False);

            channel.IdleCleanup();

            Assert.That(transport.Closed.IsCompleted, Is.True, "the reclaimed socket is closed at once");
            transport.ReleaseSend();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task DelayEndsWhenTheErrorMessageCannotBeSentAsync(bool allocationFails)
        {
            var time = new FakeTimeProvider();
            var delay = new TransportErrorDelay(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), time);
            m_quotas.TransportErrorDelay = delay;
            var transport = new GatedSendByteTransport();
            TestServerChannel? faulted = null;
            var buffers = new Mock<IBufferManager>();
            buffers.SetupGet(b => b.MaxSuggestedBufferSize).Returns(TcpMessageLimits.MaxBufferSize);
            buffers.Setup(b => b.GetSuggestedBufferSize(It.IsAny<int>())).Returns((int size) => size);
            buffers.Setup(b => b.TakeBuffer(It.IsAny<int>(), It.IsAny<string>()))
                .Returns((int size, string _) =>
                {
                    Assert.That(delay.PendingCloses, Is.EqualTo(1));
                    if (allocationFails)
                    {
                        throw new ServiceResultException(StatusCodes.BadTcpNotEnoughResources);
                    }
                    // a concurrent dispose takes the transport away before the send.
                    faulted!.Dispose();
                    return new byte[size];
                });
            using TestServerChannel channel = BuildChannel(
                CreateListenerMock(), time, new BufferManager(buffers.Object));
            faulted = channel;
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Opening;

            try
            {
                await channel.FeedIncomingMessageAsync(
                    TcpMessageType.Hello, new ArraySegment<byte>([])).ConfigureAwait(false);
            }
            catch (ServiceResultException sre) when (!allocationFails)
            {
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadConnectionClosed));
            }

            Assert.That(delay.PendingCloses, Is.Zero);
            Assert.That(
                await CompletesWithinAsync(transport.Closed, 30).ConfigureAwait(false),
                Is.True,
                "the transport closes without waiting for the delay");
            Assert.That(transport.SendStarted.IsCompleted, Is.False);
        }

        /// <summary>
        /// A concurrent dispose closes the transport after the fault read it and before the
        /// delay is set. The delay must end, or the listener counts a closed connection.
        /// </summary>
        [Test]
        public async Task DelayEndsWhenTheChannelIsDisposedBeforeItIsSetAsync()
        {
            TestServerChannel? faulted = null;
            var time = new TimerCallbackTimeProvider(() => faulted!.Dispose());
            var delay = new TransportErrorDelay(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), time);
            m_quotas.TransportErrorDelay = delay;
            var transport = new GatedSendByteTransport();
            using TestServerChannel channel = BuildChannel(CreateListenerMock());
            faulted = channel;
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Opening;

            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello, new ArraySegment<byte>([])).ConfigureAwait(false);

            Assert.That(time.TimerCreated, Is.True, "the delay started");
            Assert.That(transport.Closed.IsCompleted, Is.True);
            Assert.That(delay.PendingCloses, Is.Zero, "a closed connection is not counted");
            Assert.That(transport.SendStarted.IsCompleted, Is.False);
        }

        private static async Task WaitForNoPendingCloseAsync(TransportErrorDelay delay)
        {
            while (delay.PendingCloses != 0)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task FaultClosesTheTransportWhenTheErrorMessageNeverCompletesAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new GatedSendByteTransport();
            var time = new FakeTimeProvider();
            using TestServerChannel channel = BuildChannel(listenerMock, time);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Opening;

            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello, new ArraySegment<byte>([])).ConfigureAwait(false);

            Assert.That(
                await CompletesWithinAsync(transport.SendStarted, 30).ConfigureAwait(false),
                Is.True,
                "channel never started the error message");
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.That(transport.Closed.IsCompleted, Is.False);

            time.Advance(TimeSpan.FromSeconds(1));

            Assert.That(
                await CompletesWithinAsync(transport.Closed, 30).ConfigureAwait(false),
                Is.True,
                "transport never closed after the error message timed out");
            transport.ReleaseSend();
        }

        [Test]
        public async Task HandleIncomingMessageWithUnknownTypeSendsErrorAndFaultsAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new RecordingByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Connecting;

            await channel.FeedIncomingMessageAsync(0x00FFFFFFu, new ArraySegment<byte>([])).ConfigureAwait(false);

            Assert.That(
                await CompletesWithinAsync(transport.FirstSendTask, 30).ConfigureAwait(false),
                Is.True,
                "channel never emitted the error message");
            Assert.That(
                DecodeErrorStatusCode(transport.LastSent),
                Is.EqualTo((uint)StatusCodes.BadTcpMessageTypeInvalid));
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Faulted));
            listenerMock.Verify(l => l.ChannelClosed(0u), Times.Once());
        }

        [Test]
        public void DoMessageLimitsExceededClosesChannelAndNotifiesListener()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.CurrentState = TcpChannelState.Opening;

            channel.ForceMessageLimitsExceeded();

            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Closed));
            listenerMock.Verify(l => l.ChannelClosed(0u), Times.Once());
        }

        /// <summary>
        /// A client that negotiates small chunks may send proportionally more of
        /// them, and an incomplete message keeps the whole buffer of each chunk
        /// alive. The Hello therefore sizes the buffers the transport receives
        /// into to the negotiated chunk size rather than to the size the
        /// connection was accepted with.
        /// </summary>
        [Test]
        public async Task ProcessHelloMessageSizesTheTransportReceiveBuffersAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new SizedRecordingByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Connecting;

            byte[] hello = BuildChunk(TcpMessageType.Hello, encoder =>
            {
                encoder.WriteUInt32(null, 0); // protocol version
                encoder.WriteUInt32(null, 65535); // client receive buffer size
                encoder.WriteUInt32(null, TcpMessageLimits.MinBufferSize); // client send buffer size
                encoder.WriteUInt32(null, 0); // max message size
                encoder.WriteUInt32(null, 0); // max chunk count
                encoder.WriteInt32(null, -1); // endpoint url
            });
            await channel.FeedIncomingMessageAsync(
                TcpMessageType.Hello,
                new ArraySegment<byte>(hello)).ConfigureAwait(false);

            Assert.That(
                await CompletesWithinAsync(transport.FirstSendTask, 30).ConfigureAwait(false),
                Is.True,
                "channel never acknowledged the hello");
            byte[] sent = transport.LastSent;
            AcknowledgeMessage acknowledge = TcpMessageParsers.ReadAcknowledgeMessage(
                new ArraySegment<byte>(sent, 8, sent.Length - 8));
            Assert.That(acknowledge.ReceiveBufferSize, Is.EqualTo((uint)TcpMessageLimits.MinBufferSize));
            Assert.That(transport.ReceiveBufferSize, Is.EqualTo(TcpMessageLimits.MinBufferSize));
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Opening));
        }

        [Test]
        public async Task BeginReverseConnectWritesReverseHelloMessageAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new RecordingByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.PresetEndpointDescription(new EndpointDescription
            {
                EndpointUrl = "opc.tcp://localhost:4840",
                Server = new ApplicationDescription { ApplicationUri = "urn:test:server" }
            });

            // The fake ConnectAsync completes synchronously so OnReverseConnectComplete
            // runs inline and writes the ReverseHello chunk through the transport.
            channel.BeginReverseConnect(
                channelId: 77u,
                endpointUrl: new Uri("opc.tcp://localhost:4840"),
                transport: transport,
                callback: null!,
                callbackData: null!,
                timeout: 0);

            Assert.That(
                await CompletesWithinAsync(transport.FirstSendTask, 30).ConfigureAwait(false),
                Is.True,
                "channel never emitted the reverse hello message");

            byte[] captured = transport.LastSent;
            Assert.That(
                BinaryPrimitives.ReadUInt32LittleEndian(captured.AsSpan(0)),
                Is.EqualTo(TcpMessageType.ReverseHello));
            Assert.That(
                BinaryPrimitives.ReadUInt32LittleEndian(captured.AsSpan(4)),
                Is.EqualTo((uint)captured.Length));

            ReverseHelloMessage decoded = TcpMessageParsers.ReadReverseHelloMessage(
                new ArraySegment<byte>(captured, 8, captured.Length - 8));
            Assert.That(decoded.ServerUri, Is.EqualTo("urn:test:server"));
            Assert.That(decoded.EndpointUrl, Is.EqualTo("opc.tcp://localhost:4840"));
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Connecting));
        }

        [Test]
        public async Task SendServiceFaultWritesOpenMessageWithFaultStatusAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new RecordingByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Opening;

            channel.CallSendServiceFault(
                requestId: 42u,
                renew: false,
                fault: new ServiceResult(StatusCodes.BadCertificateUntrusted));

            Assert.That(
                await CompletesWithinAsync(transport.FirstSendTask, 30).ConfigureAwait(false),
                Is.True,
                "channel never emitted the service fault message");
            Assert.That(channel.CurrentState, Is.EqualTo(TcpChannelState.Opening),
                "SendServiceFault must not fault the channel on the happy path");

            byte[] captured = transport.LastSent;
            uint messageType = BinaryPrimitives.ReadUInt32LittleEndian(captured.AsSpan(0));
            Assert.That(messageType & 0x00FFFFFFu, Is.EqualTo(TcpMessageType.Open));
            Assert.That(
                DecodeServiceFault(captured).ResponseHeader.ServiceResult.Code,
                Is.EqualTo((uint)StatusCodes.BadCertificateUntrusted));
        }

        /// <summary>
        /// The asymmetric (OpenSecureChannel) fault echoes the RequestHandle it is
        /// given and carries a response Timestamp (OPC 10000-4 §7.33).
        /// </summary>
        [Test]
        public async Task SendServiceFaultWithRequestHandleEchoesItAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            var transport = new RecordingByteTransport();
            using TestServerChannel channel = BuildChannel(listenerMock);
            channel.SetTransport(transport);
            channel.CurrentState = TcpChannelState.Opening;

            channel.CallSendServiceFault(
                requestId: 42u,
                renew: false,
                fault: new ServiceResult(StatusCodes.BadSecurityChecksFailed),
                requestHandle: 99u);

            Assert.That(
                await CompletesWithinAsync(transport.FirstSendTask, 30).ConfigureAwait(false),
                Is.True,
                "channel never emitted the service fault message");
            ServiceFault fault = DecodeServiceFault(transport.LastSent);
            Assert.That(fault.ResponseHeader.ServiceResult.Code, Is.EqualTo((uint)StatusCodes.BadSecurityChecksFailed));
            Assert.That(fault.ResponseHeader.RequestHandle, Is.EqualTo(99u));
            Assert.That(
                (DateTime)fault.ResponseHeader.Timestamp,
                Is.GreaterThan(DateTime.UtcNow.AddMinutes(-1)));
        }

        /// <summary>
        /// A reconnect binds a new socket to an existing channel, and the receive
        /// loop has to follow it. The loop used to be guarded by a plain running
        /// flag, so the second start was a no-op and the channel kept reading
        /// from the socket the client had already dropped - nothing sent on the
        /// new one was ever seen.
        /// </summary>
        [Test]
        public async Task StartReceiveLoopFollowsAReplacedTransportAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            using TestServerChannel channel = BuildChannel(listenerMock);

            (InProcessTransport first, InProcessTransport firstPeer) =
                InProcessTransport.CreatePair(m_buffers, 8192, m_telemetry);
            (InProcessTransport second, InProcessTransport secondPeer) =
                InProcessTransport.CreatePair(m_buffers, 8192, m_telemetry);

            try
            {
                channel.SetTransport(first);
                channel.StartReceiveLoopForTest();

                // the reconnect: a new socket for the same channel.
                channel.SetTransport(second);
                channel.StartReceiveLoopForTest();

                await secondPeer
                    .SendChunkAsync(CreateHelloChunk(), CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(
                    await WaitForChunkAsync(channel, 1).ConfigureAwait(false),
                    Is.True,
                    "the receive loop never read from the transport that replaced the first.");
            }
            finally
            {
                firstPeer.Close();
                secondPeer.Close();
                first.Close();
                second.Close();
            }
        }

        /// <summary>
        /// Starting the loop again on the transport it is already serving is a
        /// no-op, so a caller cannot put two readers on one socket.
        /// </summary>
        [Test]
        public async Task StartReceiveLoopIsIdempotentForTheSameTransportAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            using TestServerChannel channel = BuildChannel(listenerMock);

            (InProcessTransport transport, InProcessTransport peer) =
                InProcessTransport.CreatePair(m_buffers, 8192, m_telemetry);

            try
            {
                channel.SetTransport(transport);
                channel.StartReceiveLoopForTest();
                channel.StartReceiveLoopForTest();
                channel.StartReceiveLoopForTest();

                await peer
                    .SendChunkAsync(CreateHelloChunk(), CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(
                    await WaitForChunkAsync(channel, 1).ConfigureAwait(false), Is.True);

                // a second reader would have consumed a chunk of its own.
                await Task.Delay(100).ConfigureAwait(false);
                Assert.That(channel.ChunksReceived, Is.EqualTo(1));
            }
            finally
            {
                peer.Close();
                transport.Close();
            }
        }

        /// <summary>
        /// Detaching the transport retires the loop, so a later start on a
        /// reattached transport is not mistaken for one already serving it.
        /// </summary>
        [Test]
        public async Task DetachTransportRetiresTheLoopAsync()
        {
            Mock<ITcpChannelListener> listenerMock = CreateListenerMock();
            using TestServerChannel channel = BuildChannel(listenerMock);

            (InProcessTransport transport, InProcessTransport peer) =
                InProcessTransport.CreatePair(m_buffers, 8192, m_telemetry);

            try
            {
                channel.SetTransport(transport);
                channel.StartReceiveLoopForTest();

                // Reusing the same transport requires its cancelled reader to finish first.
                Assert.That(
                    await channel.DetachTransportAsync().ConfigureAwait(false),
                    Is.SameAs(transport));

                channel.SetTransport(transport);
                channel.StartReceiveLoopForTest();

                await peer
                    .SendChunkAsync(CreateHelloChunk(), CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(
                    await WaitForChunkAsync(channel, 1).ConfigureAwait(false),
                    Is.True,
                    "the loop did not restart on the reattached transport.");
            }
            finally
            {
                peer.Close();
                transport.Close();
            }
        }

        private static byte[] CreateHelloChunk()
        {
            byte[] chunk = new byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(
                chunk.AsSpan(0), TcpMessageType.Hello | TcpMessageType.Final);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)chunk.Length);
            return chunk;
        }

        private static async Task<bool> WaitForChunkAsync(
            TestServerChannel channel,
            int expected)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);

            while (DateTime.UtcNow < deadline)
            {
                if (channel.ChunksReceived >= expected)
                {
                    return true;
                }

                await Task.Delay(10).ConfigureAwait(false);
            }

            return false;
        }

        private TestServerChannel BuildChannel(
            Mock<ITcpChannelListener> listenerMock,
            FakeTimeProvider? timeProvider = null,
            BufferManager? bufferManager = null)
        {
            return new TestServerChannel(
                contextId: "server-det",
                listener: listenerMock.Object,
                bufferManager: bufferManager ?? m_buffers,
                quotas: m_quotas,
                endpoints: [],
                telemetry: m_telemetry,
                timeProvider: timeProvider ?? new FakeTimeProvider());
        }

        private static Mock<ITcpChannelListener> CreateListenerMock()
        {
            var mock = new Mock<ITcpChannelListener>();
            mock.Setup(l => l.EndpointUrl)
                .Returns(new Uri("opc.tcp://localhost:4840"));
            mock.Setup(l => l.ChannelClosed(It.IsAny<uint>()));
            mock.Setup(l => l.TransferListenerChannelAsync(
                    It.IsAny<uint>(),
                    It.IsAny<string>(),
                    It.IsAny<Uri>()))
                .Returns(Task.FromResult(false));
            return mock;
        }

        private static async Task<bool> CompletesWithinAsync(Task task, int seconds)
        {
            Task completed = await Task
                .WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds)))
                .ConfigureAwait(false);
            return ReferenceEquals(completed, task);
        }

        private byte[] BuildHelloWithUrlLength(int urlLength)
        {
            return BuildChunk(TcpMessageType.Hello, encoder =>
            {
                encoder.WriteUInt32(null, 0); // protocol version
                encoder.WriteUInt32(null, 8192); // send buffer size
                encoder.WriteUInt32(null, 8192); // receive buffer size
                encoder.WriteUInt32(null, 0); // max message size
                encoder.WriteUInt32(null, 0); // max chunk count
                encoder.WriteInt32(null, urlLength);
            });
        }

        private byte[] BuildHello(uint receiveBufferSize, uint sendBufferSize)
        {
            return BuildChunk(TcpMessageType.Hello, encoder =>
            {
                encoder.WriteUInt32(null, 0); // protocol version
                encoder.WriteUInt32(null, receiveBufferSize);
                encoder.WriteUInt32(null, sendBufferSize);
                encoder.WriteUInt32(null, 0); // max message size
                encoder.WriteUInt32(null, 0); // max chunk count
                encoder.WriteInt32(null, -1); // endpoint url
            });
        }

        private byte[] BuildChunk(uint messageType, Action<BinaryEncoder> writeBody)
        {
            byte[] buffer = new byte[256];
            int size;
            using (var stream = new MemoryStream(buffer, 0, buffer.Length))
            using (var encoder = new BinaryEncoder(stream, m_context, false))
            {
                encoder.WriteUInt32(null, messageType);
                encoder.WriteUInt32(null, 0); // size placeholder
                writeBody(encoder);
                size = encoder.Close();
            }
            byte[] chunk = new byte[size];
            Array.Copy(buffer, chunk, size);
            BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)size);
            return chunk;
        }

        private static uint DecodeErrorStatusCode(byte[] chunk)
        {
            ErrorMessage error = TcpMessageParsers.ReadErrorMessage(
                new ArraySegment<byte>(chunk, 8, chunk.Length - 8));
            return error.StatusCode;
        }

        private ServiceFault DecodeServiceFault(byte[] chunk)
        {
            using var decoder = new BinaryDecoder(
                new ArraySegment<byte>(chunk, 8, chunk.Length - 8), m_context);
            _ = decoder.ReadUInt32(null); // secure channel id
            _ = decoder.ReadString(null); // security policy uri
            _ = decoder.ReadByteString(null); // sender certificate
            _ = decoder.ReadByteString(null); // receiver certificate thumbprint
            _ = decoder.ReadUInt32(null); // sequence number
            _ = decoder.ReadUInt32(null); // request id
            return decoder.DecodeMessage<ServiceFault>();
        }

        private static Certificate CreateSmallCertificate()
        {
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest(
                "CN=HyperTestServerSmall", ecdsa, HashAlgorithmName.SHA256);
            X509Certificate2 x509 = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return Certificate.From(x509);
        }

        /// <summary>
        /// Runs a callback when a timer is created.
        /// </summary>
        private sealed class TimerCallbackTimeProvider : FakeTimeProvider
        {
            public TimerCallbackTimeProvider(Action onCreateTimer)
            {
                m_onCreateTimer = onCreateTimer;
            }

            public bool TimerCreated { get; private set; }

            public override ITimer CreateTimer(
                TimerCallback callback,
                object? state,
                TimeSpan dueTime,
                TimeSpan period)
            {
                TimerCreated = true;
                m_onCreateTimer();
                return base.CreateTimer(callback, state, dueTime, period);
            }

            private readonly Action m_onCreateTimer;
        }

        private sealed class TestServerChannel : TcpServerChannel
        {
            public TestServerChannel(
                string contextId,
                ITcpChannelListener listener,
                BufferManager bufferManager,
                ChannelQuotas quotas,
                List<EndpointDescription> endpoints,
                ITelemetryContext telemetry,
                TimeProvider? timeProvider)
                : base(
                    contextId,
                    listener,
                    bufferManager,
                    quotas,
                    null!,
                    endpoints,
                    telemetry,
                    timeProvider)
            {
            }

            public TcpChannelState CurrentState
            {
                get => State;
                set => State = value;
            }

            public Certificate? SelectedClientCertificate
            {
                get => ClientCertificate;
                set => ClientCertificate = value;
            }

            public void PresetEndpointDescription(EndpointDescription endpoint)
            {
                EndpointDescription = endpoint;
            }

            public void SetTransport(IUaSCByteTransport transport)
            {
                Transport = transport;
            }

            public int ChunksReceived => Volatile.Read(ref m_chunksReceived);

            public void StartReceiveLoopForTest()
            {
                StartReceiveLoop();
            }

            protected override ValueTask OnChunkReceivedAsync(
                ArraySegment<byte> message,
                CancellationToken ct)
            {
                Interlocked.Increment(ref m_chunksReceived);
                return base.OnChunkReceivedAsync(message, ct);
            }

            private int m_chunksReceived;

            public ValueTask<bool> FeedIncomingMessageAsync(
                uint messageType,
                ArraySegment<byte> chunk)
            {
                return HandleIncomingMessageAsync(messageType, chunk, CancellationToken.None);
            }

            public void ForceMessageLimitsExceeded(bool gateHeld = false)
            {
                DoMessageLimitsExceeded(gateHeld);
            }

            public void CallSendServiceFault(uint requestId, bool renew, ServiceResult fault)
            {
                SendServiceFault(requestId, renew, fault);
            }

            public void CallSendServiceFault(uint requestId, bool renew, ServiceResult fault, uint requestHandle)
            {
                SendServiceFault(requestId, renew, fault, requestHandle);
            }
        }

        /// <summary>
        /// A transport whose sends wait until the test releases them, like a send
        /// that waits for the send lock held by another write.
        /// </summary>
        private sealed class GatedSendByteTransport : IUaSCByteTransport
        {
            private readonly TaskCompletionSource<bool> m_sendStarted =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> m_release =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> m_closed =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private byte[]? m_lastSent;

            public EndPoint? LocalEndpoint => null;

            public EndPoint? RemoteEndpoint => null;

            public TransportChannelFeatures Features => default;

            public string Implementation => "UA-FAKE";

            public Task SendStarted => m_sendStarted.Task;

            public Task Closed => m_closed.Task;

            public bool SentBeforeClose { get; private set; }

            public byte[] LastSent => Volatile.Read(ref m_lastSent)!;

            public void ReleaseSend()
            {
                m_release.TrySetResult(true);
            }

            public ValueTask ConnectAsync(Uri url, CancellationToken ct)
            {
                return default;
            }

            public async ValueTask SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
            {
                byte[] bytes = chunk.ToArray();
                m_sendStarted.TrySetResult(true);
                await m_release.Task.ConfigureAwait(false);
                if (!m_closed.Task.IsCompleted)
                {
                    Volatile.Write(ref m_lastSent, bytes);
                    SentBeforeClose = true;
                }
            }

            public ValueTask SendChunkAsync(BufferCollection buffers, CancellationToken ct)
            {
                throw new NotSupportedException();
            }

            public async ValueTask<ArraySegment<byte>> ReceiveChunkAsync(CancellationToken ct)
            {
                await m_closed.Task.ConfigureAwait(false);
                throw ServiceResultException.Create(
                    StatusCodes.BadConnectionClosed, "fake transport closed");
            }

            public void Close()
            {
                m_closed.TrySetResult(true);
            }
        }

        private sealed class RecordingByteTransport : IUaSCByteTransport
        {
            private readonly Lock m_lock = new();
            private readonly List<byte[]> m_sent = [];

            private readonly TaskCompletionSource<bool> m_closed =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private readonly TaskCompletionSource<bool> m_firstSend =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public EndPoint? LocalEndpoint => null;

            public EndPoint? RemoteEndpoint => null;

            public TransportChannelFeatures Features => default;

            public string Implementation => "UA-FAKE";

            public Task FirstSendTask => m_firstSend.Task;

            public byte[] LastSent
            {
                get
                {
                    lock (m_lock)
                    {
                        return m_sent[^1];
                    }
                }
            }

            public ValueTask ConnectAsync(Uri url, CancellationToken ct)
            {
                return default;
            }

            public ValueTask SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
            {
                Record(chunk.ToArray());
                return default;
            }

            public ValueTask SendChunkAsync(BufferCollection buffers, CancellationToken ct)
            {
                int total = 0;
                foreach (ArraySegment<byte> segment in buffers)
                {
                    total += segment.Count;
                }

                byte[] flattened = new byte[total];
                int offset = 0;
                foreach (ArraySegment<byte> segment in buffers)
                {
                    Buffer.BlockCopy(segment.Array!, segment.Offset, flattened, offset, segment.Count);
                    offset += segment.Count;
                }

                Record(flattened);
                return default;
            }

            public async ValueTask<ArraySegment<byte>> ReceiveChunkAsync(CancellationToken ct)
            {
                var cancelled = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                using (ct.Register(static s => ((TaskCompletionSource<bool>)s!).TrySetResult(true),
                    cancelled))
                {
                    await Task.WhenAny(m_closed.Task, cancelled.Task).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                throw ServiceResultException.Create(
                    StatusCodes.BadConnectionClosed, "fake transport closed");
            }

            public void Close()
            {
                m_closed.TrySetResult(true);
            }

            private void Record(byte[] bytes)
            {
                lock (m_lock)
                {
                    m_sent.Add(bytes);
                }

                m_firstSend.TrySetResult(true);
            }
        }

        /// <summary>
        /// A recording transport that also observes the receive-buffer size the
        /// channel negotiates for it.
        /// </summary>
        private sealed class SizedRecordingByteTransport : IUaSCByteTransport, IUaSCByteTransportLimits
        {
            public EndPoint? LocalEndpoint => null;

            public EndPoint? RemoteEndpoint => null;

            public TransportChannelFeatures Features => default;

            public string Implementation => "UA-FAKE-SIZED";

            public Task FirstSendTask => m_inner.FirstSendTask;

            public byte[] LastSent => m_inner.LastSent;

            public int ReceiveBufferSize { get; private set; }

            public ValueTask ConnectAsync(Uri url, CancellationToken ct)
            {
                return m_inner.ConnectAsync(url, ct);
            }

            public ValueTask SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
            {
                return m_inner.SendChunkAsync(chunk, ct);
            }

            public ValueTask SendChunkAsync(BufferCollection buffers, CancellationToken ct)
            {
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

            public void SetReceiveBufferSize(int receiveBufferSize)
            {
                ReceiveBufferSize = receiveBufferSize;
            }

            private readonly RecordingByteTransport m_inner = new();
        }
    }
}
