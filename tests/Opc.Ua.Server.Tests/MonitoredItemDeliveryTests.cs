// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
        private static readonly uint[] s_visibleMasks = [1u, 0u];
        private static readonly double[] s_recovered = [29.0, 11.0];
        private static readonly double[] s_enabled = [3.0];
        private static readonly double[] s_repeated = [5.0];
        private static readonly double[] s_withinOldRange = [15.0];

        /// <summary>
        /// A value the filter skips does not replace a change of the same sampling interval.
        /// </summary>
        [Test]
        public void FilterAppliesBeforeTheSamplingInterval()
        {
            using var source = new Source(samplingInterval: 1000, filter: Deadband(DeadbandType.Absolute));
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
        /// The deadband refers to the values the subscriber saw, not to one that turns out to be
        /// denied after the next ones were reported.
        /// </summary>
        [Test]
        public void DeadbandStartsAnewAfterADeniedValue()
        {
            using var source = new Source(filter: Deadband(DeadbandType.Absolute));
            source.Report(0.0);
            source.Publish();
            source.DuringNextCheck(
                () =>
                {
                    // both within the deadband of the denied value, but not of each other.
                    source.Report(29.0);
                    source.Report(11.0);
                },
                StatusCodes.BadUserAccessDenied);

            source.Report(20.0);

            List<DataValue> values = source.Publish();
            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(values.Skip(1).Select(Number), Is.EqualTo(s_recovered));
        }

        /// <summary>
        /// The filter also starts anew when the item drops what an earlier identity was to see.
        /// </summary>
        [Test]
        public void UnchangedValueIsNewsForAnotherIdentity()
        {
            using var source = new Source();
            source.Report(5.0);
            source.Publish();
            source.DuringNextCheck(source.Item.ClearQueuedNotifications);

            source.Report(5.0);

            Assert.That(source.Publish().Select(Number), Is.EqualTo(s_repeated));
        }

        /// <summary>
        /// A check that does not complete has no effect on an item that was disabled meanwhile. The
        /// values reported after it was enabled again do not wait for it.
        /// </summary>
        [Test]
        public async Task EnabledItemDoesNotWaitForTheCheckOfBeforeAsync()
        {
            using var source = new Source();
            var stalled = new TaskCompletionSource<DeliveryAccess>(TaskCreationOptions.RunContinuationsAsynchronously);
            source.HoldNextCheck(stalled.Task);
            source.Report(1.0);
            source.Report(2.0);
            Assert.That(source.Item.IsCheckingDelivery, Is.True);

            source.Item.SetMonitoringMode(MonitoringMode.Disabled);
            source.Item.SetMonitoringMode(MonitoringMode.Reporting);
            await CancelledAsync(source.LastCheck).ConfigureAwait(false);
            source.Report(3.0);

            Assert.That(source.Item.IsCheckingDelivery, Is.False);
            stalled.SetResult(new DeliveryAccess(StatusCodes.Good));
            await Task.Delay(50).ConfigureAwait(false);
            Assert.That(source.Publish().Select(Number), Is.EqualTo(s_enabled));
        }

        /// <summary>
        /// The check of an item that is deleted ends, so it does not keep the item.
        /// </summary>
        [Test]
        public async Task DisposedItemCancelsTheCheckAsync()
        {
            using var source = new Source();
            var stalled = new TaskCompletionSource<DeliveryAccess>(TaskCreationOptions.RunContinuationsAsynchronously);
            source.HoldNextCheck(stalled.Task);
            source.Report(1.0);

            source.Item.Dispose();

            await CancelledAsync(source.LastCheck).ConfigureAwait(false);
            Assert.That(source.Item.IsCheckingDelivery, Is.False);
            stalled.SetCanceled();
        }

        /// <summary>
        /// The EURange changes together with the filter: not before the source modifies the item, and
        /// not at all when it does not.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void PreparedRangeAppliesWithTheFilterOnly(bool modified)
        {
            using var source = new Source(
                filter: Deadband(DeadbandType.Percent), range: new Range { Low = 0, High = 100 });
            source.Report(0.0);
            source.Publish();
            var range = new Range { Low = 0, High = 1000 };

            source.Item.PrepareRange(range);
            if (modified)
            {
                DataChangeFilter filter = Deadband(DeadbandType.Percent);
                Assert.That(
                    source.Item.ModifyAttributes(
                        DiagnosticsMasks.None, TimestampsToReturn.Both, 3, filter, filter, null, 0, 10, true),
                    Is.Null);
            }
            source.Item.ReleaseRange(range);

            source.Report(15.0);
            Assert.That(source.Publish().Select(Number), Is.EqualTo(modified ? [] : s_withinOldRange));
        }

        /// <summary>
        /// Changes the subscriber cannot see take no room from those it can.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void ChangesTheSubscriberCannotSeeDisplaceNoVisibleOne(bool discardOldest)
        {
            using var source = new Source(queueSize: 2, discardOldest, attributeId: Attributes.UserWriteMask)
            {
                WritableAttributes = 1
            };
            source.DuringNextCheck(() =>
            {
                for (uint hidden = 1; hidden <= 10; hidden++)
                {
                    source.Report(Variant.From(hidden << 1));
                }
            });

            source.Report(Variant.From(1u));

            List<DataValue> values = source.Publish();
            Assert.That(
                values.Select(value => value.WrappedValue.TryGetValue(out uint mask) ? mask : uint.MaxValue),
                Is.EqualTo(s_visibleMasks));
            Assert.That(values.Exists(value => value.StatusCode.Overflow), Is.False);
        }

        /// <summary>
        /// The filter compares what the subscriber sees.
        /// </summary>
        [Test]
        public void ChangeTheSubscriberCannotSeeIsNotReported()
        {
            using var source = new Source(attributeId: Attributes.UserWriteMask) { WritableAttributes = 1 };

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

        private static DataChangeFilter Deadband(DeadbandType type)
        {
            return new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)type,
                DeadbandValue = 10
            };
        }

        private static async Task CancelledAsync(CancellationToken check)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration registration = check.Register(() => cancelled.TrySetResult(true));
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false);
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
                MonitoringFilter? filter = null,
                Range? range = null,
                uint attributeId = Attributes.Value)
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
                    new ReadValueId { NodeId = new NodeId("V", 1), AttributeId = attributeId },
                    DiagnosticsMasks.None,
                    TimestampsToReturn.Both,
                    MonitoringMode.Reporting,
                    3,
                    filter,
                    filter,
                    range,
                    samplingInterval,
                    queueSize,
                    discardOldest,
                    sourceSamplingInterval: 0,
                    timeProvider: m_time);
                Item.CheckDeliveries(null, kMaxQueueSize, (_, check) =>
                {
                    LastCheck = check;
                    if (m_held is { } held)
                    {
                        m_held = null;
                        return new ValueTask<DeliveryAccess>(held);
                    }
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

            /// <summary>Cancels the last check that started.</summary>
            public CancellationToken LastCheck { get; private set; }

            /// <summary>Lets the next check have the result of a task.</summary>
            public void HoldNextCheck(Task<DeliveryAccess> result)
            {
                m_held = result;
            }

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

            private Task<DeliveryAccess>? m_held;
            private readonly FakeTimeProvider m_time = new();
            private readonly Queue<(Action Action, StatusCode Result)> m_checks = new();
            private readonly ITelemetryContext m_telemetry;
            private readonly MonitoredItemQueueFactory m_queueFactory;
        }
    }
}
