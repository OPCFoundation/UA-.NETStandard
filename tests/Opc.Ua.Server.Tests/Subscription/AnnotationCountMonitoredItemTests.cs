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

            // queue size 4: the 5 newest intervals (15 to 19) were kept for the second read.
            Assert.That(ranges, Is.EqualTo(new[] { s_start, s_start.AddMilliseconds(15000) }));
            Assert.That(values[^1].SourceTimestamp, Is.EqualTo(s_start.AddMilliseconds(19000)));
            Assert.That(values.Exists(v => v.StatusCode.Overflow), Is.True);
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
                    It.IsAny<CancellationToken>()))
                .Returns((IMonitoredItem _, NodeHandle _, DateTimeUtc start, DateTimeUtc _, CancellationToken _) =>
                    read(start));
            return nodeManager.Object;
        }

        private DataChangeMonitoredItem CreateItem(IAsyncNodeManager nodeManager)
        {
            var filter = new ServerAggregateFilter
            {
                AggregateType = ObjectIds.AggregateFunction_AnnotationCount,
                StartTime = s_start,
                ProcessingInterval = 1000,
                AggregateConfiguration = new AggregateConfiguration(),
                PrimeInitialValue = false
            };
            return new DataChangeMonitoredItem(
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
                0,
                4,
                true,
                0);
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
