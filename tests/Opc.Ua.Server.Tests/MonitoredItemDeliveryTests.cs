// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The values that a source outside the server reports while the access of the subscriber is
    /// being checked are filtered, sampled and discarded as if the item had queued them at once.
    /// </summary>
    [TestFixture]
    [Category("MonitoredItem")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class MonitoredItemDeliveryTests
    {
        private const uint kMaxQueueSize = 50;

        private static readonly double[] s_change = [12.0];
        private static readonly double[] s_changes = [2.0, 3.0, 4.0];
        private static readonly double[] s_newest = [997.0, 998.0, 999.0, 1000.0];
        private static readonly bool[] s_oldestReportsTheLoss = [true, false, false, false];
        private static readonly StatusCode[] s_denied = [StatusCodes.BadUserAccessDenied];
        private static readonly StatusCode[] s_deniedThenGood = [StatusCodes.BadUserAccessDenied, StatusCodes.Good];
        private static readonly uint[] s_visibleMask = [1u];

        /// <summary>
        /// A value the filter skips does not replace a change of the same sampling interval.
        /// </summary>
        [Test]
        public void FilterAppliesBeforeTheSamplingInterval()
        {
            using var source = new Source(samplingInterval: 1000, filter: new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)DeadbandType.Absolute,
                DeadbandValue = 10
            });
            source.Report(0.0);
            source.Publish();
            source.DuringNextCheck(() =>
            {
                source.Report(12.0);
                source.Report(5.0);
            });

            source.Report(5.0);

            Assert.That(source.Publish().Select(Number), Is.EqualTo(s_change));
        }

        /// <summary>
        /// Values the filter skips take no room from the changes.
        /// </summary>
        [Test]
        public void ValuesTheFilterSkipsDisplaceNoChange()
        {
            using var source = new Source(queueSize: 3);
            source.Report(1.0);
            source.Publish();
            source.DuringNextCheck(() =>
            {
                source.Report(3.0);
                for (int ii = 0; ii < 100; ii++)
                {
                    source.Report(4.0);
                }
            });

            source.Report(2.0);

            List<DataValue> values = source.Publish();
            Assert.That(values.Select(Number), Is.EqualTo(s_changes));
            Assert.That(values.Exists(value => value.StatusCode.Overflow), Is.False);
        }

        /// <summary>
        /// A source that reports more than the queue holds during every check does not displace
        /// the values the check covers.
        /// </summary>
        [TestCase(1u, true)]
        [TestCase(2u, true)]
        [TestCase(20u, true)]
        [TestCase(2u, false)]
        public void SourceThatIsFasterThanTheChecksIsDelivered(uint queueSize, bool discardOldest)
        {
            using var source = new Source(queueSize, discardOldest);
            var delivered = new List<int>();
            double next = 0;
            void Overrun()
            {
                delivered.Add(source.Publish().Count);
                for (int ii = 0; ii < 100; ii++)
                {
                    source.Report(++next);
                }
                if (delivered.Count < 10)
                {
                    source.DuringNextCheck(Overrun);
                }
            }
            source.DuringNextCheck(Overrun);

            source.Report(next);

            // nothing before the first check, then the values of every check.
            Assert.That(delivered[0], Is.Zero);
            Assert.That(delivered.Skip(1), Is.All.Positive);
            Assert.That(Number(source.Publish()[^1]), Is.EqualTo(next));
        }

        /// <summary>
        /// The values that initialize an item follow its queue size like any other.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void WaitingValuesAreBoundedByTheQueueSize(bool initialValues)
        {
            using var source = new Source(queueSize: 4);
            source.DuringNextCheck(() =>
            {
                for (int ii = 1; ii <= 1000; ii++)
                {
                    source.Report(ii, initialValues);
                }
            });

            source.Report(0.0);

            List<DataValue> values = source.Publish();
            Assert.That(values.Select(Number), Is.EqualTo(s_newest));
            Assert.That(values.Select(value => value.StatusCode.Overflow), Is.EqualTo(s_oldestReportsTheLoss));
        }

        /// <summary>
        /// A value the filter skips is news when the subscriber did not see the one before it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ValueThatFollowsADeniedOneIsReported(bool staysDenied)
        {
            using var source = new Source();
            source.DuringNextCheck(() => source.Report(1.0), StatusCodes.BadUserAccessDenied);
            if (staysDenied)
            {
                source.DuringNextCheck(() => { }, StatusCodes.BadUserAccessDenied);
            }

            source.Report(1.0);

            Assert.That(
                source.Publish().Select(value => value.StatusCode),
                Is.EqualTo(staysDenied ? s_denied : s_deniedThenGood));
        }

        /// <summary>
        /// The filter compares what the subscriber sees.
        /// </summary>
        [Test]
        public void ChangeTheSubscriberCannotSeeIsNotReported()
        {
            using var source = new Source { WritableAttributes = 1 };

            source.Report(Variant.From(3u));
            source.Report(Variant.From(7u));

            Assert.That(
                source.Publish().Select(value => value.WrappedValue.TryGetValue(out uint mask) ? mask : 0),
                Is.EqualTo(s_visibleMask));
        }

        /// <summary>
        /// The source cannot modify the item beyond the limits of the host.
        /// </summary>
        [Test]
        public void ModificationKeepsTheLimitsOfTheHost()
        {
            using var source = new Source();
            var filter = new DataChangeFilter { Trigger = DataChangeTrigger.StatusValue };

            Assert.That(Modify(filter, filter), Is.EqualTo(StatusCodes.Good));
            Assert.That(source.Item.QueueSize, Is.EqualTo(kMaxQueueSize));
            Assert.That(source.Item.DataChangeFilter, Is.SameAs(filter));
            Assert.That(Modify(filter, null), Is.EqualTo(StatusCodes.BadMonitoredItemFilterUnsupported));
            Assert.That(
                Modify(new AggregateFilter(), new ServerAggregateFilter()),
                Is.EqualTo(StatusCodes.BadMonitoredItemFilterUnsupported));

            StatusCode Modify(MonitoringFilter? requested, MonitoringFilter? used)
            {
                return source.Item.ModifyAttributes(
                    DiagnosticsMasks.None, TimestampsToReturn.Both, 3, requested, used, null, 0, uint.MaxValue, true)?
                    .StatusCode ?? StatusCodes.Good;
            }
        }

        private static double Number(DataValue value)
        {
            Assert.That(value.WrappedValue.TryGetValue(out double number), Is.True, value.StatusCode.ToString());
            return number;
        }

        /// <summary>
        /// A source with one item. The checks complete at once, after the actions of the test ran.
        /// </summary>
        private sealed class Source : IDisposable
        {
            public Source(
                uint queueSize = 10,
                bool discardOldest = true,
                double samplingInterval = 0,
                MonitoringFilter? filter = null)
            {
                m_telemetry = NUnitTelemetryContext.Create();
                m_queueFactory = new MonitoredItemQueueFactory(m_telemetry);
                var server = new Mock<IServerInternal>();
                server.Setup(s => s.Telemetry).Returns(m_telemetry);
                server.Setup(s => s.NamespaceUris).Returns(new NamespaceTable());
                server.Setup(s => s.TypeTree).Returns(new TypeTable(new NamespaceTable()));
                server.Setup(s => s.MonitoredItemQueueFactory).Returns(m_queueFactory);
                Item = new DataChangeMonitoredItem(
                    server.Object,
                    new Mock<IAsyncNodeManager>().Object,
                    null!,
                    1,
                    2,
                    new ReadValueId { NodeId = new NodeId("V", 1), AttributeId = Attributes.Value },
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
                    sourceSamplingInterval: 0,
                    timeProvider: m_time);
                Item.CheckDeliveries(null, kMaxQueueSize, _ =>
                {
                    StatusCode status = StatusCodes.Good;
                    if (m_checks.Count > 0)
                    {
                        (Action action, status) = m_checks.Dequeue();
                        action();
                    }
                    return new ValueTask<DeliveryAccess>(new DeliveryAccess(status, WritableAttributes));
                });
            }

            public DataChangeMonitoredItem Item { get; }

            public uint WritableAttributes { get; set; } = uint.MaxValue;

            /// <summary>Runs an action while a check is under way, which then has the given result.</summary>
            public void DuringNextCheck(Action action, StatusCode result = default)
            {
                m_checks.Enqueue((action, result));
            }

            public void Report(double value, bool initialValue = false)
            {
                if (initialValue)
                {
                    Item.QueueInitialValue(new DataValue(Variant.From(value)), null, false);
                    return;
                }
                Report(Variant.From(value));
            }

            public void Report(Variant value)
            {
                Item.QueueValue(new DataValue(value), null);
            }

            /// <summary>Publishes once the next sample is due.</summary>
            public List<DataValue> Publish()
            {
                m_time.Advance(TimeSpan.FromSeconds(1));
                var notifications = new Queue<MonitoredItemNotification>();
                using var context = new OperationContext(Item);
                Item.Publish(
                    context,
                    notifications,
                    new Queue<DiagnosticInfo>(),
                    1000,
                    m_telemetry.CreateLogger<MonitoredItemDeliveryTests>());
                return [.. notifications.Select(notification => notification.Value)];
            }

            public void Dispose()
            {
                Item.Dispose();
                m_queueFactory.Dispose();
            }

            private readonly FakeTimeProvider m_time = new();
            private readonly Queue<(Action Action, StatusCode Result)> m_checks = new();
            private readonly ITelemetryContext m_telemetry;
            private readonly MonitoredItemQueueFactory m_queueFactory;
        }
    }
}
