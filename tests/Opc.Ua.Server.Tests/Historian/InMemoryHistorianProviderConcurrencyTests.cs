// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2007: tests run without a SynchronizationContext; ConfigureAwait(false)
// adds noise without a behavioural benefit. Disabled file-level for the suite.
#pragma warning disable CA2007

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;

namespace Opc.Ua.Server.Tests.Historian
{
    /// <summary>
    /// Verifies the per-node locking of the in-memory historian: concurrent operations on
    /// different nodes keep every value, and a node removed while it is written is
    /// recreated instead of losing the write to the removed archive.
    /// </summary>
    [TestFixture]
    [Category("Historian")]
    [Parallelizable(ParallelScope.All)]
    public class InMemoryHistorianProviderConcurrencyTests
    {
        private const ushort NamespaceIndex = 1;
        private const int NodeCount = 4;
        private const int ValuesPerNode = 400;

        /// <summary>
        /// Concurrent single-value inserts, bulk inserts and paged reads of different nodes
        /// keep every value and page through each node completely.
        /// </summary>
        [Test]
        public async Task ConcurrentWritesAndPagedReadsOfDifferentNodesKeepEveryValueAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();
            var nodes = new NodeId[NodeCount];
            for (int n = 0; n < NodeCount; n++)
            {
                nodes[n] = new NodeId("node" + n, NamespaceIndex);
                provider.Register(nodes[n]);
            }

            using var stop = new CancellationTokenSource();
            var writers = new List<Task>();
            var readers = new List<Task>();
            for (int n = 0; n < NodeCount; n++)
            {
                NodeId nodeId = nodes[n];
                bool bulk = n % 2 == 0;
                writers.Add(Task.Run(async () =>
                {
                    for (int i = 0; i < ValuesPerNode; i++)
                    {
                        DataValue value = MakeValue(BaseTime.AddSeconds(i), i);
                        StatusCode status;
                        if (bulk)
                        {
                            ArrayOf<HistorianUpdateOutcome<DataValue>> outcome = await provider.InsertBatchAsync(
                                context,
                                new[] { new HistorianDataBatch(nodeId, new[] { value }) },
                                CancellationToken.None);
                            status = outcome[0].OperationResults[0];
                        }
                        else
                        {
                            HistorianUpdateOutcome<DataValue> outcome = await provider.InsertAsync(
                                context, nodeId, new[] { value }, CancellationToken.None);
                            status = outcome.OperationResults[0];
                        }
                        Assert.That(status, Is.EqualTo(StatusCodes.GoodEntryInserted));
                    }
                }));
                readers.Add(Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        int count = await CountValuesAsync(provider, context, nodeId, 50);
                        Assert.That(count, Is.InRange(0, ValuesPerNode));
                    }
                }));
            }

            try
            {
                await Task.WhenAll(writers);
            }
            finally
            {
                // stop and join the readers even when a writer failed.
                stop.Cancel();
                await Task.WhenAll(readers);
            }

            foreach (NodeId nodeId in nodes)
            {
                Assert.That(
                    await CountValuesAsync(provider, context, nodeId, 50),
                    Is.EqualTo(ValuesPerNode));
            }
        }

        /// <summary>
        /// A write racing <see cref="InMemoryHistorianProvider.Forget"/> lands in the
        /// archive the provider holds afterwards, never in the removed one: every value
        /// written after the last removal is read back.
        /// </summary>
        [Test]
        public async Task WritesRacingForgetLandInTheCurrentArchiveAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();
            var nodeId = new NodeId("forgotten", NamespaceIndex);
            provider.Register(nodeId);

            using var stop = new CancellationTokenSource();
            Task forgetter = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    provider.Forget(nodeId);
                }
            });
            try
            {
                for (int i = 0; i < ValuesPerNode; i++)
                {
                    await provider.InsertAsync(
                        context,
                        nodeId,
                        new[] { MakeValue(BaseTime.AddSeconds(i), i) },
                        CancellationToken.None);
                }
            }
            finally
            {
                // stop and join the forgetter even when an insert failed.
                stop.Cancel();
                await forgetter;
            }

            // the forgetter stopped: from here on every write must be readable.
            for (int i = 0; i < 10; i++)
            {
                HistorianUpdateOutcome<DataValue> outcome = await provider.InsertAsync(
                    context,
                    nodeId,
                    new[] { MakeValue(BaseTime.AddSeconds(ValuesPerNode + i), i) },
                    CancellationToken.None);
                Assert.That(StatusCode.IsGood(outcome.OperationResults[0]), Is.True);
            }
            Assert.That(await provider.IsHistorizingAsync(nodeId, CancellationToken.None), Is.True);
            int count = await CountValuesAsync(provider, context, nodeId, 1000);
            Assert.That(count, Is.GreaterThanOrEqualTo(10));
        }

        /// <summary>
        /// Reads of a node that was forgotten return an empty page.
        /// </summary>
        [Test]
        public async Task ReadAfterForgetReturnsEmptyPageAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();
            var nodeId = new NodeId("gone", NamespaceIndex);
            provider.Register(nodeId);
            await provider.InsertAsync(
                context, nodeId, new[] { MakeValue(BaseTime, 1) }, CancellationToken.None);

            Assert.That(provider.Forget(nodeId), Is.True);

            Assert.That(await CountValuesAsync(provider, context, nodeId, 10), Is.Zero);
            Assert.That(await provider.IsHistorizingAsync(nodeId, CancellationToken.None), Is.False);
        }

        /// <summary>
        /// The key selector is bound to the node's archive: registering a node as structured
        /// after its archive exists switches later writes to the structured keys, and a
        /// forgotten structured node comes back with the timestamp-only selector.
        /// </summary>
        [Test]
        public async Task KeySelectorFollowsTheArchiveAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();
            var nodeId = new NodeId("rebound", NamespaceIndex);
            provider.Register(nodeId);
            provider.RegisterStructured(nodeId, KeyValuePairStructuredDataKeySelector.Instance);

            HistorianUpdateOutcome<DataValue> structured = await provider.InsertAsync(
                context,
                nodeId,
                new[] { MakePair("A", BaseTime, 1), MakePair("B", BaseTime, 2) },
                CancellationToken.None);
            Assert.That(structured.OperationResults[0], Is.EqualTo(StatusCodes.GoodEntryInserted));
            Assert.That(structured.OperationResults[1], Is.EqualTo(StatusCodes.GoodEntryInserted));

            Assert.That(provider.Forget(nodeId), Is.True);

            HistorianUpdateOutcome<DataValue> plain = await provider.InsertAsync(
                context,
                nodeId,
                new[] { MakePair("A", BaseTime, 1), MakePair("B", BaseTime, 2) },
                CancellationToken.None);
            Assert.That(plain.OperationResults[0], Is.EqualTo(StatusCodes.GoodEntryInserted));
            Assert.That(StatusCode.IsBad(plain.OperationResults[1]), Is.True);
            Assert.That(await CountValuesAsync(provider, context, nodeId, 10), Is.EqualTo(1));
        }

        /// <summary>
        /// A write that holds the archive lock of one node does not block a read of
        /// another node: the read completes while the write is still parked inside the
        /// lock. A provider-wide lock fails this test.
        /// </summary>
        [Test]
        public async Task ReadOfOneNodeIsNotBlockedByAWriteHoldingAnotherNodeAsync()
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();
            var otherNode = new NodeId("other", NamespaceIndex);
            provider.Register(otherNode);
            await provider.InsertAsync(
                context, otherNode, new[] { MakeValue(BaseTime, 1) }, CancellationToken.None);

            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            bool releasedByTest = false;
            var heldNode = new NodeId("held", NamespaceIndex);
            provider.RegisterStructured(heldNode, new GatedKeySelector(() =>
            {
                entered.Set();
                // outlasts the read deadline, so the lock is still held while the read runs.
                releasedByTest = release.Wait(GateTimeout + GateTimeout);
            }));

            Task writer = RunOnOwnThread(() => WriteAsync(
                provider, context, RacingWrite.Insert, heldNode, MakeValue(BaseTime, 2)));
            try
            {
                Assert.That(entered.Wait(GateTimeout), Is.True, "The write never took the archive lock.");

                Task<int> read = Task.Run(() => CountValuesAsync(provider, context, otherNode, 10));
                Task first = await Task.WhenAny(read, Task.Delay(GateTimeout));
                Assert.That(first, Is.SameAs(read), "The read of another node waited for the held archive lock.");
                Assert.That(await read, Is.EqualTo(1));
            }
            finally
            {
                release.Set();
                await writer;
            }

            // the write held the archive lock until the test released it, so the read
            // above ran while node A's lock was held.
            Assert.That(releasedByTest, Is.True, "The gate timed out before the test released it.");
        }

        /// <summary>
        /// A writer that looked the archive up before <see cref="InMemoryHistorianProvider.Forget"/>
        /// and takes its lock only after the removal retries against the archive the
        /// provider holds afterwards, so its value is not lost in the removed archive.
        /// </summary>
        [TestCase(RacingWrite.Insert)]
        [TestCase(RacingWrite.InsertBatch)]
        [TestCase(RacingWrite.InsertAtomic)]
        public async Task WriteBlockedOnARemovedArchiveLandsInTheCurrentArchiveAsync(RacingWrite operation)
        {
            using var provider = new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
            HistorianOperationContext context = CreateContext();

            // warm the write path up, so the racer does not block on anything but the lock.
            var warmNode = new NodeId("warm", NamespaceIndex);
            provider.Register(warmNode);
            await WriteAsync(provider, context, operation, warmNode, MakeValue(BaseTime, 0));

            var nodeId = new NodeId("raced", NamespaceIndex);
            using var entered = new ManualResetEventSlim();
            using var forget = new ManualResetEventSlim();
            bool forgotten = false;
            // the holder parks inside the archive lock, then removes the archive while it
            // still holds the lock (the lock is reentrant).
            provider.RegisterStructured(nodeId, new GatedKeySelector(() =>
            {
                entered.Set();
                if (forget.Wait(GateTimeout))
                {
                    forgotten = provider.Forget(nodeId);
                }
            }));

            Task holder = RunOnOwnThread(() => WriteAsync(
                provider, context, RacingWrite.Insert, nodeId, MakeValue(BaseTime, 1)));
            // the racer starts its write on a thread of its own, so that thread blocks on
            // the archive lock and the test can observe it waiting there.
            var racerStarted = new TaskCompletionSource<Task<StatusCode>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Task<StatusCode> racerWrite = racerStarted.Task.Unwrap();
            DateTime racerTime = BaseTime.AddSeconds(1);
            try
            {
                Assert.That(entered.Wait(GateTimeout), Is.True, "The holder never took the archive lock.");

                var racer = new Thread(() => racerStarted.SetResult(WriteAsync(
                    provider, context, operation, nodeId, MakeValue(racerTime, 2))))
                {
                    IsBackground = true
                };
                racer.Start();

                // the racer has looked the archive up and waits for its lock.
                Assert.That(
                    SpinWait.SpinUntil(
                        () => (racer.ThreadState & ThreadState.WaitSleepJoin) != 0,
                        GateTimeout),
                    Is.True,
                    "The racer never blocked on the archive lock.");
            }
            finally
            {
                forget.Set();
                await holder;
            }

            Task first = await Task.WhenAny(racerWrite, Task.Delay(GateTimeout));
            Assert.That(first, Is.SameAs(racerWrite), "The racer never finished.");
            Assert.That(forgotten, Is.True);
            Assert.That(await racerWrite, Is.EqualTo(StatusCodes.GoodEntryInserted));

            HistorianPage<HistoricalDataValue> page = await provider.ReadRawAsync(
                context,
                new HistorianRawReadRequest
                {
                    NodeId = nodeId,
                    StartTime = BaseTime,
                    EndTime = BaseTime.AddDays(1),
                    MaxValues = 10,
                    IsForward = true
                },
                default,
                CancellationToken.None);
            Assert.That(page.Values.Count, Is.EqualTo(1));
            Assert.That(page.Values[0].Value.SourceTimestamp, Is.EqualTo((DateTimeUtc)racerTime));
        }

        /// <summary>
        /// The write operations whose retry after a removal is tested.
        /// </summary>
        public enum RacingWrite
        {
            /// <summary><see cref="InMemoryHistorianProvider.InsertAsync"/>.</summary>
            Insert,

            /// <summary><see cref="InMemoryHistorianProvider.InsertBatchAsync"/>.</summary>
            InsertBatch,

            /// <summary><see cref="InMemoryHistorianProvider.InsertAtomicAsync"/>.</summary>
            InsertAtomic
        }

        private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Writes one value. The in-memory provider takes the archive lock before it
        /// returns, so the calling thread is the one that waits for and holds the lock.
        /// </summary>
        private static async Task<StatusCode> WriteAsync(
            InMemoryHistorianProvider provider,
            HistorianOperationContext context,
            RacingWrite operation,
            NodeId nodeId,
            DataValue value)
        {
            switch (operation)
            {
                case RacingWrite.InsertBatch:
                    ArrayOf<HistorianUpdateOutcome<DataValue>> batch = await provider.InsertBatchAsync(
                        context,
                        new[] { new HistorianDataBatch(nodeId, new[] { value }) },
                        CancellationToken.None);
                    return batch[0].OperationResults[0];
                case RacingWrite.InsertAtomic:
                    HistorianUpdateOutcome<DataValue> atomic = await provider.InsertAtomicAsync(
                        context, nodeId, new[] { value }, CancellationToken.None);
                    return atomic.OperationResults[0];
                default:
                    HistorianUpdateOutcome<DataValue> single = await provider.InsertAsync(
                        context, nodeId, new[] { value }, CancellationToken.None);
                    return single.OperationResults[0];
            }
        }

        /// <summary>
        /// Starts a write on a dedicated thread, so a write parked in the archive lock
        /// does not hold a thread-pool thread.
        /// </summary>
        private static Task<StatusCode> RunOnOwnThread(Func<Task<StatusCode>> write)
        {
            return Task.Factory.StartNew(
                write,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }

        /// <summary>
        /// A timestamp-only key selector that runs a callback the first time it builds a
        /// key. Writers build keys under the archive lock, so the callback runs while the
        /// write holds that lock.
        /// </summary>
        private sealed class GatedKeySelector : IHistorianStructuredDataKeySelector
        {
            private Action? m_onFirstKey;

            public GatedKeySelector(Action onFirstKey)
            {
                m_onFirstKey = onFirstKey;
            }

            public ArrayOf<QualifiedName> UniquenessFields { get; } =
                new QualifiedName[] { new(BrowseNames.SourceTimestamp) };

            public bool TryGetUniquenessKey(in DataValue value, out ByteString uniquenessKey)
            {
                Interlocked.Exchange(ref m_onFirstKey, null)?.Invoke();
                uniquenessKey = ByteString.Empty;
                return true;
            }
        }

        private static DataValue MakePair(string name, DateTime sourceTimestamp, double reading)
        {
            var pair = new KeyValuePair
            {
                Key = new QualifiedName(name, NamespaceIndex),
                Value = new Variant(reading)
            };
            return new DataValue(
                new Variant(new ExtensionObject(pair)),
                StatusCodes.Good,
                sourceTimestamp: sourceTimestamp,
                serverTimestamp: sourceTimestamp);
        }

        private static async Task<int> CountValuesAsync(
            InMemoryHistorianProvider provider,
            HistorianOperationContext context,
            NodeId nodeId,
            uint pageSize)
        {
            var request = new HistorianRawReadRequest
            {
                NodeId = nodeId,
                StartTime = BaseTime,
                EndTime = BaseTime.AddDays(1),
                MaxValues = pageSize,
                IsForward = true
            };
            int count = 0;
            HistorianResumeToken token = default;
            while (true)
            {
                HistorianPage<HistoricalDataValue> page = await provider.ReadRawAsync(
                    context, request, token, CancellationToken.None);
                count += page.Values.Count;
                if (page.IsFinal)
                {
                    return count;
                }
                token = page.NextToken;
            }
        }

        private static readonly DateTime BaseTime = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static DataValue MakeValue(DateTime sourceTimestamp, double value)
        {
            return new DataValue(new Variant(value), StatusCodes.Good, sourceTimestamp: sourceTimestamp, serverTimestamp: sourceTimestamp);
        }

        private static HistorianOperationContext CreateContext()
        {
            var mockTelemetry = new Mock<ITelemetryContext>();
            var mockServer = new Mock<IServerInternal>();
            mockServer.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
            mockServer.Setup(s => s.ServerUris).Returns(new StringTable());
            mockServer.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
            mockServer.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            mockServer.Setup(s => s.Telemetry).Returns(mockTelemetry.Object);

            var opContext = new OperationContext(
                new RequestHeader(), null, RequestType.HistoryUpdate, RequestLifetime.None);
            var systemContext = new ServerSystemContext(mockServer.Object, opContext);
            return new HistorianOperationContext(
                systemContext, opContext, null, HistoryUpdateType.Insert);
        }
    }
}
