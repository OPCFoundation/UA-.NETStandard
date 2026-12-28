// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    /// <summary>
    /// The pending requests of a client channel: each request ends exactly once, with its
    /// own response or its own error, whatever response, timeout, cancellation, fault or
    /// dispose it races, and none stays behind.
    /// </summary>
    [TestFixture]
    [Category("TransportChannelDeterministic")]
    [Parallelizable]
    public sealed class UaSCBinaryClientChannelPendingRequestTests
    {
        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_time = new FakeTimeProvider();
        }

        /// <summary>
        /// Many requests are outstanding at once, as Publish requests are, and are answered
        /// in another order than they were sent.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        public async Task ManyOutstandingRequestsEachGetTheirOwnResponseAsync()
        {
            const int count = 3000;
            using PendingRequestChannel channel = CreateOpenChannel();
            Task<IServiceResponse>[] requests = [.. Enumerable
                .Range(0, count)
                .Select(ii => SendAsync(channel, (uint)ii))];
            Assert.That(channel.PendingOperationCount, Is.EqualTo(count));

            SentRequest[] sent = [.. channel.Sent];
            Assert.That(sent.Select(request => request.RequestId).Distinct().Count(), Is.EqualTo(count));
            var random = new Random(4779);
            foreach (SentRequest request in sent.OrderBy(_ => random.Next()))
            {
                await channel.ReplyAsync(request).ConfigureAwait(false);
            }

            for (int ii = 0; ii < count; ii++)
            {
                await AssertOwnResponseAsync(requests[ii], (uint)ii).ConfigureAwait(false);
            }
            Assert.That(channel.PendingOperationCount, Is.Zero);
        }

        /// <summary>
        /// Request ids that share the remainder of every small table size.
        /// </summary>
        [Test]
        [CancelAfter(30000)]
        public async Task CollidingRequestIdsEachGetTheirOwnResponseAsync()
        {
            const int count = 32;
            const uint step = 3 * 7 * 17 * 37;
            using PendingRequestChannel channel = CreateOpenChannel();
            var requests = new List<Task<IServiceResponse>>();
            for (uint ii = 0; ii < count; ii++)
            {
                channel.LastRequestId = ii * step;
                requests.Add(SendAsync(channel, ii));
            }

            // answer every second request first, so later ones find entries removed between them
            SentRequest[] sent = [.. channel.Sent];
            foreach (SentRequest request in sent.Where((_, ii) => ii % 2 == 0)
                .Concat(sent.Where((_, ii) => ii % 2 == 1)))
            {
                await channel.ReplyAsync(request).ConfigureAwait(false);
            }

            for (int ii = 0; ii < count; ii++)
            {
                await AssertOwnResponseAsync(requests[ii], (uint)ii).ConfigureAwait(false);
            }
            Assert.That(channel.PendingOperationCount, Is.Zero);
        }

        [Test]
        [CancelAfter(30000)]
        public async Task RequestIdsWrapAroundWithoutZeroAsync()
        {
            using PendingRequestChannel channel = CreateOpenChannel();
            channel.LastRequestId = uint.MaxValue - 2;
            Task<IServiceResponse>[] requests =
                [.. Enumerable.Range(0, 4).Select(ii => SendAsync(channel, (uint)ii))];

            Assert.That(
                channel.Sent.Select(request => request.RequestId),
                Is.EqualTo(new uint[] { uint.MaxValue - 1, uint.MaxValue, 1, 2 }));
            foreach (SentRequest request in channel.Sent)
            {
                await channel.ReplyAsync(request).ConfigureAwait(false);
            }
            for (int ii = 0; ii < requests.Length; ii++)
            {
                await AssertOwnResponseAsync(requests[ii], (uint)ii).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// An id that is still outstanding after a wrap-around is refused; the request that
        /// holds it is not disturbed.
        /// </summary>
        [Test]
        [CancelAfter(30000)]
        public async Task ARequestIdStillOutstandingIsNotReusedAsync()
        {
            using PendingRequestChannel channel = CreateOpenChannel();
            Task<IServiceResponse> first = SendAsync(channel, 10);
            channel.LastRequestId = 0;

            await AssertFailsAsync(SendAsync(channel, 11), StatusCodes.BadUnexpectedError).ConfigureAwait(false);
            Assert.That(first.IsCompleted, Is.False);
            Assert.That(channel.PendingOperationCount, Is.EqualTo(1));

            await channel.ReplyAsync(channel.Sent.Single()).ConfigureAwait(false);
            await AssertOwnResponseAsync(first, 10).ConfigureAwait(false);
        }

        /// <summary>
        /// A late response to a cancelled request and a duplicate response arrive while the
        /// pooled operation of their request already serves another one.
        /// </summary>
        [Test]
        [CancelAfter(30000)]
        public async Task StaleResponsesDoNotCompleteALaterRequestAsync()
        {
            using PendingRequestChannel channel = CreateOpenChannel();
            using var cancellation = new CancellationTokenSource();
            Task<IServiceResponse> cancelled = SendAsync(channel, 1, ct: cancellation.Token);
            SentRequest cancelledRequest = channel.Sent.Last();
            cancellation.Cancel();
            await AssertFailsAsync(cancelled, StatusCodes.BadRequestInterrupted).ConfigureAwait(false);
            Assert.That(channel.PendingOperationCount, Is.Zero);

            Task<IServiceResponse> second = SendAsync(channel, 2);
            SentRequest secondRequest = channel.Sent.Last();
            await channel.ReplyAsync(cancelledRequest).ConfigureAwait(false);
            Assert.That(second.IsCompleted, Is.False);
            await channel.ReplyAsync(secondRequest).ConfigureAwait(false);
            await AssertOwnResponseAsync(second, 2).ConfigureAwait(false);

            Task<IServiceResponse> third = SendAsync(channel, 3);
            await channel.ReplyAsync(secondRequest).ConfigureAwait(false);
            Assert.That(third.IsCompleted, Is.False);
            await channel.ReplyAsync(channel.Sent.Last()).ConfigureAwait(false);
            await AssertOwnResponseAsync(third, 3).ConfigureAwait(false);
        }

        /// <summary>
        /// One scan times out every expired request and only those, and arms the timer for
        /// the earliest of the others.
        /// </summary>
        [Test]
        [CancelAfter(30000)]
        public async Task TheTimeoutScanEndsOnlyExpiredRequestsAsync()
        {
            using PendingRequestChannel channel = CreateOpenChannel();
            Task<IServiceResponse> first = SendAsync(channel, 1, timeout: 1000);
            Task<IServiceResponse> second = SendAsync(channel, 2, timeout: 1000);
            Task<IServiceResponse> third = SendAsync(channel, 3, timeout: 3000);
            Task<IServiceResponse> fourth = SendAsync(channel, 4, timeout: 2000);
            Task<IServiceResponse> unlimited = SendAsync(channel, 5, timeout: int.MaxValue);

            m_time.Advance(TimeSpan.FromMilliseconds(1001));
            await AssertFailsAsync(first, StatusCodes.BadRequestTimeout).ConfigureAwait(false);
            await AssertFailsAsync(second, StatusCodes.BadRequestTimeout).ConfigureAwait(false);
            Assert.That(third.IsCompleted || fourth.IsCompleted, Is.False);

            m_time.Advance(TimeSpan.FromMilliseconds(1000));
            await AssertFailsAsync(fourth, StatusCodes.BadRequestTimeout).ConfigureAwait(false);
            Assert.That(third.IsCompleted, Is.False);

            m_time.Advance(TimeSpan.FromMilliseconds(1000));
            await AssertFailsAsync(third, StatusCodes.BadRequestTimeout).ConfigureAwait(false);
            Assert.That(unlimited.IsCompleted, Is.False);
            Assert.That(channel.PendingOperationCount, Is.EqualTo(1));
        }

        /// <summary>
        /// Requests on several threads race their (repeated) responses, timeouts and
        /// cancellations while their operations are reused.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task ResponsesRacingTimeoutsAndCancellationsReachOnlyTheirRequestAsync()
        {
            const int senders = 6;
            const int requestsPerSender = 1500;
            using PendingRequestChannel channel = CreateOpenChannel();
            using var stop = new CancellationTokenSource();
            int responses = 0;
            int timeouts = 0;
            int interrupted = 0;

            Task[] sending = [.. Enumerable.Range(0, senders).Select(sender => Task.Run(async () =>
            {
                for (int ii = 0; ii < requestsPerSender; ii++)
                {
                    uint handle = (uint)((sender * requestsPerSender) + ii);
                    using var cancellation = new CancellationTokenSource();
                    Task<IServiceResponse> request = SendAsync(
                        channel, handle, timeout: ii % 3 == 0 ? 1 : int.MaxValue, ct: cancellation.Token);
                    if (ii % 3 == 1)
                    {
                        cancellation.Cancel();
                    }
                    try
                    {
                        IServiceResponse response = await request.ConfigureAwait(false);
                        Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(handle));
                        Interlocked.Increment(ref responses);
                    }
                    catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadRequestTimeout)
                    {
                        Assert.That(ii % 3, Is.Zero, "The request timed out for another one.");
                        Interlocked.Increment(ref timeouts);
                    }
                    catch (ServiceResultException e) when (e.StatusCode == StatusCodes.BadRequestInterrupted)
                    {
                        Assert.That(ii % 3, Is.EqualTo(1), "The request was cancelled for another one.");
                        Interlocked.Increment(ref interrupted);
                    }
                    catch (OperationCanceledException)
                    {
                        // cancelled before it was sent, while it waited for the gate
                        Assert.That(ii % 3, Is.EqualTo(1), "The request was cancelled for another one.");
                        Interlocked.Increment(ref interrupted);
                    }
                }
            }))];
            Task allSent = Task.WhenAll(sending);

            // one thread receives, as the receive loop of a channel does
            Task receiving = Task.Run(async () =>
            {
                SentRequest? previous = null;
                var expired = new SentRequest?[senders];
                while (!allSent.IsCompleted && !stop.IsCancellationRequested)
                {
                    if (!channel.Unanswered.TryDequeue(out SentRequest? request))
                    {
                        await Task.Yield();
                        continue;
                    }
                    uint sender = request.RequestHandle / requestsPerSender;
                    if (expired[sender] is { } late)
                    {
                        // its sender sent another request, so this one has timed out
                        expired[sender] = null;
                        await channel.ReplyAsync(late).ConfigureAwait(false);
                    }
                    if (request.RequestHandle % 9 == 0)
                    {
                        // not answered until it has timed out
                        expired[sender] = request;
                        continue;
                    }
                    await channel.ReplyAsync(request).ConfigureAwait(false);
                    if (previous != null)
                    {
                        // a duplicate, whose operation serves another request by now
                        await channel.ReplyAsync(previous).ConfigureAwait(false);
                    }
                    previous = request;
                }
            });
            Task expiring = Task.Run(async () =>
            {
                while (!allSent.IsCompleted && !stop.IsCancellationRequested)
                {
                    m_time.Advance(TimeSpan.FromMilliseconds(1));
                    await Task.Yield();
                }
            });

            try
            {
                await Task.WhenAll(allSent, receiving, expiring)
                    .WaitAsync(TimeSpan.FromSeconds(60))
                    .ConfigureAwait(false);
            }
            finally
            {
                // ends the loops if a request was lost
                stop.Cancel();
            }
            Assert.That(responses + timeouts + interrupted, Is.EqualTo(senders * requestsPerSender));
            Assert.That(responses, Is.GreaterThanOrEqualTo(senders * requestsPerSender / 3));
            Assert.That(timeouts, Is.GreaterThanOrEqualTo(senders * requestsPerSender / 9));
            Assert.That(channel.PendingOperationCount, Is.Zero);
        }

        /// <summary>
        /// Requests race the end of the channel. The clock stands still, so a request that
        /// was added but not failed would wait forever.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(120000)]
        public async Task RequestsRacingTheEndOfTheChannelAllEndAsync(bool dispose)
        {
            const int senders = 4;
            for (int round = 0; round < 50; round++)
            {
                using PendingRequestChannel channel = CreateOpenChannel();
                using var start = new Barrier(senders + 1);
                Task[] sending = [.. Enumerable.Range(0, senders).Select(_ => Task.Run(async () =>
                {
                    var requests = new List<Task<IServiceResponse>>();
                    start.SignalAndWait();
                    for (uint ii = 0; ii < 16; ii++)
                    {
                        requests.Add(SendAsync(channel, ii));
                    }
                    foreach (Task<IServiceResponse> request in requests)
                    {
                        await Task.WhenAny(request).ConfigureAwait(false);
                        // reading the exception observes it
                        Assert.That(request.IsCanceled || request.Exception != null, Is.True);
                    }
                }))];
                var ending = Task.Run(async () =>
                {
                    start.SignalAndWait();
                    if (dispose)
                    {
                        channel.Dispose();
                    }
                    else
                    {
                        await channel.FailAsync().ConfigureAwait(false);
                    }
                });

                await Task.WhenAll([.. sending, ending])
                    .WaitAsync(TimeSpan.FromSeconds(30))
                    .ConfigureAwait(false);
                Assert.That(channel.PendingOperationCount, Is.Zero);
            }
        }

        private PendingRequestChannel CreateOpenChannel()
        {
            var buffers = new BufferManager("pending", TcpMessageLimits.MaxBufferSize, m_telemetry);
            var quotas = new ChannelQuotas(ServiceMessageContext.Create(m_telemetry));
            return new PendingRequestChannel(buffers, quotas, m_telemetry, m_time);
        }

        private static Task<IServiceResponse> SendAsync(
            PendingRequestChannel channel,
            uint requestHandle,
            int timeout = 60000,
            CancellationToken ct = default)
        {
            var request = new ReadRequest
            {
                RequestHeader = new RequestHeader { RequestHandle = requestHandle }
            };
            return channel.SendRequestAsync(request, timeout, ct).AsTask();
        }

        private static async Task AssertOwnResponseAsync(Task<IServiceResponse> request, uint requestHandle)
        {
            IServiceResponse response = await request.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(requestHandle));
        }

        private static async Task AssertFailsAsync(Task<IServiceResponse> request, StatusCode expected)
        {
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await request.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(error!.StatusCode, Is.EqualTo(expected));
        }

        private ITelemetryContext m_telemetry = null!;
        private FakeTimeProvider m_time = null!;

        /// <summary>
        /// A request on the wire.
        /// </summary>
        private sealed record class SentRequest(uint RequestId, uint RequestHandle);

        /// <summary>
        /// An open, unsecured client channel that keeps what it sends and is fed its
        /// responses by the test.
        /// </summary>
        private sealed class PendingRequestChannel : UaSCUaBinaryClientChannel
        {
            public PendingRequestChannel(
                BufferManager buffers,
                ChannelQuotas quotas,
                ITelemetryContext telemetry,
                TimeProvider timeProvider)
                : base(
                    "pending",
                    buffers,
                    new CapturingTransport(),
                    quotas,
                    null,
                    null,
                    null,
                    new EndpointDescription
                    {
                        EndpointUrl = "opc.tcp://localhost:4840",
                        SecurityMode = MessageSecurityMode.None,
                        SecurityPolicyUri = SecurityPolicies.None
                    },
                    telemetry,
                    timeProvider)
            {
                var transport = new CapturingTransport { Sent = OnSent };
                Transport = transport;
                State = TcpChannelState.Open;
                ChannelId = 1;
                ((IDiagnosticsChannelMutation)this).LoadTokensForOfflineDecode(
                    new ChannelToken
                    {
                        ChannelId = 1,
                        TokenId = 1,
                        SecurityPolicy = SecurityPolicyInfo.None,
                        CreatedAt = DateTime.UtcNow,
                        CreatedAtTimestamp = timeProvider.GetTimestamp(),
                        Lifetime = int.MaxValue
                    }, null);
                MaxResponseChunkCount = 16;
                MaxResponseMessageSize = 65536;
            }

            /// <summary>
            /// Every request sent, in order.
            /// </summary>
            public ConcurrentQueue<SentRequest> Sent { get; } = new();

            /// <summary>
            /// The requests sent and not taken by the test yet.
            /// </summary>
            public ConcurrentQueue<SentRequest> Unanswered { get; } = new();

            public uint LastRequestId
            {
                set => s_lastRequestId.SetValue(this, value);
            }

            /// <summary>
            /// Receives the response to a request. Not thread safe, like the receive loop.
            /// </summary>
            public ValueTask ReplyAsync(SentRequest request)
            {
                byte[] body = BinaryEncoder.EncodeMessage(
                    new ReadResponse
                    {
                        ResponseHeader = new ResponseHeader { RequestHandle = request.RequestHandle }
                    },
                    Quotas.MessageContext);
                int length = kHeaderSize + body.Length;
                byte[] buffer = BufferManager.TakeBuffer(length, nameof(ReplyAsync));
                BitConverter.GetBytes(TcpMessageType.Message | TcpMessageType.Final).CopyTo(buffer, 0);
                BitConverter.GetBytes(length).CopyTo(buffer, 4);
                BitConverter.GetBytes(1u).CopyTo(buffer, 8);
                BitConverter.GetBytes(1u).CopyTo(buffer, 12);
                BitConverter.GetBytes(++m_sequenceNumber).CopyTo(buffer, 16);
                BitConverter.GetBytes(request.RequestId).CopyTo(buffer, 20);
                body.CopyTo(buffer, kHeaderSize);
                return OnChunkReceivedAsync(new ArraySegment<byte>(buffer, 0, length), CancellationToken.None);
            }

            /// <summary>
            /// Receives a message that ends the channel.
            /// </summary>
            public async Task FailAsync()
            {
                await HandleIncomingMessageAsync(0x00FFFFFFu, new ArraySegment<byte>([]), CancellationToken.None)
                    .ConfigureAwait(false);
            }

            private void OnSent(byte[] chunk)
            {
                ReadRequest message = BinaryDecoder.DecodeMessage<ReadRequest>(
                    chunk.AsSpan(kHeaderSize).ToArray(), Quotas.MessageContext);
                var request = new SentRequest(
                    BitConverter.ToUInt32(chunk, 20), message.RequestHeader.RequestHandle);
                Sent.Enqueue(request);
                Unanswered.Enqueue(request);
            }

            private const int kHeaderSize = 24;
            private uint m_sequenceNumber;

            private static readonly FieldInfo s_lastRequestId = typeof(UaSCUaBinaryClientChannel)
                .GetField("m_lastRequestId", BindingFlags.Instance | BindingFlags.NonPublic)!;
        }

        /// <summary>
        /// A transport that hands what is sent to the test and never receives.
        /// </summary>
        private sealed class CapturingTransport : IUaSCByteTransport, IUaSCByteTransportFactory
        {
            public Action<byte[]>? Sent { get; init; }

            public EndPoint? LocalEndpoint => null;

            public EndPoint? RemoteEndpoint => null;

            public TransportChannelFeatures Features => default;

            public string Implementation => "UA-FAKE";

            public IUaSCByteTransport Create(
                BufferManager bufferManager, int receiveBufferSize, ITelemetryContext telemetry)
            {
                return this;
            }

            public ValueTask ConnectAsync(Uri url, CancellationToken ct)
            {
                return default;
            }

            public ValueTask SendChunkAsync(ReadOnlyMemory<byte> chunk, CancellationToken ct)
            {
                // the writer may send several messages at once
                byte[] bytes = chunk.ToArray();
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int size = BitConverter.ToInt32(bytes, offset + 4);
                    Sent?.Invoke(bytes.AsSpan(offset, size).ToArray());
                    offset += size;
                }
                return default;
            }

            public async ValueTask SendChunkAsync(BufferCollection buffers, CancellationToken ct)
            {
                byte[] bytes = [.. buffers.SelectMany(segment => segment)];
                await SendChunkAsync(new ReadOnlyMemory<byte>(bytes), ct).ConfigureAwait(false);
            }

            public async ValueTask<ArraySegment<byte>> ReceiveChunkAsync(CancellationToken ct)
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return default;
            }

            public void Close()
            {
            }
        }
    }
}
