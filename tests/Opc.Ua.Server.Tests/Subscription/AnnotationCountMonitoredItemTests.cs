// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Server.Tests.NodeManager;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// AnnotationCount aggregate filter of a monitored item: the count comes from the annotation
    /// history of the node and never from the data values (Part 13 §5.4.3.20).
    /// </summary>
    [TestFixture]
    [Category("MonitoredItem")]
    public sealed class AnnotationCountMonitoredItemTests
    {
        /// <summary>
        /// The intervals lie in the future, so only raw values complete them and publishing, which
        /// ends an interval the clock has passed, does not.
        /// </summary>
        private static readonly DateTimeUtc s_start = new(2090, 1, 1, 0, 0, 0);

        private MonitoredItemQueueFactory m_queues = null!;
        private AggregateManager m_aggregates = null!;
        private Mock<IServerInternal> m_server = null!;

        [SetUp]
        public async Task SetUpAsync()
        {
            m_server = DeterministicServerMock.Create(out m_queues);
            m_aggregates = new AggregateManager(m_server.Object);
            m_server.SetupGet(value => value.AggregateManager).Returns(m_aggregates);
            m_server.SetupGet(value => value.ServerNodeManager).Returns(new Mock<IServerNodeManager>().Object);
            m_server.SetupGet(value => value.Capabilities).Returns(new Mock<IServerCapabilitiesRegistry>().Object);
            await m_aggregates.RegisterFactoryAsync(
                ObjectIds.AggregateFunction_AnnotationCount,
                "AnnotationCount",
                Aggregators.CreateStandardCalculator).ConfigureAwait(false);
        }

        [TearDown]
        public void TearDown()
        {
            m_aggregates.Dispose();
            m_queues.Dispose();
        }

        [Test]
        public void ItemOfNodeManagerWithoutAnnotationsReportsZero()
        {
            using DataChangeMonitoredItem item = CreateItem(new Mock<IAsyncNodeManager>().Object);
            QueueRawValues(item);

            Assert.That(Publish(item).Select(Count), Is.EqualTo(new int?[] { 0, 0, 0 }));
        }

        [Test]
        public async Task ItemReportsAnnotationsPerHalfOpenIntervalAsync()
        {
            using DataChangeMonitoredItem item = CreateItem(Source(_ => new([
                s_start.AddMilliseconds(3000),
                s_start.AddMilliseconds(2000),
                s_start.AddMilliseconds(999),
                s_start
            ])));
            QueueRawValues(item);

            List<DataValue> values = await PublishAsync(item, 3).ConfigureAwait(false);

            Assert.That(values.Select(Count), Is.EqualTo(new int?[] { 2, 0, 1 }));
            Assert.That(values.Select(v => v.SourceTimestamp), Is.EqualTo(new[]
            {
                s_start, s_start.AddMilliseconds(1000), s_start.AddMilliseconds(2000)
            }));
            Assert.That(values.Select(v => v.ServerTimestamp), Is.EqualTo(new[]
            {
                s_start.AddMilliseconds(1000), s_start.AddMilliseconds(2000), s_start.AddMilliseconds(3000)
            }));
            Assert.That(values.Select(v => v.StatusCode.AggregateBits), Is.All.EqualTo(AggregateBits.Calculated));
        }

        [Test]
        public async Task FailedAnnotationReadReportsBadIntervalsAsync()
        {
            using DataChangeMonitoredItem item = CreateItem(
                Source(_ => throw new ServiceResultException(StatusCodes.BadUserAccessDenied)));
            QueueRawValues(item);

            List<DataValue> values = await PublishAsync(item, 3).ConfigureAwait(false);

            Assert.That(values.Select(v => v.StatusCode.Code), Is.All.EqualTo(StatusCodes.BadUserAccessDenied.Code));
            Assert.That(values.Select(v => v.WrappedValue.IsNull), Is.All.True);
        }

        /// <summary>
        /// A historian that gives up a read or fails without a StatusCode still completes the intervals.
        /// </summary>
        [Test]
        public async Task HistorianExceptionWithoutStatusCodeReportsBadIntervalsAsync([Values] bool cancelled)
        {
            Exception failure = cancelled ? new OperationCanceledException() : new InvalidOperationException();
            using DataChangeMonitoredItem item = CreateItem(Source(_ => throw failure));
            QueueRawValues(item);

            List<DataValue> values = await PublishAsync(item, 3).ConfigureAwait(false);

            StatusCode expected = cancelled ? StatusCodes.BadTimeout : StatusCodes.BadUnexpectedError;
            Assert.That(values.Select(v => v.StatusCode.Code), Is.All.EqualTo(expected.Code));
            Assert.That(values.Select(v => v.SourceTimestamp), Is.EqualTo(new[]
            {
                s_start, s_start.AddMilliseconds(1000), s_start.AddMilliseconds(2000)
            }));
        }

        [Test]
        public async Task DisabledItemDropsIntervalsWaitingForAnnotationsAsync()
        {
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<List<DateTimeUtc>>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            using DataChangeMonitoredItem item = CreateItem(Source(_ =>
            {
                reads++;
                reading.TrySetResult(true);
                return reads == 1 ? new(release.Task) : new([]);
            }));
            item.QueueValue(Raw(500), ServiceResult.Good);
            item.QueueValue(Raw(1500), ServiceResult.Good);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            item.SetMonitoringMode(MonitoringMode.Disabled);
            item.SetMonitoringMode(MonitoringMode.Reporting);
            release.SetResult([s_start]);
            item.QueueValue(Raw(2500), ServiceResult.Good);

            // only the interval completed after the item was enabled again is reported.
            List<DataValue> values = await PublishAsync(item, 1).ConfigureAwait(false);
            Assert.That(values.Select(v => v.SourceTimestamp), Is.EqualTo(new[] { s_start.AddMilliseconds(1000) }));
        }

        /// <summary>
        /// While a read is stuck, the item holds no more intervals than its queue can report, and
        /// reports the loss with the Overflow bit.
        /// </summary>
        [Test]
        public async Task StuckAnnotationReadBoundsPendingIntervalsAsync()
        {
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<List<DateTimeUtc>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ranges = new List<DateTimeUtc>();
            using DataChangeMonitoredItem item = CreateItem(Source(start =>
            {
                ranges.Add(start);
                reading.TrySetResult(true);
                return ranges.Count == 1 ? new(release.Task) : new([]);
            }));
            item.QueueValue(Raw(500), ServiceResult.Good);
            item.QueueValue(Raw(1500), ServiceResult.Good);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            for (int i = 2; i <= 20; i++)
            {
                item.QueueValue(Raw((i * 1000) + 500), ServiceResult.Good);
            }
            release.SetResult([]);

            List<DataValue> values = await PublishAsync(item, 4, waitFor: s_start.AddMilliseconds(19000))
                .ConfigureAwait(false);

            // queue size 4: the 4 newest intervals (16 to 19) were kept for the second read.
            Assert.That(ranges, Is.EqualTo(new[] { s_start, s_start.AddMilliseconds(16000) }));
            Assert.That(values[^1].SourceTimestamp, Is.EqualTo(s_start.AddMilliseconds(19000)));
            Assert.That(values.Exists(v => v.StatusCode.Overflow), Is.True);
        }

        /// <summary>
        /// The counts of several intervals become available at once when a read was slow. The
        /// sampling interval of the item does not merge them.
        /// </summary>
        [Test]
        public async Task DelayedAnnotationReadKeepsEveryIntervalWithSamplingIntervalAsync()
        {
            var release = new TaskCompletionSource<List<DateTimeUtc>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using DataChangeMonitoredItem item = CreateItem(Source(_ => new(release.Task)), samplingInterval: 60_000);
            QueueRawValues(item);
            release.SetResult([s_start.AddMilliseconds(1200)]);

            List<DataValue> values = await PublishAsync(item, 3).ConfigureAwait(false);

            Assert.That(values.Select(Count), Is.EqualTo(new int?[] { 0, 1, 0 }));
            Assert.That(values.Exists(v => v.StatusCode.Overflow), Is.False);
        }

        /// <summary>
        /// A historian that ignores the cancellation token does not hold back the results. It is not
        /// called again before it returns, and its late result is not reported.
        /// </summary>
        [Test]
        public async Task HistorianIgnoringCancellationReportsTimeoutAsync()
        {
            var release = new TaskCompletionSource<List<DateTimeUtc>>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            using DataChangeMonitoredItem item = CreateItem(Source(
                _ => Interlocked.Increment(ref reads) == 1 ? new(release.Task) : new([s_start.AddMilliseconds(2200)])));
            item.AnnotationReadTimeout = TimeSpan.FromMilliseconds(200);
            item.QueueValue(Raw(0), ServiceResult.Good);
            item.QueueValue(Raw(1500), ServiceResult.Good);
            List<DataValue> first = await PublishAsync(item, 1).ConfigureAwait(false);
            item.QueueValue(Raw(2500), ServiceResult.Good);
            List<DataValue> second = await PublishAsync(item, 1).ConfigureAwait(false);

            Assert.That(first.Concat(second).Select(v => v.StatusCode.Code), Is.All.EqualTo(StatusCodes.BadTimeout.Code));
            Assert.That(first.Concat(second).Select(v => v.SourceTimestamp), Is.EqualTo(new[]
            {
                s_start, s_start.AddMilliseconds(1000)
            }));
            Assert.That(Volatile.Read(ref reads), Is.EqualTo(1));

            item.AnnotationReadTimeout = TimeSpan.FromSeconds(30);
            release.SetResult([s_start]);
            item.QueueValue(Raw(3500), ServiceResult.Good);
            List<DataValue> third = await PublishAsync(item, 1).ConfigureAwait(false);

            Assert.That(third.Select(v => v.SourceTimestamp), Is.EqualTo(new[] { s_start.AddMilliseconds(2000) }));
            Assert.That(third.Select(Count), Is.EqualTo(new int?[] { 1 }));
        }

        /// <summary>
        /// Raw values and annotations together are the data: an interval between two annotations has
        /// data, and only an interval that overlaps an edge of all data is Partial.
        /// </summary>
        [TestCase(100, 2500, new[] { 1, 0, 1, 0 }, new[] { true, false, false, false })]
        [TestCase(1500, 2500, new[] { -1, 1, 1, 0 }, new[] { false, true, false, false })]
        [TestCase(-500, 2500, new[] { 0, 0, 1, 0 }, new[] { false, false, false, false })]
        public async Task StatusFollowsFromRawValuesAndAnnotationsAsync(
            int firstAnnotation,
            int secondAnnotation,
            int[] counts,
            bool[] partial)
        {
            using DataChangeMonitoredItem item = CreateItem(Source(_ => new([
                s_start.AddMilliseconds(firstAnnotation),
                s_start.AddMilliseconds(secondAnnotation)
            ])));
            item.QueueValue(Raw(3500), ServiceResult.Good);
            item.QueueValue(Raw(4500), ServiceResult.Good);

            List<DataValue> values = await PublishAsync(item, 4).ConfigureAwait(false);

            Assert.That(values.Select(v => Count(v) ?? -1), Is.EqualTo(counts));
            Assert.That(
                values.Select(v => v.StatusCode.CodeBits),
                Is.EqualTo(counts.Select(c => c < 0 ? StatusCodes.BadNoData.CodeBits : StatusCodes.Good.CodeBits)));
            Assert.That(
                values.Select(v => (v.StatusCode.AggregateBits & AggregateBits.Partial) != 0),
                Is.EqualTo(partial));
        }

        /// <summary>
        /// Intervals discarded while a read is stuck are counted, and the Overflow bit is on the
        /// value next to them, also when a larger queue has room for all that is left.
        /// </summary>
        [TestCase(true, new[] { 0, 16, 17, 18, 19 }, 16)]
        [TestCase(false, new[] { 0, 1, 2, 3, 19 }, 19)]
        public async Task DiscardedIntervalsAreReportedAfterQueueGrowsAsync(
            bool discardOldest,
            int[] intervals,
            int overflow)
        {
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<List<DateTimeUtc>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using DataChangeMonitoredItem item = CreateItem(
                Source(_ =>
                {
                    reading.TrySetResult(true);
                    return new(release.Task);
                }),
                discardOldest: discardOldest);
            // items report the overflow only to a subscription the server runs.
            using Session session = TestSessions.Create(m_server.Object);
            using var subscription = new Subscription(m_server.Object, session, 2, 1000, 10, 5, 0, 0, true, 10);
            item.SubscriptionCallback = subscription;
            item.QueueValue(Raw(500), ServiceResult.Good);
            item.QueueValue(Raw(1500), ServiceResult.Good);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            for (int i = 2; i <= 20; i++)
            {
                item.QueueValue(Raw((i * 1000) + 500), ServiceResult.Good);
            }

            ServerAggregateFilter filter = CreateFilter(s_start);
            ServiceResult? modified = item.ModifyAttributes(
                DiagnosticsMasks.None, TimestampsToReturn.Both, 3, filter, filter, null, 0, 10, discardOldest);
            release.SetResult([]);
            List<DataValue> values = await PublishAsync(item, intervals.Length).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(modified), Is.True);
            Assert.That(
                values.Select(v => v.SourceTimestamp),
                Is.EqualTo(intervals.Select(i => s_start.AddMilliseconds(i * 1000))));
            Assert.That(
                values.FindAll(v => v.StatusCode.Overflow).Select(v => v.SourceTimestamp),
                Is.EqualTo(new[] { s_start.AddMilliseconds(overflow * 1000) }));
            Assert.That(subscription.Diagnostics.MonitoringQueueOverflowCount, Is.EqualTo(15u));
        }

        /// <summary>
        /// Without a raw value the annotations alone are the data.
        /// </summary>
        [Test]
        public async Task StatusFollowsFromAnnotationsWithoutRawValueAsync()
        {
            // publishing ends the intervals, one at a time, as they lie in the past.
            DateTimeUtc start = new(2024, 1, 1, 0, 0, 0);
            using DataChangeMonitoredItem item = CreateItem(
                Source(_ => new([start.AddMilliseconds(1500), start.AddMilliseconds(2500)])),
                queueSize: 1000,
                start: start);
            item.QueueValue(new DataValue(Variant.Null, StatusCodes.BadNoData, start, start), null);

            List<DataValue> values = await PublishAsync(item, 4).ConfigureAwait(false);

            Assert.That(values.Take(4).Select(Count), Is.EqualTo(new int?[] { null, 1, 1, null }));
            Assert.That(values.Take(4).Select(v => v.StatusCode.CodeBits), Is.EqualTo(new[]
            {
                StatusCodes.BadNoData.CodeBits,
                StatusCodes.Good.CodeBits,
                StatusCodes.Good.CodeBits,
                StatusCodes.BadNoData.CodeBits
            }));
            Assert.That(
                values.Skip(1).Take(2).Select(v => v.StatusCode.AggregateBits),
                Is.All.EqualTo(AggregateBits.Calculated | AggregateBits.Partial));
        }

        /// <summary>
        /// The initial history is queued before the item has a subscription, which supplies the user
        /// and the channel of the read. Its intervals wait for the subscription.
        /// </summary>
        [Test]
        public async Task IntervalsCompletedBeforeSubscriptionWaitForSubscriberAsync()
        {
            DataChangeMonitoredItem? item = null;
            var subscribed = new List<bool>();
            using DataChangeMonitoredItem created = item = CreateItem(
                Source(_ =>
                {
                    subscribed.Add(item!.SubscriptionCallback != null);
                    return new([s_start.AddMilliseconds(1200)]);
                }),
                withSubscription: false);
            QueueRawValues(item);
            await Task.Delay(100).ConfigureAwait(false);
            Assert.That(subscribed, Is.Empty);

            item.SubscriptionCallback = new Mock<ISubscription>().Object;
            List<DataValue> values = await PublishAsync(item, 3).ConfigureAwait(false);

            Assert.That(values.Select(Count), Is.EqualTo(new int?[] { 0, 1, 0 }));
            Assert.That(subscribed, Is.Not.Empty.And.All.True);
        }

        /// <summary>
        /// Counts read from a source that was replaced meanwhile are not reported. The intervals are
        /// counted, and the read is authorized, by the new source.
        /// </summary>
        [Test]
        public async Task SourceHandoffDuringReadCountsWithNewSourceAsync()
        {
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<List<DateTimeUtc>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using DataChangeMonitoredItem item = CreateItem(Source(_ =>
            {
                reading.TrySetResult(true);
                return new(release.Task);
            }));
            QueueRawValues(item);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            var binding = (IMonitoredItemGenerationBinding)item;
            Assert.That(binding.TryClearSource(binding.SourceRevision), Is.True);
            Assert.That(binding.TryBindSource(
                binding.SourceRevision,
                Source(_ => new([s_start.AddMilliseconds(2200)])),
                new NodeHandle(new NodeId(1, 1), new BaseDataVariableState(null)),
                out _), Is.True);
            release.SetResult([s_start, s_start.AddMilliseconds(1200)]);
            List<DataValue> values = await PublishAsync(item, 3).ConfigureAwait(false);

            Assert.That(values.Select(Count), Is.EqualTo(new int?[] { 0, 0, 1 }));
            Assert.That(values.Select(v => v.SourceTimestamp), Is.EqualTo(new[]
            {
                s_start, s_start.AddMilliseconds(1000), s_start.AddMilliseconds(2000)
            }));
        }

        /// <summary>
        /// After a handoff to a source without annotations, new intervals follow the ones that
        /// still wait for the read of the previous source.
        /// </summary>
        [Test]
        public async Task HandoffToSourceWithoutAnnotationsKeepsIntervalOrderAsync()
        {
            var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<List<DateTimeUtc>>(TaskCreationOptions.RunContinuationsAsynchronously);
            using DataChangeMonitoredItem item = CreateItem(Source(_ =>
            {
                reading.TrySetResult(true);
                return new(release.Task);
            }));
            QueueRawValues(item);
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            var binding = (IMonitoredItemGenerationBinding)item;
            Assert.That(binding.TryClearSource(binding.SourceRevision), Is.True);
            Assert.That(binding.TryBindSource(
                binding.SourceRevision,
                new Mock<IAsyncNodeManager>().Object,
                new NodeHandle(new NodeId(1, 1), new BaseDataVariableState(null)),
                out _), Is.True);
            item.QueueValue(Raw(4500), ServiceResult.Good);
            release.SetResult([s_start]);
            List<DataValue> values = await PublishAsync(item, 4).ConfigureAwait(false);

            Assert.That(values.Select(Count), Is.EqualTo(new int?[] { 0, 0, 0, 0 }));
            Assert.That(
                values.Select(v => v.SourceTimestamp),
                Is.EqualTo(Enumerable.Range(0, 4).Select(i => s_start.AddMilliseconds(i * 1000))));
        }

        private static IAsyncNodeManager Source(Func<DateTimeUtc, ValueTask<List<DateTimeUtc>>> read)
        {
            var nodeManager = new Mock<IAsyncNodeManager>();
            nodeManager.As<IAnnotationTimestampSource>()
                .Setup(source => source.ReadAnnotationTimestampsAsync(
                    It.IsAny<IMonitoredItem>(),
                    It.IsAny<NodeHandle>(),
                    It.IsAny<DateTimeUtc>(),
                    It.IsAny<DateTimeUtc>(),
                    It.IsAny<bool>(),
                    It.IsAny<bool>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async (
                    IMonitoredItem _,
                    NodeHandle _,
                    DateTimeUtc start,
                    DateTimeUtc end,
                    bool readBefore,
                    bool readAfter,
                    CancellationToken _) =>
                {
                    // like a historian: the range, plus the nearest annotation on either side.
                    List<DateTimeUtc> all = await read(start).ConfigureAwait(false);
                    List<DateTimeUtc> inRange = all.FindAll(time => time >= start && time < end);
                    List<DateTimeUtc> extent = all.FindAll(
                        time => (readBefore || time >= start) && (readAfter || time < end));
                    return extent.Count == 0
                        ? AnnotationTimestamps.None
                        : new AnnotationTimestamps(inRange, extent.Min(), extent.Max());
                });
            return nodeManager.Object;
        }

        private static ServerAggregateFilter CreateFilter(DateTimeUtc start)
        {
            return new ServerAggregateFilter
            {
                AggregateType = ObjectIds.AggregateFunction_AnnotationCount,
                StartTime = start,
                ProcessingInterval = 1000,
                AggregateConfiguration = new AggregateConfiguration(),
                PrimeInitialValue = false
            };
        }

        private DataChangeMonitoredItem CreateItem(
            IAsyncNodeManager nodeManager,
            double samplingInterval = 0,
            uint queueSize = 4,
            bool discardOldest = true,
            DateTimeUtc? start = null,
            bool withSubscription = true)
        {
            ServerAggregateFilter filter = CreateFilter(start ?? s_start);
            var item = new DataChangeMonitoredItem(
                m_server.Object,
                nodeManager,
                new NodeHandle(new NodeId(1, 1), new BaseDataVariableState(null)),
                1,
                2,
                new ReadValueId { NodeId = new NodeId(1, 1), AttributeId = Attributes.Value },
                DiagnosticsMasks.None,
                TimestampsToReturn.Both,
                MonitoringMode.Reporting,
                3,
                filter,
                filter,
                null,
                samplingInterval,
                queueSize,
                discardOldest,
                0);
            if (withSubscription)
            {
                item.SubscriptionCallback = new Mock<ISubscription>().Object;
            }
            return item;
        }

        /// <summary>
        /// Five values that complete the intervals 0, 1 and 2.
        /// </summary>
        private static void QueueRawValues(DataChangeMonitoredItem item)
        {
            foreach (int offset in new[] { 0, 500, 1500, 2500, 3500 })
            {
                item.QueueValue(Raw(offset), ServiceResult.Good);
            }
        }

        private static DataValue Raw(int offset)
        {
            DateTimeUtc time = s_start.AddMilliseconds(offset);
            return new DataValue(new Variant((double)offset), StatusCodes.Good, time, time);
        }

        /// <summary>
        /// Takes the queued values.
        /// </summary>
        private static List<DataValue> Publish(DataChangeMonitoredItem item)
        {
            var notifications = new Queue<MonitoredItemNotification>();
            item.Publish(new OperationContext(item), notifications, new Queue<DiagnosticInfo>(), 100, NullLogger.Instance);
            return [.. notifications.Select(n => n.Value)];
        }

        private static async Task<List<DataValue>> PublishAsync(
            DataChangeMonitoredItem item,
            int count,
            DateTimeUtc? waitFor = null)
        {
            var values = new List<DataValue>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (values.Count < count || (waitFor is { } last && values[^1].SourceTimestamp < last))
            {
                values.AddRange(Publish(item));
                await Task.Delay(10, timeout.Token).ConfigureAwait(false);
            }

            return values;
        }

        private static int? Count(DataValue value)
        {
            return value.WrappedValue.TryGetValue(out int count) ? count : null;
        }
    }
}
