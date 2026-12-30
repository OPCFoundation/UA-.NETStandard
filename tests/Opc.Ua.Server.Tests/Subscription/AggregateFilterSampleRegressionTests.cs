// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Tests.NodeManager;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies which samples an aggregate-filtered monitored item passes to its calculator, and
    /// when it publishes an interval whose late bound has not arrived (Part 4 §7.22.4, Part 13 §4.3.2).
    /// </summary>
    [TestFixture]
    [Category("MonitoredItem")]
    public sealed class AggregateFilterSampleRegressionTests
    {
        private static readonly DateTimeUtc s_startTime =
            new(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        /// <summary>
        /// A value with a Bad StatusCode is reported by the node managers with that code as the
        /// error. It is raw data of the aggregate (Part 13 §3.1.7) and reaches the calculator with
        /// its SourceTimestamp instead of being published as it is.
        /// </summary>
        [Test]
        public async Task BadSampleIsPassedToTheCalculatorAsync()
        {
            var queued = new List<DataValue>();
            var calculator = new Mock<IAggregateCalculator>();
            calculator.Setup(value => value.QueueRawValue(It.IsAny<DataValue>()))
                .Callback<DataValue>(queued.Add)
                .Returns(true);
            calculator.Setup(value => value.HasEndTimePassed(It.IsAny<DateTimeUtc>())).Returns(false);
            DataValue none = default;
            calculator.Setup(value => value.TryGetProcessedValue(It.IsAny<bool>(), out none)).Returns(false);

            using var fixture = await Fixture.CreateAsync(calculator.Object, s_startTime, 1000).ConfigureAwait(false);
            DateTimeUtc sourceTimestamp = s_startTime.AddMilliseconds(500);
            fixture.Item.QueueValue(
                new DataValue(Variant.Null, StatusCodes.BadSensorFailure, sourceTimestamp, sourceTimestamp),
                new ServiceResult(StatusCodes.BadSensorFailure));

            Assert.That(queued, Has.Count.EqualTo(1), "The Bad sample did not reach the calculator.");
            Assert.That(queued[0].StatusCode, Is.EqualTo(StatusCodes.BadSensorFailure));
            Assert.That(queued[0].SourceTimestamp, Is.EqualTo(sourceTimestamp));
            Assert.That(fixture.Publish(), Is.Empty, "The Bad sample was published raw.");
        }

        /// <summary>
        /// A sampling error (here BadNodeIdUnknown, which carries no SourceTimestamp) is not raw
        /// data: it bypasses the calculator and is reported to the client.
        /// </summary>
        [Test]
        public async Task SamplingErrorIsReportedAsync()
        {
            var calculator = new Mock<IAggregateCalculator>();
            calculator.Setup(value => value.QueueRawValue(It.IsAny<DataValue>())).Returns(true);
            calculator.Setup(value => value.HasEndTimePassed(It.IsAny<DateTimeUtc>())).Returns(false);
            DataValue none = default;
            calculator.Setup(value => value.TryGetProcessedValue(It.IsAny<bool>(), out none)).Returns(false);

            using var fixture = await Fixture.CreateAsync(calculator.Object, s_startTime, 1000).ConfigureAwait(false);
            fixture.Item.QueueValue(
                DataValue.FromStatusCode(StatusCodes.BadNodeIdUnknown, DateTimeUtc.Now),
                new ServiceResult(StatusCodes.BadNodeIdUnknown));

            calculator.Verify(value => value.QueueRawValue(It.IsAny<DataValue>()), Times.Never);
            List<DataValue> published = fixture.Publish();
            Assert.That(published, Has.Count.EqualTo(1));
            Assert.That(published[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        /// <summary>
        /// The same code and SourceTimestamp are raw data when they are the StatusCode of a value the
        /// source delivered, and a sampling error when the source reported a failed read.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task TimestampedReadIsASampleUnlessTheReadFailedAsync(bool failed)
        {
            var calculator = new Mock<IAggregateCalculator>();
            calculator.Setup(value => value.QueueRawValue(It.IsAny<DataValue>())).Returns(true);
            calculator.Setup(value => value.HasEndTimePassed(It.IsAny<DateTimeUtc>())).Returns(false);
            DataValue none = default;
            calculator.Setup(value => value.TryGetProcessedValue(It.IsAny<bool>(), out none)).Returns(false);

            DateTimeUtc sourceTimestamp = s_startTime.AddMilliseconds(500);
            var shared = new ServiceResult(StatusCodes.BadUnexpectedError);
            ValueReadResult source = failed
                ? new ValueReadResult(Variant.Null) { Result = shared, SourceTimestamp = sourceTimestamp }
                : new ValueReadResult(new Variant(1.0), StatusCodes.BadUnexpectedError, sourceTimestamp);
            var variable = new BaseDataVariableState(null);
            (ServiceResult error, DataValue read) = variable.CompleteValueRead(
                new SystemContext(telemetry: null!), default, source, new DataValue());
            Assert.That(read.SourceTimestamp, Is.EqualTo(sourceTimestamp));
            Assert.That(shared.IsFailedRead, Is.False, "The result of the source was changed.");

            using var fixture = await Fixture.CreateAsync(calculator.Object, s_startTime, 1000).ConfigureAwait(false);
            fixture.Item.QueueValue(read, error);

            calculator.Verify(
                value => value.QueueRawValue(It.IsAny<DataValue>()),
                failed ? Times.Never() : Times.Once());
            List<DataValue> published = fixture.Publish();
            Assert.That(published, Has.Count.EqualTo(failed ? 1 : 0));
            if (failed)
            {
                Assert.That(published[0].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            }
        }

        /// <summary>
        /// End to end with the standard PercentBad calculator: Good at 0 ms, Bad at 500 ms and the
        /// late bound at 1000 ms make the first interval 50 % Bad. Before the fix the Bad sample was
        /// published raw and the interval was 0 % Bad.
        /// </summary>
        [Test]
        public async Task BadSampleCountsForPercentBadAsync()
        {
            using Fixture fixture = await Fixture.CreateStandardAsync(
                ObjectIds.AggregateFunction_PercentBad, s_startTime, 1000).ConfigureAwait(false);
            fixture.QueueGood(1.0, s_startTime);
            DateTimeUtc bad = s_startTime.AddMilliseconds(500);
            fixture.Item.QueueValue(
                new DataValue(Variant.Null, StatusCodes.BadSensorFailure, bad, bad),
                new ServiceResult(StatusCodes.BadSensorFailure));
            fixture.QueueGood(2.0, s_startTime.AddMilliseconds(1000));

            List<DataValue> published = fixture.Publish();
            Assert.That(published, Is.Not.Empty);
            Assert.That(published.Any(value => value.StatusCode == StatusCodes.BadSensorFailure), Is.False,
                "The Bad sample was published raw.");
            DataValue first = published[0];
            Assert.That(first.SourceTimestamp, Is.EqualTo(s_startTime));
            Assert.That(first.WrappedValue.TryGetValue(out double percentBad), Is.True);
            Assert.That(percentBad, Is.EqualTo(50.0).Within(1e-9));
        }

        /// <summary>
        /// An interval whose late bound has not arrived is not published as partial before one
        /// processing interval has passed since its end, so a late bound that follows within that
        /// time completes it (Part 13 §4.3.2).
        /// </summary>
        [Test]
        public async Task PartialIntervalWaitsOneProcessingIntervalAsync()
        {
            const double interval = 60_000;
            var now = new DateTimeUtc(DateTime.UtcNow);

            // the first interval ended 30 s ago: within the wait.
            DateTimeUtc recentStart = now.AddMilliseconds(-1.5 * interval);
            using (Fixture fixture = await Fixture.CreateStandardAsync(
                ObjectIds.AggregateFunction_TimeAverage, recentStart, interval).ConfigureAwait(false))
            {
                fixture.QueueGood(1.0, recentStart);

                Assert.That(fixture.Item.IsReadyToPublish, Is.False,
                    "The interval is published before its late bound could arrive.");
                Assert.That(fixture.Publish(), Is.Empty);

                // the late bound arrives: the interval is complete and published without Partial.
                fixture.QueueGood(3.0, recentStart.AddMilliseconds(interval + 1000));
                List<DataValue> published = fixture.Publish();
                Assert.That(published, Has.Count.EqualTo(1));
                Assert.That(published[0].SourceTimestamp, Is.EqualTo(recentStart));
                Assert.That(published[0].StatusCode.AggregateBits & AggregateBits.Partial, Is.EqualTo(AggregateBits.Raw));
            }

            // the first interval ended 90 s ago: past the wait, it is published as partial.
            DateTimeUtc oldStart = now.AddMilliseconds(-2.5 * interval);
            using (Fixture fixture = await Fixture.CreateStandardAsync(
                ObjectIds.AggregateFunction_TimeAverage, oldStart, interval).ConfigureAwait(false))
            {
                fixture.QueueGood(1.0, oldStart.AddMilliseconds(1000));

                Assert.That(fixture.Item.IsReadyToPublish, Is.True);
                List<DataValue> published = fixture.Publish();
                Assert.That(published, Is.Not.Empty);
                Assert.That(published[0].SourceTimestamp, Is.EqualTo(oldStart));
            }
        }

        /// <summary>
        /// A Read operation level error (Part 4 Table 49) is a sampling error even when the read
        /// path stamped a SourceTimestamp on it (a failed read, an index range that no longer
        /// matches the value): it bypasses the calculator and is reported to the client.
        /// </summary>
        [TestCase(0x80370000u, TestName = "SamplingErrorWithSourceTimestampIsReported(BadIndexRangeNoData)")]
        [TestCase(0x801F0000u, TestName = "SamplingErrorWithSourceTimestampIsReported(BadUserAccessDenied)")]
        [TestCase(0x80390000u, TestName = "SamplingErrorWithSourceTimestampIsReported(BadDataEncodingUnsupported)")]
        public async Task SamplingErrorWithSourceTimestampIsReportedAsync(uint code)
        {
            var calculator = new Mock<IAggregateCalculator>();
            calculator.Setup(value => value.QueueRawValue(It.IsAny<DataValue>())).Returns(true);
            calculator.Setup(value => value.HasEndTimePassed(It.IsAny<DateTimeUtc>())).Returns(false);
            DataValue none = default;
            calculator.Setup(value => value.TryGetProcessedValue(It.IsAny<bool>(), out none)).Returns(false);

            using var fixture = await Fixture.CreateAsync(calculator.Object, s_startTime, 1000).ConfigureAwait(false);
            var status = new StatusCode(code);
            DateTimeUtc sourceTimestamp = s_startTime.AddMilliseconds(500);
            fixture.Item.QueueValue(
                new DataValue(Variant.Null, status, sourceTimestamp, sourceTimestamp),
                new ServiceResult(status));

            calculator.Verify(value => value.QueueRawValue(It.IsAny<DataValue>()), Times.Never);
            List<DataValue> published = fixture.Publish();
            Assert.That(published, Has.Count.EqualTo(1));
            Assert.That(published[0].StatusCode.CodeBits, Is.EqualTo(status.CodeBits));
        }

        /// <summary>
        /// A Bad sample that is both the newest archived value and a live sample buffered during
        /// historical priming reaches the calculator once, like a Good sample.
        /// </summary>
        [Test]
        public async Task BadSampleInHistoryAndLiveIsQueuedOnceAsync()
        {
            var queued = new List<DataValue>();
            var calculator = new Mock<IAggregateCalculator>();
            calculator.Setup(value => value.QueueRawValue(It.IsAny<DataValue>()))
                .Callback<DataValue>(queued.Add)
                .Returns(true);
            calculator.Setup(value => value.HasEndTimePassed(It.IsAny<DateTimeUtc>())).Returns(false);
            DataValue none = default;
            calculator.Setup(value => value.TryGetProcessedValue(It.IsAny<bool>(), out none)).Returns(false);

            using Fixture fixture = await Fixture.CreateAsync(
                calculator.Object, s_startTime, 1000, prime: true).ConfigureAwait(false);
            DateTimeUtc sourceTimestamp = s_startTime.AddMilliseconds(500);
            var bad = new DataValue(Variant.Null, StatusCodes.BadSensorFailure, sourceTimestamp, sourceTimestamp);

            // live, during priming: the node manager reports the Bad StatusCode as the error.
            fixture.Item.QueueValue(bad, new ServiceResult(StatusCodes.BadSensorFailure));
            // archived: the history read succeeded and the value has a Bad StatusCode.
            fixture.Item.QueueInitialValue(bad, ServiceResult.Good, ignoreFilters: false);
            Assert.That(ServiceResult.IsGood(fixture.Item.CompleteInitialValue()), Is.True);

            Assert.That(queued, Has.Count.EqualTo(1), "The Bad sample was counted twice.");
            Assert.That(queued[0].StatusCode, Is.EqualTo(StatusCodes.BadSensorFailure));
        }

        /// <summary>
        /// A processing interval longer than the time since year 1 saturates the partial cutoff
        /// instead of throwing.
        /// </summary>
        [Test]
        public async Task LargeProcessingIntervalDoesNotUnderflowAsync()
        {
            var now = new DateTimeUtc(DateTime.UtcNow);
            using Fixture fixture = await Fixture.CreateStandardAsync(
                ObjectIds.AggregateFunction_TimeAverage, now, 1e14).ConfigureAwait(false);
            fixture.QueueGood(1.0, now);

            Assert.That(() => fixture.Item.IsReadyToPublish, Throws.Nothing);
            Assert.That(fixture.Item.IsReadyToPublish, Is.False);
            Assert.That(() => fixture.Publish(), Throws.Nothing);
        }

        private sealed class Fixture : IDisposable
        {
            private Fixture(
                Mock<IServerInternal> server,
                MonitoredItemQueueFactory queues,
                AggregateManager aggregates)
            {
                m_queues = queues;
                m_aggregates = aggregates;
                server.SetupGet(value => value.AggregateManager).Returns(aggregates);
                server.SetupGet(value => value.ServerNodeManager).Returns(new Mock<IServerNodeManager>().Object);
                server.SetupGet(value => value.Capabilities).Returns(new Mock<IServerCapabilitiesRegistry>().Object);
                m_server = server;
            }

            public DataChangeMonitoredItem Item { get; private set; } = null!;

            public static Task<Fixture> CreateAsync(
                IAggregateCalculator calculator,
                DateTimeUtc startTime,
                double interval,
                bool prime = false)
            {
                return CreateCoreAsync(
                    new NodeId("SampleAggregate", 1),
                    (id, start, end, processingInterval, stepped, configuration, telemetry) => calculator,
                    startTime,
                    interval,
                    prime);
            }

            public static Task<Fixture> CreateStandardAsync(NodeId aggregateId, DateTimeUtc startTime, double interval)
            {
                return CreateCoreAsync(aggregateId, Aggregators.CreateStandardCalculator, startTime, interval);
            }

            private static async Task<Fixture> CreateCoreAsync(
                NodeId aggregateId,
                AggregatorFactory factory,
                DateTimeUtc startTime,
                double interval,
                bool prime = false)
            {
                Mock<IServerInternal> server = DeterministicServerMock.Create(out MonitoredItemQueueFactory queues);
                var aggregates = new AggregateManager(server.Object);
                var fixture = new Fixture(server, queues, aggregates);
                await aggregates.RegisterFactoryAsync(aggregateId, "Aggregate", factory).ConfigureAwait(false);
                var filter = new ServerAggregateFilter
                {
                    AggregateType = aggregateId,
                    StartTime = startTime,
                    ProcessingInterval = interval,
                    AggregateConfiguration = new AggregateConfiguration
                    {
                        UseServerCapabilitiesDefaults = false,
                        TreatUncertainAsBad = true,
                        PercentDataBad = 100,
                        PercentDataGood = 100
                    },
                    PrimeInitialValue = prime
                };
                fixture.Item = new DataChangeMonitoredItem(
                    server.Object,
                    new Mock<IAsyncNodeManager>().Object,
                    null!,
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
                    10,
                    true,
                    0);
                return fixture;
            }

            public void QueueGood(double value, DateTimeUtc sourceTimestamp)
            {
                Item.QueueValue(
                    new DataValue(new Variant(value), StatusCodes.Good, sourceTimestamp, sourceTimestamp),
                    ServiceResult.Good);
            }

            public List<DataValue> Publish()
            {
                var notifications = new Queue<MonitoredItemNotification>();
                var diagnostics = new Queue<DiagnosticInfo>();
                Item.Publish(new OperationContext(Item), notifications, diagnostics, 10, NullLogger.Instance);
                return [.. notifications.Select(notification => notification.Value)];
            }

            public void Dispose()
            {
                Item?.Dispose();
                m_aggregates.Dispose();
                m_queues.Dispose();
                GC.KeepAlive(m_server);
            }

            private readonly Mock<IServerInternal> m_server;
            private readonly MonitoredItemQueueFactory m_queues;
            private readonly AggregateManager m_aggregates;
        }
    }
}
