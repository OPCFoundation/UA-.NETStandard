// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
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
    /// The random delay before the Error message and the close after an invalid message
    /// (OPC 10000-2 §6.3), and its bounds on the sockets a peer can hold with it.
    /// </summary>
    [TestFixture]
    [Category("TransportChannel")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class TransportErrorDelayTests
    {
        private const int kMaxChannelCount = 2;

        /// <summary>
        /// Longer than any test waits, so that only an early close ends the delay.
        /// </summary>
        private static readonly TimeSpan s_longDelay = TimeSpan.FromSeconds(10);

        [Test]
        public void DelayStaysWithinTheConfiguredRange()
        {
            var minimum = TimeSpan.FromMilliseconds(100);
            var maximum = TimeSpan.FromMilliseconds(300);
            var delay = new TransportErrorDelay(minimum, maximum);
            var values = new HashSet<TimeSpan>();
            for (int ii = 0; ii < 1000; ii++)
            {
                TimeSpan value = delay.NextDelay();
                Assert.That(value, Is.InRange(minimum, maximum));
                values.Add(value);
            }
            Assert.That(values, Has.Count.GreaterThan(1), "the delay is random");
        }

        [TestCase(-1, 100)]
        [TestCase(200, 100)]
        [TestCase(0, -1)]
        [TestCase(0, 10001)]
        public void InvalidRangeIsRejected(int minimum, int maximum)
        {
            Assert.That(
                () => TransportErrorDelay.Create(new TransportListenerSettings
                {
                    MinTransportErrorDelay = TimeSpan.FromMilliseconds(minimum),
                    MaxTransportErrorDelay = TimeSpan.FromMilliseconds(maximum)
                }),
                Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public void DelayIsOnByDefaultAndCanBeTurnedOff()
        {
            Assert.That(TransportErrorDelay.Create(new TransportListenerSettings()), Is.Not.Null);
            Assert.That(
                TransportErrorDelay.Create(new TransportListenerSettings { MaxTransportErrorDelay = TimeSpan.Zero }),
                Is.Null);
            Assert.That(
                TransportErrorDelay.Create(new TransportListenerSettings { ReverseConnectListener = true }),
                Is.Null);
        }

        [Test]
        public async Task DelayElapsesOnTheClockOfTheListenerAsync()
        {
            var clock = new FakeTimeProvider();
            var delay = new TransportErrorDelay(s_longDelay, s_longDelay, clock);
            var transport = new Mock<IUaSCByteTransport>();
            TransportErrorDelay.Pending pending = delay.TryBegin(transport.Object, closes: true)!;

            clock.Advance(s_longDelay - TimeSpan.FromMilliseconds(1));
            Assert.That(pending.Elapsed.IsCompleted, Is.False);
            Assert.That(delay.PendingCloses, Is.EqualTo(1));

            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.That(await pending.Elapsed.ConfigureAwait(false), Is.True);
            Assert.That(delay.PendingCloses, Is.EqualTo(1), "the socket is still open");
            transport.Verify(t => t.Close(), Times.Never, "the channel closes its transport");
            pending.End();
            Assert.That(delay.PendingCloses, Is.Zero);
        }

        /// <summary>
        /// The delay elapsed, but the Error message is still being sent: the socket must stay
        /// reclaimable.
        /// </summary>
        [Test]
        public async Task ConnectionCanBeReclaimedAfterItsDelayElapsedAsync()
        {
            var clock = new FakeTimeProvider();
            var delay = new TransportErrorDelay(s_longDelay, s_longDelay, clock);
            var transport = new Mock<IUaSCByteTransport>();
            TransportErrorDelay.Pending pending = delay.TryBegin(transport.Object, closes: true)!;
            clock.Advance(s_longDelay);
            Assert.That(await pending.Elapsed.ConfigureAwait(false), Is.True);

            Assert.That(delay.TryCloseOldest(), Is.True);

            transport.Verify(t => t.Close(), Times.Once);
            Assert.That(delay.PendingCloses, Is.Zero);
            pending.End();
            Assert.That(delay.PendingCloses, Is.Zero, "a connection is released once only");
        }

        [Test]
        public async Task WaitingClosesAreCappedAndClosedOldestFirstAsync()
        {
            var delay = new TransportErrorDelay(s_longDelay, s_longDelay, new FakeTimeProvider());
            var first = new Mock<IUaSCByteTransport>();
            var kept = new Mock<IUaSCByteTransport>();
            TransportErrorDelay.Pending keptPending = delay.TryBegin(kept.Object, closes: false)!;
            TransportErrorDelay.Pending firstPending = delay.TryBegin(first.Object, closes: true)!;
            for (int ii = 1; ii < TransportErrorDelay.MaxPendingCloses; ii++)
            {
                Assert.That(delay.TryBegin(Mock.Of<IUaSCByteTransport>(), closes: true), Is.Not.Null);
            }
            Assert.That(delay.TryBegin(Mock.Of<IUaSCByteTransport>(), closes: true), Is.Null, "the cap is reached");

            Assert.That(delay.TryCloseOldest(), Is.True);
            first.Verify(t => t.Close(), Times.Once);
            Assert.That(await firstPending.Elapsed.ConfigureAwait(false), Is.False);
            Assert.That(delay.PendingCloses, Is.EqualTo(TransportErrorDelay.MaxPendingCloses - 1));

            delay.Stop();
            Assert.That(delay.PendingCloses, Is.Zero);
            Assert.That(await keptPending.Elapsed.ConfigureAwait(false), Is.False);
            kept.Verify(t => t.Close(), Times.Never, "a channel kept for a reconnect owns its transport");
            Assert.That(delay.TryCloseOldest(), Is.False);
            Assert.That(delay.TryBegin(first.Object, closes: true), Is.Null, "the listener stopped");
            delay.Start();
            Assert.That(delay.TryBegin(first.Object, closes: true), Is.Not.Null);
            delay.Stop();
        }

        /// <summary>
        /// A channel that faulted while open stays in the channel table for a reconnect. When it
        /// is closed before its Error message was sent, nothing counts its socket any more, so
        /// the socket must close at once.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ClosingAKeptChannelDoesNotWaitForTheDelayAsync(CancellationToken ct)
        {
            await using var listener = new TcpTransportListener(NUnitTelemetryContext.Create());
            Uri url = await OpenAsync(listener, s_longDelay, ct).ConfigureAwait(false);
            using TcpClient peer = await ConnectAsync(url).ConfigureAwait(false);
            var channels = (ConcurrentDictionary<uint, TcpListenerChannel>)typeof(TcpTransportListener)
                .GetField("m_channels", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(listener)!;
            PropertyInfo state = typeof(UaSCUaBinaryChannel)
                .GetProperty("State", BindingFlags.Instance | BindingFlags.NonPublic)!;
            TcpListenerChannel channel;
            while ((channel = channels.Values.FirstOrDefault()!) == null)
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
            using (await channel.Gate.EnterAsync(ct).ConfigureAwait(false))
            {
                state.SetValue(channel, TcpChannelState.Open);
            }
            byte[] message = new byte[32];
            BitConverter.GetBytes(TcpMessageType.Message | TcpMessageType.Final).CopyTo(message, 0);
            BitConverter.GetBytes(message.Length).CopyTo(message, 4);
            await WriteAsync(peer, message).ConfigureAwait(false);
            while (!TcpChannelState.Faulted.Equals(state.GetValue(channel)))
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
            Assert.That(GetDelay(listener).PendingCloses, Is.Zero, "the channel still counts in the table");

            Assert.That(channel.TryIdleCleanupForAdmission(), Is.True);

            Task<bool> closed = IsClosedAsync(peer);
            Assert.That(
                await Task.WhenAny(closed, Task.Delay(s_longDelay - TimeSpan.FromSeconds(4), ct)).ConfigureAwait(false),
                Is.SameAs(closed));
        }

        /// <summary>
        /// Peers that wait for their delayed close hold every slot of the listener. A new
        /// client must be served at once, in the slot of the peer that waited longest.
        /// </summary>
        [TestCaseSource(nameof(Listeners))]
        [CancelAfter(60000)]
        public async Task WaitingConnectionsGiveWayToANewClientAsync(
            Func<ITelemetryContext, ITransportListener> createListener,
            CancellationToken ct)
        {
            await using ITransportListener listener = createListener(NUnitTelemetryContext.Create());
            Uri url = await OpenAsync(listener, s_longDelay, ct).ConfigureAwait(false);
            var peers = new List<TcpClient>();
            try
            {
                for (int ii = 0; ii < kMaxChannelCount; ii++)
                {
                    peers.Add(await ConnectAsync(url).ConfigureAwait(false));
                    await SendGarbageAsync(peers[ii]).ConfigureAwait(false);
                    await WaitForPendingClosesAsync(listener, ii + 1, ct).ConfigureAwait(false);
                }

                using TcpClient client = await ConnectAsync(url).ConfigureAwait(false);
                Task<bool> oldestClosed = IsClosedAsync(peers[0]);
                Assert.That(
                    await Task.WhenAny(oldestClosed, Task.Delay(s_longDelay - TimeSpan.FromSeconds(4), ct))
                        .ConfigureAwait(false),
                    Is.SameAs(oldestClosed),
                    "the oldest waiting connection is closed for the new one");
                Assert.That(await oldestClosed.ConfigureAwait(false), Is.True);
                Assert.That(client.Connected, Is.True);
                Assert.That(GetDelay(listener).PendingCloses, Is.EqualTo(kMaxChannelCount - 1));
            }
            finally
            {
                peers.ForEach(peer => peer.Dispose());
            }
        }

        [TestCaseSource(nameof(Listeners))]
        [CancelAfter(60000)]
        public async Task StoppingTheListenerClosesWaitingConnectionsAsync(
            Func<ITelemetryContext, ITransportListener> createListener,
            CancellationToken ct)
        {
            await using ITransportListener listener = createListener(NUnitTelemetryContext.Create());
            Uri url = await OpenAsync(listener, s_longDelay, ct).ConfigureAwait(false);
            using TcpClient peer = await ConnectAsync(url).ConfigureAwait(false);
            await SendGarbageAsync(peer).ConfigureAwait(false);
            await WaitForPendingClosesAsync(listener, 1, ct).ConfigureAwait(false);

            await listener.CloseAsync(ct).ConfigureAwait(false);

            Assert.That(GetDelay(listener).PendingCloses, Is.Zero);
            Task<bool> closed = IsClosedAsync(peer);
            Assert.That(
                await Task.WhenAny(closed, Task.Delay(s_longDelay - TimeSpan.FromSeconds(4), ct)).ConfigureAwait(false),
                Is.SameAs(closed),
                "a stopped listener does not wait for the delay");
        }

        /// <summary>
        /// The Error message must not be sent before the delay elapsed either: it would
        /// reveal the time the failed check took.
        /// </summary>
        [TestCaseSource(nameof(Listeners))]
        [CancelAfter(60000)]
        public async Task ErrorMessageIsHeldBackAsync(
            Func<ITelemetryContext, ITransportListener> createListener,
            CancellationToken ct)
        {
            var delay = TimeSpan.FromMilliseconds(500);
            await using ITransportListener listener = createListener(NUnitTelemetryContext.Create());
            Uri url = await OpenAsync(listener, delay, ct).ConfigureAwait(false);
            using TcpClient peer = await ConnectAsync(url).ConfigureAwait(false);
            // ends the socket waits below when the listener never answers or closes.
            using CancellationTokenRegistration timeout = ct.Register(peer.Dispose);
            // an empty final OpenSecureChannel chunk before the Hello.
            byte[] open = new byte[32];
            BitConverter.GetBytes(TcpMessageType.Open | TcpMessageType.Final).CopyTo(open, 0);
            BitConverter.GetBytes(open.Length).CopyTo(open, 4);

            var stopwatch = Stopwatch.StartNew();
            await WriteAsync(peer, open).ConfigureAwait(false);
            byte[] answer = new byte[4];
            try
            {
                int read = await ReadAsync(peer, answer).ConfigureAwait(false);
                stopwatch.Stop();
                for (int more = read; more > 0 && read < answer.Length; read += more)
                {
                    // the header can arrive in pieces.
                    more = await peer.Client
                        .ReceiveAsync(new ArraySegment<byte>(answer, read, answer.Length - read), SocketFlags.None)
                        .ConfigureAwait(false);
                }
                Assert.That(read, Is.EqualTo(answer.Length));
                Assert.That(BitConverter.ToUInt32(answer, 0), Is.EqualTo(TcpMessageType.Error));
            }
            catch (SocketException) when (listener is not TcpTransportListener)
            {
                // Kestrel aborts the connection, which can discard the Error message.
                stopwatch.Stop();
            }
            ct.ThrowIfCancellationRequested();
            // timers may fire up to a clock tick (16 ms) early; leave generous slack.
            Assert.That(stopwatch.Elapsed, Is.GreaterThan(TimeSpan.FromMilliseconds(400)));
            Assert.That(await IsClosedAsync(peer).ConfigureAwait(false), Is.True);
            ct.ThrowIfCancellationRequested();
        }

        private static IEnumerable<TestCaseData> Listeners()
        {
            yield return new TestCaseData(
                (Func<ITelemetryContext, ITransportListener>)(t => new TcpTransportListener(t)))
                .SetArgDisplayNames("Socket");
#if HAS_KESTREL_TCP_LISTENER
            yield return new TestCaseData(
                (Func<ITelemetryContext, ITransportListener>)(t => new KestrelTcpTransportListener(t)))
                .SetArgDisplayNames("Kestrel");
#endif
        }

        private static async Task<Uri> OpenAsync(ITransportListener listener, TimeSpan delay, CancellationToken ct)
        {
            var url = new Uri($"opc.tcp://127.0.0.1:{GetFreeTcpPort()}");
            await listener.OpenAsync(
                url,
                new TransportListenerSettings
                {
                    Descriptions =
                    [
                        new EndpointDescription
                        {
                            EndpointUrl = url.ToString(),
                            SecurityMode = MessageSecurityMode.None,
                            SecurityPolicyUri = SecurityPolicies.None,
                            TransportProfileUri = Profiles.UaTcpTransport
                        }
                    ],
                    Configuration = EndpointConfiguration.Create(),
                    ServerCertificates = Mock.Of<ICertificateRegistry>(),
                    NamespaceUris = new NamespaceTable(),
                    Factory = EncodeableFactory.Create(),
                    MaxChannelCount = kMaxChannelCount,
                    MinTransportErrorDelay = delay,
                    MaxTransportErrorDelay = delay
                },
                Mock.Of<ITransportListenerCallback>(),
                ct).ConfigureAwait(false);
            return url;
        }

        private static TransportErrorDelay GetDelay(ITransportListener listener)
        {
#if HAS_KESTREL_TCP_LISTENER
            if (listener is KestrelTcpTransportListener kestrel)
            {
                return kestrel.Quotas.TransportErrorDelay!;
            }
#endif
            return ((TcpTransportListener)listener).TransportErrorDelay!;
        }

        private static async Task WaitForPendingClosesAsync(
            ITransportListener listener,
            int count,
            CancellationToken ct)
        {
            while (GetDelay(listener).PendingCloses != count)
            {
                await Task.Delay(10, ct).ConfigureAwait(false);
            }
        }

        private static async Task<TcpClient> ConnectAsync(Uri url)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, url.Port).ConfigureAwait(false);
            return client;
        }

        private static Task<int> SendGarbageAsync(TcpClient peer)
        {
            byte[] garbage = new byte[64];
            for (int ii = 0; ii < garbage.Length; ii++)
            {
                garbage[ii] = (byte)'X';
            }
            return WriteAsync(peer, garbage);
        }

        private static Task<int> WriteAsync(TcpClient peer, byte[] data)
        {
            return peer.Client.SendAsync(new ArraySegment<byte>(data), SocketFlags.None);
        }

        private static Task<int> ReadAsync(TcpClient peer, byte[] buffer)
        {
            return peer.Client.ReceiveAsync(new ArraySegment<byte>(buffer), SocketFlags.None);
        }

        private static async Task<bool> IsClosedAsync(TcpClient peer)
        {
            byte[] buffer = new byte[256];
            try
            {
                while (await ReadAsync(peer, buffer).ConfigureAwait(false) > 0)
                {
                    // skip the rest of the Error message
                }
                return true;
            }
            catch (SocketException)
            {
                return true;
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
    }
}
