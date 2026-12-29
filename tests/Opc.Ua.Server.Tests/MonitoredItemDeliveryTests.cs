// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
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
        private static readonly double[] s_next = [4.0];
        private static readonly string[] s_deniedThenNewest = ["denied", "3+"];
        private static readonly string[] s_newestOnly = ["4"];
        private static readonly double[] s_changes = [2.0, 3.0, 4.0];
        private static readonly double[] s_newest = [997.0, 998.0, 999.0, 1000.0];
        private static readonly bool[] s_oldestReportsTheLoss = [true, false, false, false];
        private static readonly StatusCode[] s_denied = [StatusCodes.BadUserAccessDenied];
        private static readonly StatusCode[] s_notReadable = [StatusCodes.BadNotReadable];
        private static readonly StatusCode[] s_deniedThenGood = [StatusCodes.BadUserAccessDenied, StatusCodes.Good];
        private static readonly StatusCode[] s_deniedTwice = [StatusCodes.BadUserAccessDenied, StatusCodes.BadNotReadable];
        private static readonly uint[] s_visibleMask = [1u];
        private static readonly uint[] s_visibleMasks = [1u, 0u];
        private static readonly uint[] s_currentMask = [0u];
        private static readonly double[] s_recovered = [29.0, 11.0];
        private static readonly double[] s_enabled = [3.0];
        private static readonly double[] s_repeated = [5.0];
        private static readonly double[] s_samples = [2.0, 3.0];
        private static readonly double[] s_lastSample = [3.0];
        private static readonly double[] s_continuedSamples = [2.5, 3.0];
        private static readonly uint[] s_revealedMasks = [1u, 2u];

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
        /// Values that wait for the check are sampled with the interval that applied when the source
        /// reported them, also when the client changes it meanwhile.
        /// </summary>
        [TestCase(0, false)]
        [TestCase(1000, true)]
        [TestCase(5000, true)]
        public void ChangedSamplingIntervalAppliesFromThenOn(double samplingInterval, bool replaces)
        {
            using var source = new Source(samplingInterval: 1000);
            source.Report(1.0);
            source.Publish();
            source.DuringNextCheck(() =>
            {
                source.Modify(samplingInterval);
                source.Advance(200);
                source.Report(3.0);
            });

            source.Report(2.0);

            Assert.That(source.Item.SamplingInterval, Is.EqualTo(samplingInterval));
            source.Advance((int)samplingInterval);
            Assert.That(source.Publish().Select(Number), Is.EqualTo(replaces ? s_lastSample : s_samples));
        }

        /// <summary>
        /// The sampling goes on after the values that waited as if they had been queued at once.
        /// </summary>
        [Test]
        public void SamplingContinuesAfterTheValuesThatWaited()
        {
            using var source = new Source(samplingInterval: 1000);
            source.Report(1.0);
            source.Publish();
            source.DuringNextCheck(() => source.Advance(900));
            source.Report(2.0);

            // 950 ms after the last sample, then 50 ms more.
            source.Advance(50);
            source.Report(2.5);
            source.Advance(50);
            source.Report(3.0);

            Assert.That(source.Publish().Select(Number), Is.EqualTo(s_continuedSamples));
        }

        /// <summary>
        /// The first check of an item does not know yet what the subscriber may see. However often
        /// the source changes the rest meanwhile, the client gets what the subscriber reads, and
        /// nothing counts as lost.
        /// </summary>
        [TestCase(true, true)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public void HiddenChangesDuringTheFirstCheckLoseNothing(bool readsFirst, bool discardOldest)
        {
            using var source = new Source(queueSize: 2, discardOldest, attributeId: Attributes.UserWriteMask)
            {
                WritableAttributes = 1,
                ReadsFirst = readsFirst
            };
            source.DuringNextCheck(() =>
            {
                for (uint hidden = 1; hidden <= 2 * kMaxQueueSize; hidden++)
                {
                    source.Report(Variant.From(hidden << 1));
                }
            });

            source.Report(Variant.From(1u));

            List<DataValue> values = source.Publish();
            Assert.That(values.Select(Mask), Is.EqualTo(readsFirst ? s_visibleMasks : s_currentMask));
            Assert.That(values.Exists(value => value.StatusCode.Overflow), Is.False);
        }

        /// <summary>
        /// However often the source changes what the subscriber cannot see, the changes it can see
        /// remain.
        /// </summary>
        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(true, false)]
        public void AnyNumberOfInvisibleChangesDisplacesNoVisibleOne(bool distinct, bool discardOldest)
        {
            using var source = new Source(queueSize: 2, discardOldest, attributeId: Attributes.UserWriteMask)
            {
                WritableAttributes = 1,
                ReadsFirst = true
            };
            source.Report(Variant.From(0u));
            source.Publish();
            source.DuringNextCheck(ChangeHiddenBits);
            source.DuringNextCheck(ChangeHiddenBits);

            source.Report(Variant.From(1u));

            List<DataValue> values = source.Publish();
            Assert.That(values.Select(Mask), Is.EqualTo(s_visibleMasks));
            Assert.That(values.Exists(value => value.StatusCode.Overflow), Is.False);

            void ChangeHiddenBits()
            {
                for (uint ii = 1; ii <= 2 * kMaxQueueSize; ii++)
                {
                    source.Report(Variant.From(distinct ? ii << 1 : 2u));
                }
            }
        }

        /// <summary>
        /// A subscriber that gets more permissions sees the bits that were hidden when the source
        /// reported them.
        /// </summary>
        [Test]
        public void PermissionsThatChangeDuringTheCheckApplyToTheValuesThatWait()
        {
            using var source = new Source(attributeId: Attributes.UserWriteMask)
            {
                WritableAttributes = 1,
                ReadsFirst = true
            };
            source.Report(Variant.From(0u));
            source.Publish();
            source.DuringNextCheck(() =>
            {
                source.WritableAttributes = 3;
                source.Report(Variant.From(3u));
                source.Report(Variant.From(2u));
            });

            source.Report(Variant.From(1u));

            Assert.That(source.Publish().Select(Mask), Is.EqualTo(s_revealedMasks));
        }

        /// <summary>
        /// The values a subscriber may not see are reported with the status of the check only, which
        /// tells nothing about how many there were.
        /// </summary>
        [Test]
        public void DeniedValuesReportNoLoss()
        {
            using var source = new Source(queueSize: 4);
            source.DuringNextCheck(
                () =>
                {
                    for (int ii = 1; ii <= 100; ii++)
                    {
                        source.Report(ii);
                    }
                },
                StatusCodes.BadUserAccessDenied);
            source.DuringNextCheck(() => { }, StatusCodes.BadNotReadable);

            source.Report(0.0);

            List<DataValue> values = source.Publish();
            Assert.That(values.Select(value => value.StatusCode), Is.EqualTo(s_deniedTwice));
            Assert.That(values.Exists(value => value.StatusCode.Overflow), Is.False);
        }

        /// <summary>
        /// The status that tells the client that it has no access to a new item is no sample, so
        /// the first value it may see neither replaces it nor waits for the sampling interval.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [TestCase(null)]
        public void InitialDenialDoesNotDelayTheFirstValue(bool? isInitialValue)
        {
            using var source = new Source(samplingInterval: 1000);
            source.DuringNextCheck(() => { }, StatusCodes.BadUserAccessDenied);
            if (isInitialValue is { } initialValue)
            {
                source.Report(1.0, initialValue);
            }
            else
            {
                source.Item.ReportDeniedAccess();
            }
            source.Advance(100);
            source.Report(2.0);

            Assert.That(source.Publish().Select(value => value.StatusCode), Is.EqualTo(s_deniedThenGood));
        }

        /// <summary>
        /// The values that wait for a check that denies the access are sampled as if they were the
        /// first ones. The sampling and the filter go on from what the client then gets.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void ValuesThatWaitForADenialAreDelivered(bool isFirst)
        {
            using var source = new Source(samplingInterval: 1000);
            if (!isFirst)
            {
                source.Report(0.0);
                source.Publish();
            }
            source.DuringNextCheck(
                () =>
                {
                    source.Advance(100);
                    source.Report(2.0);
                    source.Advance(1000);
                    source.Report(3.0);
                },
                StatusCodes.BadUserAccessDenied);

            source.Report(1.0);
            source.Advance(500);
            source.Report(3.5);
            source.Report(3.0);
            source.Advance(500);
            source.Report(3.0);
            source.Report(4.0);

            List<DataValue> values = source.Publish();
            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(values.Skip(1).Select(Number), Is.EqualTo(s_changes));
        }

        /// <summary>
        /// A change of the identity during a check restarts the reports it covers. Those that wait
        /// still follow them.
        /// </summary>
        [Test]
        public void ValuesThatWaitFollowTheRestartedOnes()
        {
            using var source = new Source();
            source.Report(5.0);
            source.Publish();
            source.DuringNextCheck(() =>
            {
                source.Report(5.0);
                source.Item.ClearQueuedNotifications();
            });

            source.Report(5.0);

            Assert.That(source.Publish().Select(Number), Is.EqualTo(s_repeated));
        }

        /// <summary>
        /// A subscriber without access gets its status once, also when the source or the item asks
        /// to report every value: how often the source reports is not for it to see.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void DenialIsReportedOnceWhateverTheSourceReports(bool alwaysReportUpdates)
        {
            using var source = new Source(queueSize: 2);
            source.Item.AlwaysReportUpdates = alwaysReportUpdates;
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.DuringNextCheck(ReportSome, StatusCodes.BadUserAccessDenied);
            ReportSome();

            List<DataValue> values = source.Publish();
            Assert.That(values.Select(value => value.StatusCode), Is.EqualTo(s_denied));

            ReportSome();
            Assert.That(source.Publish(), Is.Empty);

            source.Denial = StatusCodes.BadNotReadable;
            ReportSome();
            Assert.That(source.Publish().Select(value => value.StatusCode), Is.EqualTo(s_notReadable));

            void ReportSome()
            {
                for (int ii = 0; ii < 10; ii++)
                {
                    source.Item.QueueValue(new DataValue(Variant.From((double)ii)), null, !alwaysReportUpdates);
                }
            }
        }

        /// <summary>
        /// The status that tells that an item has no first value reaches the client, also when more
        /// values wait for the check than the queue holds.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void StatusInPlaceOfTheFirstValueIsNotDisplaced(bool discardOldest)
        {
            using var source = new Source(queueSize: 2, discardOldest);
            source.DuringNextCheck(() =>
            {
                source.Item.QueueInitialValue(default, StatusCodes.BadNoCommunication, false);
                for (int ii = 1; ii <= 10; ii++)
                {
                    source.Report(ii);
                }
            });

            source.Report(0.0);

            List<DataValue> values = source.Publish();
            Assert.That(values, Has.Count.EqualTo(2));
            Assert.That(
                values.Select(value => value.StatusCode.SetOverflow(false)),
                Has.Member((StatusCode)StatusCodes.BadNoCommunication));
            Assert.That(values.Exists(value => value.StatusCode.Overflow), Is.True);
        }

        /// <summary>
        /// A status in place of a value that found no room in the queue, because the entry before it
        /// is never discarded, follows as soon as there is some, also when the source reports nothing
        /// more, and then once.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void DenialThatFoundNoRoomFollows(bool discardOldest)
        {
            using var source = new Source(queueSize: 2, discardOldest);
            source.FillWithAStatus(discardOldest);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(1.0);
            source.Report(2.0);

            List<StatusCode> published = source.Publish().ConvertAll(value => value.StatusCode.SetOverflow(false));
            Assert.That(published, Has.Count.EqualTo(3));
            Assert.That(published, Has.One.EqualTo((StatusCode)StatusCodes.BadNoCommunication));
            Assert.That(published[^1], Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            Assert.That(source.Publish(), Is.Empty);
            source.Report(3.0);
            source.Report(4.0);
            Assert.That(source.Publish(), Is.Empty);
        }

        /// <summary>
        /// The same when a Publish takes less than the queue holds: the item stays ready.
        /// </summary>
        [Test]
        public void DenialThatFoundNoRoomFollowsInTheNextPublish()
        {
            using var source = new Source(queueSize: 2, discardOldest: false);
            source.Report(0.0);
            source.Item.QueueInitialValue(default, StatusCodes.BadNoCommunication, false);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(1.0);

            StatusCode[] expected = [StatusCodes.Good, StatusCodes.BadNoCommunication, StatusCodes.BadUserAccessDenied];
            foreach (StatusCode status in expected)
            {
                Assert.That(source.Item.IsReadyToPublish, Is.True);
                List<DataValue> values = source.Publish(maxNotifications: 1);
                Assert.That(values.ConvertAll(value => value.StatusCode.SetOverflow(false)), Is.EqualTo([status]));
            }
            Assert.That(source.Item.IsReadyToPublish, Is.False);
        }

        /// <summary>
        /// A status that is never discarded also hides a later one of the same kind while the queue
        /// has room. The denial is queued behind it at once.
        /// </summary>
        [Test]
        public void DenialFollowsAPendingStatusWithoutAnotherReport()
        {
            using var source = new Source(queueSize: 5);
            source.Item.QueueInitialValue(default, StatusCodes.BadNoCommunication, false);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(1.0, initialValue: true);

            StatusCode[] expected = [StatusCodes.BadNoCommunication, StatusCodes.BadUserAccessDenied];
            Assert.That(
                source.Publish().ConvertAll(value => value.StatusCode.SetOverflow(false)),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// A subscriber who regained the access before there was room for the status gets both the
        /// status and the newest value after it.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void ValueAfterADenialWithoutRoomFollowsIt(bool discardOldest)
        {
            using var source = new Source(queueSize: 2, discardOldest);
            source.FillWithAStatus(discardOldest);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(1.0);
            source.Denial = StatusCodes.Good;
            source.Report(2.0);
            source.Report(3.0);

            List<string> published = source.Publish().ConvertAll(Text);
            Assert.That(published, Has.Count.EqualTo(4));
            // the queue held only one value more, so the client learns that one is missing.
            Assert.That(published.GetRange(2, 2), Is.EqualTo(s_deniedThenNewest));
            Assert.That(source.Publish(), Is.Empty);

            source.Report(4.0);
            Assert.That(source.Publish().Select(Number), Is.EqualTo(s_next));
        }

        /// <summary>
        /// A full queue that discards the newest value does not replace the status of a denied access
        /// with the first value after it. The values after that one are the newest ones.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void ValueAfterADenialDoesNotReplaceIt(bool isFull, bool isRepeated)
        {
            using var source = new Source(queueSize: 2, discardOldest: false);
            source.Report(0.0);
            if (isFull)
            {
                source.Report(0.5);
            }
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(1.0);
            source.Denial = StatusCodes.Good;
            source.Report(2.0);
            if (isRepeated)
            {
                source.Report(3.0);
            }

            string[] expected = ["0", isFull ? "denied+" : "denied", isRepeated ? "3+" : "2"];
            Assert.That(source.Item.IsReadyToPublish, Is.True);
            Assert.That(source.Publish().ConvertAll(Text), Is.EqualTo(expected));
            Assert.That(source.Item.IsReadyToPublish, Is.False);

            source.Report(4.0);
            Assert.That(source.Publish().Select(Number), Is.EqualTo(s_next));
        }

        /// <summary>
        /// The queue takes the first value after a denial when it has room. The next one, which waited
        /// for the same check, replaces that one like any other value.
        /// </summary>
        [Test]
        public void ValuesAfterTheFirstOneFollowTheDiscardPolicy()
        {
            using var source = new Source(queueSize: 2, discardOldest: false);
            source.DuringNextCheck(
                () =>
                {
                    source.Report(2.0);
                    source.Report(3.0);
                },
                StatusCodes.BadUserAccessDenied);

            source.Report(1.0);

            Assert.That(source.Publish().ConvertAll(Text), Is.EqualTo(s_deniedThenNewest));
        }

        /// <summary>
        /// A queue of size one holds the newest notification only, whatever the discard policy is
        /// (OPC 10000-4 5.13.1.5), so the value of a subscriber who regained the access replaces the
        /// status before it.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void QueueOfSizeOneHoldsTheNewestNotification(bool discardOldest)
        {
            using var source = new Source(queueSize: 1, discardOldest);
            source.Report(1.0);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(2.0);
            Assert.That(source.Publish().Select(value => value.StatusCode), Is.EqualTo(s_denied));

            source.Denial = StatusCodes.Good;
            source.Report(3.0);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(3.5);
            source.Denial = StatusCodes.Good;
            source.Report(4.0);
            Assert.That(source.Publish().ConvertAll(Text), Is.EqualTo(s_newestOnly));
            Assert.That(source.Publish(), Is.Empty);
        }

        /// <summary>
        /// The item needs the session that creates it until it is part of its subscription, which can
        /// outlive the session.
        /// </summary>
        [Test]
        public void SessionThatCreatesTheItemIsReleasedWithTheSubscription()
        {
            using var source = new Source();
            WeakReference session = CheckForANewSession(source.Item);
            Collect();
            Assert.That(session.IsAlive, Is.True);

            source.Item.SubscriptionCallback = new Mock<ISubscription>().Object;
            Collect();
            Assert.That(session.IsAlive, Is.False);

            // not inlined, so that nothing here keeps the session.
            [MethodImpl(MethodImplOptions.NoInlining)]
            static WeakReference CheckForANewSession(DataChangeMonitoredItem item)
            {
                ISession session = new Mock<ISession>().Object;
                item.CheckDeliveries(
                    session, kMaxQueueSize, (_, _) => new ValueTask<DeliveryAccess>(new DeliveryAccess(StatusCodes.Good)));
                return new WeakReference(session);
            }

            static void Collect()
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
        }

        /// <summary>
        /// The item copies a value the source can still change, and no more than once.
        /// </summary>
        [Test]
        public void ReportedValueIsCopiedOnce()
        {
            using var source = new Source();
            // the first value warms up what the second one uses.
            source.Item.QueueValue(new DataValue(Variant.From(new double[4])), null);
            source.Publish();
            double[] numbers = new double[100_000];
            var value = new DataValue(Variant.From(numbers));

#if NET
            long before = GC.GetAllocatedBytesForCurrentThread();
            source.Item.QueueValue(value, null);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(allocated, Is.InRange(numbers.Length * sizeof(double), numbers.Length * sizeof(double) * 3 / 2));
#else
            source.Item.QueueValue(value, null);
#endif

            numbers[0] = 1.0;
            DataValue published = source.Publish().Single();
            Assert.That(published.WrappedValue.TryGetValue(out ArrayOf<double> copy), Is.True);
            Assert.That(copy.Count, Is.EqualTo(numbers.Length));
            Assert.That(copy[0], Is.Zero);
        }

        /// <summary>
        /// The first value after the denial follows also when only the status found room.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public void FirstValueAfterADenialThatFoundNoRoomFollows(bool discardOldest)
        {
            using var source = new Source(queueSize: 2, discardOldest);
            source.Item.QueueInitialValue(default, StatusCodes.BadNoCommunication, false);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(1.0);
            source.Denial = StatusCodes.Good;
            source.Report(4.0);

            List<DataValue> published = source.Publish();
            Assert.That(published, Has.Count.EqualTo(3));
            Assert.That(published[1].StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
            Assert.That(Number(published[2]), Is.EqualTo(4.0));
            Assert.That(source.Publish(), Is.Empty);
        }

        /// <summary>
        /// A value that still waits when the access is denied again is not for the subscriber any
        /// more. The status says that one is missing.
        /// </summary>
        [Test]
        public void ValueThatFoundNoRoomIsDroppedByTheNextDenial()
        {
            using var source = new Source(queueSize: 2);
            source.FillWithAStatus(discardOldest: true);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(1.0);
            source.Denial = StatusCodes.Good;
            source.Report(2.0);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(3.0);

            List<string> published = source.Publish().ConvertAll(Text);
            Assert.That(published, Has.Count.EqualTo(3));
            Assert.That(published[2], Is.EqualTo("denied+"));
            Assert.That(source.Publish(), Is.Empty);
        }

        /// <summary>
        /// Nothing that waits for room survives that the client disables the item.
        /// </summary>
        [Test]
        public void DenialThatFoundNoRoomIsDroppedWithTheQueue()
        {
            using var source = new Source(queueSize: 2);
            source.FillWithAStatus(discardOldest: true);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(1.0);

            source.Item.SetMonitoringMode(MonitoringMode.Disabled);
            source.Item.SetMonitoringMode(MonitoringMode.Reporting);

            Assert.That(source.Publish(), Is.Empty);
            source.Report(2.0);
            Assert.That(source.Publish().Select(value => value.StatusCode), Is.EqualTo(s_denied));
        }

        /// <summary>
        /// The first value of a subscriber who regained the access does not wait for the sampling
        /// interval of the status before it. The values after it do.
        /// </summary>
        [Test]
        public void FirstValueAfterADenialIsPublishedAtOnce()
        {
            using var source = new Source(samplingInterval: 5000);
            source.Denial = StatusCodes.BadUserAccessDenied;
            source.Report(1.0);
            Assert.That(source.Publish().Select(value => value.StatusCode), Is.EqualTo(s_denied));

            source.Denial = StatusCodes.Good;
            source.Report(2.0);
            Assert.That(source.Item.IsReadyToPublish, Is.True);
            source.Publish();

            source.Report(3.0);
            Assert.That(source.Item.IsReadyToPublish, Is.False);
            source.Advance(5000);
            Assert.That(source.Item.IsReadyToPublish, Is.True);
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
        /// The source cannot modify the item itself, because the host did not validate the
        /// parameters. The queue never exceeds the limit of the host.
        /// </summary>
        [Test]
        public void ModificationKeepsTheLimitsOfTheHost()
        {
            DataChangeFilter filter = Deadband(DeadbandType.Absolute);
            using var source = new Source(filter: filter);

            ServiceResult? refused = source.Item.ModifyAttributes(
                DiagnosticsMasks.None, TimestampsToReturn.Both, 3, null, null, null, 500, 5, true);
            Assert.That(refused?.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotSupported));
            Assert.That(source.Item.DataChangeFilter, Is.SameAs(filter));
            Assert.That(source.Item.QueueSize, Is.EqualTo(10));
            Assert.That(source.Item.SamplingInterval, Is.Zero);

            source.Modify(0, uint.MaxValue);
            Assert.That(source.Item.QueueSize, Is.EqualTo(kMaxQueueSize));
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

        /// <summary>
        /// The number of a value, or what its status tells, followed by a + if values are missing.
        /// </summary>
        private static string Text(DataValue value)
        {
            string text = value.StatusCode.SetOverflow(false) == StatusCodes.BadUserAccessDenied
                ? "denied"
                : value.WrappedValue.ToString();
            return value.StatusCode.Overflow ? text + "+" : text;
        }

        private static double Number(DataValue value)
        {
            Assert.That(value.WrappedValue.TryGetValue(out double number), Is.True, value.StatusCode.ToString());
            return number;
        }

        private static uint Mask(DataValue value)
        {
            Assert.That(value.WrappedValue.TryGetValue(out uint mask), Is.True, value.StatusCode.ToString());
            return mask;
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
                    DataValue before = Read();
                    if (m_held is { } held)
                    {
                        m_held = null;
                        return new ValueTask<DeliveryAccess>(held);
                    }
                    StatusCode status = Denial;
                    if (m_checks.Count > 0)
                    {
                        (Action action, status) = m_checks.Dequeue();
                        action();
                    }
                    return new ValueTask<DeliveryAccess>(new DeliveryAccess(status, ReadsFirst ? before : Read()));
                });

                DataValue Read()
                {
                    return attributeId == Attributes.UserWriteMask && m_reported.TryGetValue(out uint mask)
                        ? new DataValue(Variant.From(mask & WritableAttributes))
                        : default;
                }
            }

            public DataChangeMonitoredItem Item { get; }

            /// <summary>The bits of the UserWriteMask the subscriber sees.</summary>
            public uint WritableAttributes { get; set; } = uint.MaxValue;

            /// <summary>
            /// Whether a check reads the UserWriteMask before the action of the test runs, not after it.
            /// </summary>
            public bool ReadsFirst { get; set; }

            /// <summary>The result of the checks without an action.</summary>
            public StatusCode Denial { get; set; }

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
                m_reported = value;
                Item.QueueValue(new DataValue(value), null);
            }

            /// <summary>
            /// Fills a queue for two values with a value and a status that is never discarded, so there
            /// is no room for another one.
            /// </summary>
            public void FillWithAStatus(bool discardOldest)
            {
                if (!discardOldest)
                {
                    Report(0.0);
                }
                Item.QueueInitialValue(default, StatusCodes.BadNoCommunication, false);
                if (discardOldest)
                {
                    Report(0.0);
                }
            }

            /// <summary>Applies a modification of the client without a filter.</summary>
            public void Modify(double samplingInterval, uint queueSize = 10)
            {
                Assert.That(
                    Item.ModifyValidatedAttributes(
                        DiagnosticsMasks.None,
                        TimestampsToReturn.Both,
                        3,
                        null,
                        null,
                        null,
                        samplingInterval,
                        queueSize,
                        true),
                    Is.Null);
            }

            public void Advance(int milliseconds)
            {
                m_time.Advance(TimeSpan.FromMilliseconds(milliseconds));
            }

            /// <summary>Publishes once the next sample is due.</summary>
            public List<DataValue> Publish(uint maxNotifications = 1000)
            {
                Advance(1000);
                var notifications = new Queue<MonitoredItemNotification>();
                using var context = new OperationContext(Item);
                Item.Publish(
                    context,
                    notifications,
                    new Queue<DiagnosticInfo>(),
                    maxNotifications,
                    m_telemetry.CreateLogger<MonitoredItemDeliveryTests>());
                return [.. notifications.Select(notification => notification.Value)];
            }

            public void Dispose()
            {
                Item.Dispose();
                m_queueFactory.Dispose();
            }

            private Task<DeliveryAccess>? m_held;
            private Variant m_reported;
            private readonly FakeTimeProvider m_time = new();
            private readonly Queue<(Action Action, StatusCode Result)> m_checks = new();
            private readonly ITelemetryContext m_telemetry;
            private readonly MonitoredItemQueueFactory m_queueFactory;
        }
    }
}
