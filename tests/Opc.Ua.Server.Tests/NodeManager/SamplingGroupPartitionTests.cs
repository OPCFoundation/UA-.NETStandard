// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that a sampling group whose cycle does not fit its interval is sampled in
    /// parallel partitions: every item is sampled once per cycle, the partitions run at the
    /// same time, the samples of each item stay in order, and a group that one worker samples
    /// in time is not split.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Category("SamplingGroup")]
    public sealed class SamplingGroupPartitionTests
    {
        /// <summary>
        /// No partition is smaller than the minimum size, and there are never more than the maximum.
        /// </summary>
        [TestCase(0, 256, 24, 1)]
        [TestCase(255, 256, 24, 1)]
        [TestCase(512, 256, 24, 2)]
        [TestCase(1000, 256, 24, 3)]
        [TestCase(100_000, 256, 24, 24)]
        [TestCase(100_000, 256, 1, 1)]
        [TestCase(10, 0, 24, 10)]
        [TestCase(10, 1, 4, 4)]
        public void MaxPartitionsFollowSizeAndCap(int items, int minSize, int max, int expected)
        {
            Assert.That(SamplingGroup.GetMaxPartitions(items, minSize, max), Is.EqualTo(expected));
        }

        /// <summary>
        /// A cycle that one worker finishes in time is never split, however large the group.
        /// </summary>
        [TestCase(0.0)]
        [TestCase(30.0)]
        [TestCase(69.0)]
        public void CycleThatFitsIsNotSplit(double wallPercent)
        {
            Assert.That(
                SamplingGroup.GetAdaptedPartitionCount(1, wallPercent, wallPercent, 100, 24),
                Is.EqualTo(1));
        }

        /// <summary>
        /// A cycle that takes too long is split so that each partition takes about half the
        /// interval, capped by the maximum.
        /// </summary>
        [TestCase(80.0, 24, 2)]
        [TestCase(160.0, 24, 4)]
        [TestCase(1000.0, 24, 20)]
        [TestCase(1000.0, 8, 8)]
        [TestCase(80.0, 1, 1)]
        public void SlowCycleIsSplitToHalfTheInterval(double workPercent, int max, int expected)
        {
            Assert.That(
                SamplingGroup.GetAdaptedPartitionCount(1, workPercent, workPercent, 100, max),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// A split cycle that is still too slow gets at least one more partition, even when its
        /// summed work suggests it has enough.
        /// </summary>
        [Test]
        public void StillSlowSplitCycleGrowsByAtLeastOne()
        {
            Assert.That(SamplingGroup.GetAdaptedPartitionCount(4, 75, 150, 100, 24), Is.EqualTo(5));
        }

        /// <summary>
        /// A split is kept while its work needs it and undone once fewer partitions fit again,
        /// with the overhead of the parallel cycles counted.
        /// </summary>
        [TestCase(4, 40.0, 160.0, 4)]
        [TestCase(4, 30.0, 120.0, 3)]
        [TestCase(4, 10.0, 40.0, 1)]
        [TestCase(2, 30.0, 60.0, 2)]
        public void SplitShrinksOnlyWhenFewerPartitionsFit(int current, double wall, double work, int expected)
        {
            Assert.That(SamplingGroup.GetAdaptedPartitionCount(current, wall, work, 100, 24), Is.EqualTo(expected));
        }

        /// <summary>
        /// A split whose cost is uneven over its items is not shrunk while its slowest partition
        /// would overrun with fewer partitions, although the summed work would fit: shrinking
        /// would only split it again in the next window.
        /// </summary>
        /// <remarks>
        /// 1,024 items at 100 ms: the first 256 take 65 ms, each other quarter 20 ms. Three
        /// partitions would take about 72 ms, over the split threshold.
        /// </remarks>
        [TestCase(4, 65.0, 125.0, 4)]
        [TestCase(4, 35.0, 80.0, 3)]
        [TestCase(8, 20.0, 60.0, 4)]
        public void UnevenSplitDoesNotShrinkIntoAnOverrun(int current, double wall, double work, int expected)
        {
            Assert.That(SamplingGroup.GetAdaptedPartitionCount(current, wall, work, 100, 24), Is.EqualTo(expected));
        }

        /// <summary>
        /// A group whose item costs are uneven settles on one partition count instead of
        /// shrinking and splitting again every window, also when its cost concentrates where
        /// the boundaries of fewer partitions cut it badly.
        /// </summary>
        /// <param name="shape">The distribution of the costs over 1,024 items at 100 ms.</param>
        [TestCase("FirstQuarterHeavy")]
        [TestCase("MiddleBoundaryHeavy")]
        public void UnevenSplitSettles(string shape)
        {
            const int kItemCount = 1024;
            double[] costs = new double[kItemCount];
            switch (shape)
            {
                case "FirstQuarterHeavy":
                    // the first 256 items take 65 ms, each other quarter 20 ms.
                    for (int ii = 0; ii < kItemCount; ii++)
                    {
                        costs[ii] = (ii < 256 ? 65.0 : 20.0) / 256;
                    }
                    break;
                case "MiddleBoundaryHeavy":
                    // each outer quarter takes 30 ms and items 511 and 512 37 ms each.
                    for (int ii = 0; ii < kItemCount; ii++)
                    {
                        costs[ii] = ii < 256 || ii >= 768 ? 30.0 / 256 : 0;
                    }
                    costs[511] = 37;
                    costs[512] = 37;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
            }

            var adapter = new SamplingGroup.PartitionCountAdapter();
            int count = 1;
            var counts = new List<int>();
            for (int window = 0; window < 12; window++)
            {
                double wall = 0;
                double work = 0;
                for (int ii = 0; ii < count; ii++)
                {
                    // the same contiguous slices as the sampling loop.
                    int start = (int)((long)kItemCount * ii / count);
                    int end = (int)((long)kItemCount * (ii + 1) / count);
                    double cost = 0;
                    for (int jj = start; jj < end; jj++)
                    {
                        cost += costs[jj];
                    }
                    wall = Math.Max(wall, cost);
                    work += cost;
                }

                count = adapter.Next(count, wall, work, 100, 24);
                counts.Add(count);
            }

            Assert.That(counts.Skip(5), Has.All.EqualTo(counts[^1]), string.Join(",", counts));
        }

        /// <summary>
        /// A shrink that overran is tried again once the work of the group dropped.
        /// </summary>
        [Test]
        public void OverrunShrinkIsRetriedAfterTheLoadDrops()
        {
            var adapter = new SamplingGroup.PartitionCountAdapter();
            Assert.That(adapter.Next(4, 37, 134, 100, 24), Is.EqualTo(3), "the shrink is tried");
            Assert.That(adapter.Next(3, 74, 134, 100, 24), Is.EqualTo(4), "it overran");
            Assert.That(adapter.Next(4, 37, 134, 100, 24), Is.EqualTo(4), "it is not tried again");
            Assert.That(adapter.Next(4, 20, 80, 100, 24), Is.EqualTo(2), "the load dropped");
        }

        /// <summary>
        /// The partitions of a large group read concurrently, each item is read in exactly one
        /// partition, and the values queued on every item arrive in the order they were read.
        /// </summary>
        [Test]
        public async Task PartitionsSampleInParallelAndInOrderAsync()
        {
            const int kItems = 40;
            const int kPartitions = 4;
            const int kCycles = 5;

            int inFlight = 0;
            int maxInFlight = 0;
            int reads = 0;
            var allInFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var harness = new Harness(kItems, 50, ReadAsync, group => group.FixedPartitions = kPartitions);
            await harness.StartAsync(async () =>
            {
                await allInFlight.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                await done.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }).ConfigureAwait(false);

            Assert.That(Volatile.Read(ref maxInFlight), Is.EqualTo(kPartitions));
            Assert.That(harness.ReadSizes, Has.All.EqualTo(kItems / kPartitions));
            harness.AssertEveryItemInOrder(kCycles);

            async Task ReadAsync(int count)
            {
                int current = Interlocked.Increment(ref inFlight);
                int observed;
                while ((observed = Volatile.Read(ref maxInFlight)) < current &&
                    Interlocked.CompareExchange(ref maxInFlight, current, observed) != observed)
                {
                }

                // the first cycle blocks until every partition reads at the same time.
                if (current == kPartitions)
                {
                    allInFlight.TrySetResult(true);
                }
                await allInFlight.Task.ConfigureAwait(false);
                Interlocked.Decrement(ref inFlight);
                // the first read of the next cycle: every partition has queued the last one.
                if (Interlocked.Increment(ref reads) > kPartitions * kCycles)
                {
                    done.TrySetResult(true);
                }
            }
        }

        /// <summary>
        /// A large group whose reads take a fraction of the interval stays in one partition:
        /// splitting it would only cost CPU.
        /// </summary>
        /// <remarks>
        /// The group measures its cycles on a clock that only the reads advance, so each cycle
        /// takes 30 ms of the 100 ms interval however slow the runner is. On the real clock a
        /// loaded runner made the harness overhead or one stall look like an overrun, and the
        /// group was split.
        /// </remarks>
        [Test]
        public async Task GroupThatFitsItsIntervalIsNotSplitAsync()
        {
            const int kItems = 1024;
            int reads = 0;
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new CycleClock();

            // 100 ms interval: the 1 s window of 10 cycles is evaluated at least twice.
            using var harness = new Harness(kItems, 100, count =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(30));
                if (Interlocked.Increment(ref reads) >= 25)
                {
                    done.TrySetResult(true);
                }
                return Task.CompletedTask;
            }, group => { group.MinPartitionSize = 16; group.MaxPartitions = 8; }, clock);
            await harness.StartAsync(() => done.Task.WaitAsync(TimeSpan.FromSeconds(30))).ConfigureAwait(false);

            Assert.That(harness.ReadSizes, Has.All.EqualTo(kItems));
            harness.AssertEveryItemInOrder(10);
        }

        /// <summary>
        /// A group whose reads take longer than its interval is split into partitions that are
        /// read in parallel, and its items keep their order across the split.
        /// </summary>
        [Test]
        public async Task GroupThatOverrunsItsIntervalIsSplitAsync()
        {
            const int kItems = 1024;
            var split = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int splitReads = 0;

            // a read of all items takes 120 ms of a 100 ms interval; half of them 60 ms.
            using var harness = new Harness(kItems, 100, async count =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(120.0 * count / kItems)).ConfigureAwait(false);
                if (count < kItems && Interlocked.Increment(ref splitReads) >= 8)
                {
                    split.TrySetResult(true);
                }
            }, group => { group.MinPartitionSize = 16; group.MaxPartitions = 8; });
            await harness.StartAsync(() => split.Task.WaitAsync(TimeSpan.FromSeconds(30))).ConfigureAwait(false);

            int[] sizes = harness.ReadSizes;
            Assert.That(sizes[0], Is.EqualTo(kItems), "the group starts in one partition");
            Assert.That(sizes.Min(), Is.LessThanOrEqualTo(kItems / 2), "the group was split");
            harness.AssertEveryItemInOrder(5);
        }

        /// <summary>
        /// A heavily overloaded group is split after about one second of sampling, not after
        /// the cycles one second of its interval would hold.
        /// </summary>
        [Test]
        public async Task OverloadedGroupIsSplitAfterAboutOneSecondAsync()
        {
            const int kItems = 1024;
            var split = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopwatch = Stopwatch.StartNew();

            // a read of all items takes 200 ms of a 20 ms interval: 50 cycles would take 10 s.
            using var harness = new Harness(kItems, 20, async count =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200.0 * count / kItems)).ConfigureAwait(false);
                if (count < kItems)
                {
                    split.TrySetResult(true);
                }
            }, group => { group.MinPartitionSize = 16; group.MaxPartitions = 8; });
            await harness.StartAsync(() => split.Task.WaitAsync(TimeSpan.FromSeconds(30))).ConfigureAwait(false);

            TestContext.Out.WriteLine($"split after {stopwatch.ElapsedMilliseconds} ms");
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        }

        /// <summary>
        /// Drives a sampling group with items of one session; every read returns, per item, the
        /// number of times the item was read, so the queued values show order and gaps.
        /// </summary>
        private sealed class Harness : IDisposable
        {
            public Harness(
                int itemCount,
                double interval,
                Func<int, Task> onRead,
                Action<SamplingGroup> configure,
                CycleClock? clock = null)
            {
                m_server = DeterministicServerMock.Create(out m_queueFactory);
                if (clock != null)
                {
                    // the sampling loop checks IsRunning once per iteration, before it waits
                    // for the next sample: the clock catches up with the real time there.
                    m_server.SetupGet(s => s.IsRunning).Returns(() =>
                    {
                        clock.Synchronize();
                        return true;
                    });
                }
                m_onRead = onRead;
                var session = new Mock<ISession>();
                session.SetupGet(s => s.Id).Returns(new NodeId(1));
                session.SetupGet(s => s.EffectiveIdentity).Returns(new UserIdentity());
                session.SetupGet(s => s.PreferredLocales).Returns([]);

                m_readCounters = new int[itemCount];
                m_queued = new List<int>[itemCount];
                for (int ii = 0; ii < itemCount; ii++)
                {
                    m_queued[ii] = [];
                }

                var nodeManager = new Mock<IAsyncNodeManager>();
                nodeManager.Setup(m => m.ReadAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<double>(),
                        It.IsAny<ArrayOf<ReadValueId>>(),
                        It.IsAny<IList<DataValue>>(),
                        It.IsAny<IList<ServiceResult>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns<OperationContext, double, ArrayOf<ReadValueId>, IList<DataValue>,
                        IList<ServiceResult>, CancellationToken>(
                        (_, _, nodesToRead, values, _, _) => new ValueTask(ReadAsync(nodesToRead, values)));
                nodeManager.Setup(m => m.ValidateRolePermissionsAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<NodeId>(),
                        It.IsAny<PermissionType>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<ServiceResult>(ServiceResult.Good));

                m_context = new OperationContext(
                    new RequestHeader(), null!, RequestType.CreateMonitoredItems, RequestLifetime.None, session.Object);
                m_group = new SamplingGroup(
                    m_server.Object,
                    nodeManager.Object,
                    [new SamplingRateGroup((int)interval, (int)interval, 4)],
                    m_context,
                    interval,
                    savedOwnerIdentity: null,
                    timeProvider: clock);
                configure(m_group);

                for (int ii = 0; ii < itemCount; ii++)
                {
                    int index = ii;
                    var item = new Mock<ISampledDataChangeMonitoredItem>();
                    item.SetupGet(m => m.Id).Returns((uint)(index + 1));
                    item.SetupGet(m => m.MonitoredItemType).Returns(MonitoredItemTypeMask.DataChange);
                    item.SetupGet(m => m.MonitoringMode).Returns(MonitoringMode.Reporting);
                    item.SetupGet(m => m.SamplingInterval).Returns(interval);
                    item.SetupGet(m => m.Session).Returns(session.Object);
                    item.SetupGet(m => m.ManagerHandle).Returns(new ItemHandle(index));
                    item.Setup(m => m.GetReadValueId()).Returns(() => new ReadValueId
                    {
                        NodeId = new NodeId((uint)index, 1),
                        AttributeId = Attributes.Value
                    });
                    item.Setup(m => m.QueueValue(in It.Ref<DataValue>.IsAny, It.IsAny<ServiceResult?>()))
                        .Callback(new QueueValueCallback((in DataValue value, ServiceResult _) =>
                        {
                            lock (m_queuedLock)
                            {
                                m_queued[index].Add(value.WrappedValue.TryGetValue(out int v) ? v : -1);
                            }
                        }));
                    m_items.Add(item);
                }
            }

            public int[] ReadSizes
            {
                get
                {
                    lock (m_readSizesLock)
                    {
                        return [.. m_readSizes];
                    }
                }
            }

            /// <summary>
            /// Starts sampling, waits for the condition and stops sampling again.
            /// </summary>
            public async Task StartAsync(Func<Task> until)
            {
                foreach (Mock<ISampledDataChangeMonitoredItem> item in m_items)
                {
                    // the initial value counts as queued, so every Read is a cycle of the loop.
                    Assert.That(m_group.StartMonitoring(m_context, item.Object, null, initialValueQueued: true), Is.True);
                }

                try
                {
                    Assert.That(m_group.ApplyChanges(), Is.False);
                    await until().ConfigureAwait(false);
                }
                finally
                {
                    foreach (Mock<ISampledDataChangeMonitoredItem> item in m_items)
                    {
                        m_group.StopMonitoring(item.Object);
                    }
                    m_group.ApplyChanges();
                }
            }

            /// <summary>
            /// Every item received at least the given number of values, in the order they were
            /// read and without gaps.
            /// </summary>
            public void AssertEveryItemInOrder(int minimum)
            {
                for (int ii = 0; ii < m_queued.Length; ii++)
                {
                    int[] values;
                    lock (m_queuedLock)
                    {
                        values = [.. m_queued[ii]];
                    }
                    Assert.That(values, Has.Length.GreaterThanOrEqualTo(minimum), $"item {ii}");
                    Assert.That(values, Is.EqualTo(Enumerable.Range(1, values.Length)), $"item {ii} out of order");
                }
            }

            public void Dispose()
            {
                m_group.Dispose();
                m_context.Dispose();
                m_queueFactory.Dispose();
            }

            private async Task ReadAsync(ArrayOf<ReadValueId> nodesToRead, IList<DataValue> values)
            {
                lock (m_readSizesLock)
                {
                    m_readSizes.Add(nodesToRead.Count);
                }

                await m_onRead(nodesToRead.Count).ConfigureAwait(false);

                for (int ii = 0; ii < nodesToRead.Count; ii++)
                {
                    if (nodesToRead[ii].Processed)
                    {
                        continue;
                    }
                    nodesToRead[ii].Processed = true;
                    int index = ((ItemHandle)nodesToRead[ii].Handle!).Index;
                    values[ii] = new DataValue(new Variant(Interlocked.Increment(ref m_readCounters[index])));
                }
            }

            private delegate void QueueValueCallback(in DataValue value, ServiceResult error);

            private readonly Mock<IServerInternal> m_server;
            private readonly MonitoredItemQueueFactory m_queueFactory;
            private readonly Func<int, Task> m_onRead;
            private readonly OperationContext m_context;
            private readonly SamplingGroup m_group;
            private readonly List<Mock<ISampledDataChangeMonitoredItem>> m_items = [];
            private readonly int[] m_readCounters;
            private readonly List<int>[] m_queued;
            private readonly List<int> m_readSizes = [];
            private readonly Lock m_readSizesLock = new();
            private readonly Lock m_queuedLock = new();
        }

        /// <summary>
        /// The manager handle of a test item, which the sampling loop passes to the Read.
        /// </summary>
        private sealed record ItemHandle(int Index);

        /// <summary>
        /// A clock for the sampling loop that runs in real time between the cycles, so the loop
        /// keeps its schedule, but stands still during a cycle except for the time the reads
        /// advance it by. The duration a cycle measures is then the simulated read cost only.
        /// </summary>
        private sealed class CycleClock : TimeProvider
        {
            public override long TimestampFrequency => Stopwatch.Frequency;

            public override long GetTimestamp()
            {
                lock (m_lock)
                {
                    return m_now;
                }
            }

            /// <summary>
            /// Moves the clock to the real time, unless the reads already moved it past it.
            /// </summary>
            public void Synchronize()
            {
                lock (m_lock)
                {
                    m_now = Math.Max(m_now, Stopwatch.GetTimestamp());
                }
            }

            /// <summary>
            /// Advances the clock by the simulated duration of a read.
            /// </summary>
            public void Advance(TimeSpan duration)
            {
                lock (m_lock)
                {
                    m_now += (long)(duration.TotalSeconds * Stopwatch.Frequency);
                }
            }

            private readonly Lock m_lock = new();
            private long m_now = Stopwatch.GetTimestamp();
        }
    }
}
