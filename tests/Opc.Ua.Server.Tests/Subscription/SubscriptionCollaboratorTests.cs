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

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests of the collaborators that own a part of the state of a subscription or of the
    /// subscription manager.
    /// </summary>
    [TestFixture]
    [Category("Subscription")]
    [Parallelizable]
    public sealed class SubscriptionCollaboratorTests
    {
        [Test]
        public void TriggeringLinksCountDeletedTargetsAndTriggers()
        {
            var links = new TriggeringLinkTable();
            ITriggeredMonitoredItem[] targets = [Target(10), Target(11), Target(12)];
            foreach (uint trigger in (uint[])[1, 2])
            {
                TriggeringLinkTable.LinkEdit edit = links.Edit(trigger);
                foreach (ITriggeredMonitoredItem target in targets)
                {
                    Assert.That(edit.TryAdd(target), Is.True);
                    Assert.That(edit.TryAdd(target), Is.True, "An existing link is not an error.");
                }
                Assert.That(edit.Complete(), Is.True);
            }
            Assert.That(links.Count, Is.EqualTo(6));

            HashSet<uint>? deletedTargets = null;
            links.RemoveItem(10, ref deletedTargets);
            links.RemoveItem(1, ref deletedTargets);
            Assert.That(deletedTargets, Is.EqualTo(new uint[] { 10 }));
            links.RemoveTargets(deletedTargets);

            Assert.That(links.Count, Is.EqualTo(2));
            Assert.That(links.TryGetTargets(1, out _), Is.False);
            Dictionary<uint, IReadOnlyList<uint>>? stored = links.ToStorable();
            Assert.That(stored, Has.Count.EqualTo(1));
            Assert.That(stored![2], Is.EqualTo(new uint[] { 11, 12 }));
        }

        [Test]
        public void TriggeringLinkEditReportsTheFirstLinkOnly()
        {
            var links = new TriggeringLinkTable();
            TriggeringLinkTable.LinkEdit edit = links.Edit(1);
            Assert.That(edit.Remove(10), Is.False);
            Assert.That(edit.Complete(), Is.False);
            Assert.That(links.IsEmpty, Is.True, "An edit without links leaves no entry.");

            edit = links.Edit(1);
            Assert.That(edit.TryAdd(Target(10)), Is.True);
            Assert.That(edit.Complete(), Is.True);

            edit = links.Edit(1);
            Assert.That(edit.TryAdd(Target(11)), Is.True);
            Assert.That(edit.Complete(), Is.False, "The item had a link before.");

            // all links are replaced in one request: the item had none in between.
            edit = links.Edit(1);
            Assert.That(edit.Remove(10), Is.True);
            Assert.That(edit.Remove(11), Is.True);
            Assert.That(edit.TryAdd(Target(10)), Is.True);
            Assert.That(edit.Complete(), Is.True);
            Assert.That(links.Count, Is.EqualTo(1));

            edit = links.Edit(1);
            Assert.That(edit.Remove(10), Is.True);
            Assert.That(edit.Complete(), Is.False);
            Assert.That(links.IsEmpty, Is.True);
            Assert.That(links.Count, Is.Zero);
        }

        [Test]
        public void PublishingCycleCountsOneLateEpisodeAndExpires()
        {
            var clock = new FakeTimeProvider();
            SubscriptionDiagnosticsRecorder diagnostics = CreateRecorder();
            PublishingCycle cycle = CreateCycle(clock, diagnostics, maxLifetimeCount: 4);

            Assert.That(cycle.TryEndCycle(false, out PublishingState state), Is.False);
            Assert.That(state, Is.EqualTo(PublishingState.Idle), "The timer has not expired.");

            clock.Advance(TimeSpan.FromMilliseconds(1000));
            Assert.That(cycle.TryEndCycle(false, out _), Is.True);
            cycle.WaitingForPublish = true;
            Assert.That(cycle.TryEndCycle(false, out state), Is.False);
            Assert.That(state, Is.EqualTo(PublishingState.WaitingForPublish));

            for (uint lifetime = 2; lifetime < 4; lifetime++)
            {
                // a queued request does not reset the lifetime of a late subscription.
                clock.Advance(TimeSpan.FromMilliseconds(1000));
                Assert.That(cycle.TryEndCycle(publishRequestQueued: true, out _), Is.True);
                Assert.That(cycle.LifetimeCount, Is.EqualTo(lifetime));
            }
            Assert.That(diagnostics.Diagnostics.LatePublishRequestCount, Is.EqualTo(1u));

            clock.Advance(TimeSpan.FromMilliseconds(1000));
            Assert.That(cycle.TryEndCycle(false, out state), Is.False);
            Assert.That(state, Is.EqualTo(PublishingState.Expired));
            Assert.That(diagnostics.Diagnostics.CurrentLifetimeCount, Is.EqualTo(4u));
        }

        [Test]
        public void PublishingCycleResetsItsCountersWhenAMessageIsPublished()
        {
            var clock = new FakeTimeProvider();
            SubscriptionDiagnosticsRecorder diagnostics = CreateRecorder();
            PublishingCycle cycle = CreateCycle(clock, diagnostics, maxLifetimeCount: 10);
            for (int ii = 0; ii < 3; ii++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1000));
                Assert.That(cycle.TryEndCycle(false, out _), Is.True);
            }
            Assert.That(cycle.IsKeepAliveDue, Is.True);
            Assert.That(diagnostics.Diagnostics.CurrentKeepAliveCount, Is.EqualTo(3u));

            cycle.OnMessagePublished(moreNotifications: true);

            Assert.That(cycle.IsKeepAliveDue, Is.False);
            Assert.That(cycle.WaitingForPublish, Is.True);
            Assert.That(cycle.LifetimeCount, Is.Zero);
            Assert.That(diagnostics.Diagnostics.CurrentKeepAliveCount, Is.Zero);
            Assert.That(diagnostics.Diagnostics.CurrentLifetimeCount, Is.Zero);
        }

        [Test]
        public void PublishingCycleKeepsADurableLifetimeOfThreeKeepAlives()
        {
            PublishingCycle cycle = CreateCycle(new FakeTimeProvider(), CreateRecorder(), maxLifetimeCount: 10);

            cycle.SetDurableLifetime(1);
            Assert.That(cycle.MaxLifetimeCount, Is.EqualTo(9u));

            cycle.Modify(1000, 10, uint.MaxValue);
            cycle.SetDurableLifetime(1);
            Assert.That(cycle.MaxLifetimeCount, Is.EqualTo(uint.MaxValue));
        }

        [Test]
        public void PublishingCycleRestartsTheTimerOnlyForANewInterval()
        {
            var clock = new FakeTimeProvider();
            PublishingCycle cycle = CreateCycle(clock, CreateRecorder(), maxLifetimeCount: 10);
            clock.Advance(TimeSpan.FromMilliseconds(900));

            cycle.Modify(1000, 20, 5);
            clock.Advance(TimeSpan.FromMilliseconds(100));
            Assert.That(cycle.TryEndCycle(false, out _), Is.True, "The running interval was kept.");

            clock.Advance(TimeSpan.FromMilliseconds(400));
            cycle.Modify(500, 20, 5);
            Assert.That(cycle.KeepAliveCount, Is.Zero);
            clock.Advance(TimeSpan.FromMilliseconds(499));
            Assert.That(cycle.TryEndCycle(false, out _), Is.False);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.That(cycle.TryEndCycle(false, out _), Is.True);
        }

        /// <summary>
        /// Monitored items record overflows without the subscription lock, while the
        /// subscription records the messages.
        /// </summary>
        [Test]
        public void DiagnosticsRecorderLosesNoConcurrentUpdate()
        {
            SubscriptionDiagnosticsRecorder diagnostics = CreateRecorder();
            Parallel.For(0, 8, _ =>
            {
                for (int ii = 0; ii < 5000; ii++)
                {
                    diagnostics.RecordQueueOverflow();
                    diagnostics.RecordNotifications(2, 1, 3);
                    diagnostics.RecordItemAdded(MonitoringMode.Disabled);
                    diagnostics.RecordItemRemoved(MonitoringMode.Disabled);
                    Assert.That(
                        diagnostics.Read(d => d.NotificationsCount - d.DataChangeNotificationsCount - d.EventNotificationsCount),
                        Is.Zero,
                        "The counters of one message change together.");
                }
            });

            Assert.That(diagnostics.Diagnostics.MonitoringQueueOverflowCount, Is.EqualTo(40000u));
            Assert.That(diagnostics.Diagnostics.NotificationsCount, Is.EqualTo(120000u));
            Assert.That(diagnostics.Diagnostics.MonitoredItemCount, Is.Zero);
            Assert.That(diagnostics.Diagnostics.DisabledMonitoredItemCount, Is.Zero);
        }

        [Test]
        public void MonitoredItemQuotaIsNeverExceededByConcurrentReservations()
        {
            const int limit = 50;
            int added = 0;
            var quota = new MonitoredItemQuota(0, limit, () => Volatile.Read(ref added));
            var subscription = new Mock<ISubscription>();
            subscription.SetupGet(s => s.Id).Returns(1u);

            Parallel.For(0, 16, _ =>
            {
                for (int ii = 0; ii < 20; ii++)
                {
                    var change = new MonitoredItemCountChange();
                    MonitoredItemQuota.Reservation? reservation = quota.Reserve(subscription.Object, 3, change);
                    Assert.That(reservation, Is.Not.Null);
                    for (int item = 0; item < reservation!.Reserved; item++)
                    {
                        // counted by the server first, as the reservation still covers it.
                        Interlocked.Increment(ref added);
                        change.Increment();
                    }
                    quota.Release(reservation);
                }
            });

            Assert.That(added, Is.LessThanOrEqualTo(limit));
            Assert.That(quota.Reserve(subscription.Object, limit, new MonitoredItemCountChange())!.Reserved,
                Is.EqualTo(limit - added));
        }

        [Test]
        public void MonitoredItemQuotaWithoutLimitsReservesNothing()
        {
            var quota = new MonitoredItemQuota(0, 0, () => throw new InvalidOperationException());
            Assert.That(
                quota.Reserve(new Mock<ISubscription>().Object, 5, new MonitoredItemCountChange()),
                Is.Null);
            quota.Release(null);
        }

        /// <summary>
        /// A signal received while the publish timer takes the intake is not lost.
        /// </summary>
        [Test]
        public async Task ItemTableKeepsSignalsThatRaceWithTheTimerAsync()
        {
            const int itemCount = 8;
            const int rounds = 2000;
            var subscriptionLock = new Lock();
            var server = new Mock<IServerInternal>();
            var table = new SubscriptionItemTable(
                new MonitoredItemClaims(server.Object, new Mock<ISubscription>().Object));
            SignallingItem[] items = [.. Enumerable.Range(1, itemCount).Select(id => new SignallingItem((uint)id, table))];
            foreach (SignallingItem item in items)
            {
                table.Add(item.Object);
            }

            Task[] writers = [.. items.Select(item => Task.Run(() =>
            {
                for (int ii = 0; ii < rounds; ii++)
                {
                    item.Queue();
                }
            }))];

            int published = 0;
            var writing = Task.WhenAll(writers);
            while (true)
            {
                bool done = writing.IsCompleted;
                lock (subscriptionLock)
                {
                    table.PromoteReady();
                    for (LinkedListNode<IMonitoredItem>? node = table.FirstToPublish; node != null; node = table.FirstToPublish)
                    {
                        published += items[(int)node.Value.Id - 1].Drain();
                        table.MoveToCheckList(node);
                    }
                }
                if (done)
                {
                    break;
                }
            }
            await writing.ConfigureAwait(false);

            Assert.That(published, Is.EqualTo(itemCount * rounds));
            Assert.That(table.ToCheckCount, Is.EqualTo(itemCount));
        }

        [Test]
        public void ItemTableRemovesExternalItemsOnlyWhileTheyAreNotReplaced()
        {
            var table = new SubscriptionItemTable(
                new MonitoredItemClaims(new Mock<IServerInternal>().Object, new Mock<ISubscription>().Object));
            var first = new Mock<IMonitoredItem>();
            first.SetupGet(i => i.Id).Returns(1u);
            var second = new Mock<IMonitoredItem>();
            second.SetupGet(i => i.Id).Returns(1u);

            table.AddExternal(first.Object);
            table.RemoveExternal(first.Object);
            table.AddExternal(second.Object);
            table.RemoveExternal(first.Object);

            Assert.That(table.TryGet(1, out IMonitoredItem? item), Is.True);
            Assert.That(item, Is.SameAs(second.Object));
            Assert.That(table.ToCheckCount, Is.Zero, "An external item is not published.");
        }

        private static ITriggeredMonitoredItem Target(uint id)
        {
            var item = new Mock<ITriggeredMonitoredItem>();
            item.SetupGet(i => i.Id).Returns(id);
            return item.Object;
        }

        private static SubscriptionDiagnosticsRecorder CreateRecorder()
        {
            return new SubscriptionDiagnosticsRecorder(
                new Mock<IServerInternal>().Object,
                new SubscriptionDiagnosticsDataType());
        }

        private static PublishingCycle CreateCycle(
            TimeProvider clock,
            SubscriptionDiagnosticsRecorder diagnostics,
            uint maxLifetimeCount)
        {
            return new PublishingCycle(
                clock,
                diagnostics,
                publishingInterval: 1000,
                maxLifetimeCount,
                maxKeepAliveCount: 3,
                publishingEnabled: true,
                lifetimeCount: 0,
                keepAliveCount: 0);
        }

        /// <summary>
        /// A monitored item that follows the ready signal protocol.
        /// </summary>
        private sealed class SignallingItem
        {
            public SignallingItem(uint id, SubscriptionItemTable table)
            {
                m_id = id;
                m_table = table;
                var item = new Mock<IMonitoredItem>();
                item.SetupGet(i => i.Id).Returns(id);
                item.SetupGet(i => i.IsReadySignaling).Returns(true);
                item.SetupGet(i => i.MonitoringMode).Returns(MonitoringMode.Reporting);
                item.SetupGet(i => i.IsReadyToPublish).Returns(() => Volatile.Read(ref m_queued) > 0);
                item.SetupGet(i => i.HasPendingNotifications).Returns(() => Volatile.Read(ref m_queued) > 0);
                item.Setup(i => i.TryAcquireReadySignal())
                    .Returns(() => Interlocked.CompareExchange(ref m_signal, 1, 0) == 0);
                item.Setup(i => i.ReleaseReadySignal()).Callback(() => Interlocked.Exchange(ref m_signal, 0));
                Object = item.Object;
            }

            public IMonitoredItem Object { get; }

            public void Queue()
            {
                Interlocked.Increment(ref m_queued);
                if (Interlocked.CompareExchange(ref m_signal, 1, 0) == 0)
                {
                    m_table.OnItemReady(Object, m_id, readyToReport: true);
                }
            }

            public int Drain()
            {
                return Interlocked.Exchange(ref m_queued, 0);
            }

            private readonly uint m_id;
            private readonly SubscriptionItemTable m_table;
            private int m_queued;
            private int m_signal;
        }
    }
}
