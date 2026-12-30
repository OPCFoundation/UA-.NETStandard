// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.PubSub.DataSets;
using Opc.Ua.PubSub.Encoding;
using Opc.Ua.PubSub.Encoding.Uadp;
using Opc.Ua.PubSub.Groups;
using Opc.Ua.PubSub.Redundancy;
using Opc.Ua.PubSub.Scheduling;
using Opc.Ua.Redundancy;
using Opc.Ua.Tests;

namespace Opc.Ua.PubSub.Tests.Redundancy
{
    /// <summary>
    /// Covers the Part 14 §9.1.6 activation coordinator failover wiring used
    /// by redundant PubSub publishers and subscribers.
    /// </summary>
    [TestFixture]
    [Category("PubSub")]
    [Category("Redundancy")]
    [TestSpec("9.1.6", Summary = "PubSub HA activation coordinator failover")]
    public class PubSubActivationFailoverTests
    {
        private const string WriterComponentId = "pubsub:writergroup:conn:wg";
        private const string ReaderComponentId = "pubsub:readergroup:conn:rg";

        [Test]
        [TestSpec("9.1.6")]
        public async Task LeaseActivationCoordinator_ElectsSingleActiveAndFailsOverOnStopAsync()
        {
            var clock = new FakeTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var store = new InMemoryPubSubLeaseStore(clock);
            var ttl = TimeSpan.FromSeconds(9);
            var interval = TimeSpan.FromSeconds(1);
            var firstEvents = Channel.CreateUnbounded<PubSubRoleChangedEventArgs>();
            var secondEvents = Channel.CreateUnbounded<PubSubRoleChangedEventArgs>();

            await using var first = new LeaseActivationCoordinator(
                store,
                NUnitTelemetryContext.Create(),
                ownerId: "publisher-a",
                leaseDuration: ttl,
                renewInterval: interval,
                retryInterval: interval,
                timeProvider: clock);
            await using var second = new LeaseActivationCoordinator(
                store,
                NUnitTelemetryContext.Create(),
                ownerId: "publisher-b",
                leaseDuration: ttl,
                renewInterval: interval,
                retryInterval: interval,
                timeProvider: clock);
            first.RoleChanged += (_, e) => firstEvents.Writer.TryWrite(e);
            second.RoleChanged += (_, e) => secondEvents.Writer.TryWrite(e);

            await first.StartAsync().ConfigureAwait(false);
            await second.StartAsync().ConfigureAwait(false);
            _ = await first.GetRoleAsync(WriterComponentId).ConfigureAwait(false);
            _ = await second.GetRoleAsync(WriterComponentId).ConfigureAwait(false);

            await WaitForRolesAsync(
                clock,
                first,
                second,
                activeCount: 1).ConfigureAwait(false);

            PubSubComponentRole firstRole = await first.GetRoleAsync(WriterComponentId).ConfigureAwait(false);
            LeaseActivationCoordinator active = firstRole == PubSubComponentRole.Active ? first : second;
            LeaseActivationCoordinator standby = ReferenceEquals(active, first) ? second : first;
            ChannelReader<PubSubRoleChangedEventArgs> standbyEvents = ReferenceEquals(standby, first)
                ? firstEvents.Reader
                : secondEvents.Reader;

            await active.StopAsync().ConfigureAwait(false);
            clock.Advance(interval);

            await WaitForRoleAsync(
                clock,
                standby,
                PubSubComponentRole.Active).ConfigureAwait(false);

            // The coordinator reports the role before it raises RoleChanged, so
            // the event can still be on its way here. The standby was never
            // active before, so its first event is the takeover.
            PubSubRoleChangedEventArgs takeover = await ReadAsync(standbyEvents).ConfigureAwait(false);
            Assert.That(takeover.ComponentId, Is.EqualTo(WriterComponentId));
            Assert.That(takeover.Role, Is.EqualTo(PubSubComponentRole.Active));
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task SharedStoreLeaseActivationCoordinatorElectsSingleActiveAndFailsOverAsync()
        {
            var clock = new FakeTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            using var sharedBackend = new InMemorySharedKeyValueStore();
            var store = new SharedStorePubSubLeaseStore(sharedBackend, clock);
            var ttl = TimeSpan.FromSeconds(9);
            var interval = TimeSpan.FromSeconds(1);

            await using var first = new LeaseActivationCoordinator(
                store,
                NUnitTelemetryContext.Create(),
                ownerId: "publisher-a",
                leaseDuration: ttl,
                renewInterval: interval,
                retryInterval: interval,
                timeProvider: clock);
            await using var second = new LeaseActivationCoordinator(
                store,
                NUnitTelemetryContext.Create(),
                ownerId: "publisher-b",
                leaseDuration: ttl,
                renewInterval: interval,
                retryInterval: interval,
                timeProvider: clock);

            await first.StartAsync().ConfigureAwait(false);
            await second.StartAsync().ConfigureAwait(false);
            _ = await first.GetRoleAsync(WriterComponentId).ConfigureAwait(false);
            _ = await second.GetRoleAsync(WriterComponentId).ConfigureAwait(false);

            await WaitForRolesAsync(
                clock,
                first,
                second,
                activeCount: 1).ConfigureAwait(false);

            PubSubComponentRole firstRole = await first.GetRoleAsync(WriterComponentId).ConfigureAwait(false);
            PubSubComponentRole secondRole = await second.GetRoleAsync(WriterComponentId).ConfigureAwait(false);
            LeaseActivationCoordinator active = firstRole == PubSubComponentRole.Active ? first : second;
            LeaseActivationCoordinator standby = ReferenceEquals(active, first) ? second : first;

            Assert.That(
                new[] { firstRole, secondRole },
                Has.Exactly(1).EqualTo(PubSubComponentRole.Active));

            await active.DisposeAsync().ConfigureAwait(false);
            clock.Advance(ttl + interval);
            await Task.Delay(25).ConfigureAwait(false);

            await WaitForRoleAsync(
                clock,
                standby,
                PubSubComponentRole.Active).ConfigureAwait(false);
        }

        [Test]
        public async Task RenewalFailurePausesPublishingBeforeTakeoverAsync()
        {
            var clock = new LeaseLoopClock();
            var store = new InMemoryPubSubLeaseStore(clock);
            var faultyStore = new Mock<IPubSubLeaseStore>(MockBehavior.Strict);
            faultyStore
                .Setup(x => x.TryAcquireAsync(WriterComponentId, "publisher-a", s_leaseDuration,
                    It.IsAny<CancellationToken>()))
                .Returns((string key, string owner, TimeSpan duration, CancellationToken ct) =>
                    store.TryAcquireAsync(key, owner, duration, ct));
            faultyStore
                .Setup(x => x.TryRenewAsync(It.IsAny<PubSubLease>(), s_leaseDuration, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TimeoutException("Store unavailable."));
            faultyStore
                .Setup(x => x.ReleaseAsync(It.IsAny<PubSubLease>(), CancellationToken.None))
                .Returns((PubSubLease lease, CancellationToken ct) => store.ReleaseAsync(lease, ct));
            await using var coordinator = new LeaseActivationCoordinator(
                faultyStore.Object,
                NUnitTelemetryContext.Create(),
                ownerId: "publisher-a",
                leaseDuration: s_leaseDuration,
                renewInterval: s_testInterval,
                retryInterval: s_leaseDuration,
                timeProvider: clock);

            var messages = new List<PubSubNetworkMessage>();
            coordinator.RoleChanged += (_, e) =>
            {
                if (e.Role == PubSubComponentRole.Standby)
                {
                    throw new InvalidOperationException("Role listener failed.");
                }
            };
            WriterGroup writer = CreateWriterGroup(coordinator, messages, clock);
            await writer.EnableAsync().ConfigureAwait(false);
            ChannelReader<PubSubComponentRole> roles = ObserveRoles(coordinator);

            await StartWriterLeaseAsync(coordinator).ConfigureAwait(false);
            Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Active));
            await writer.PublishOnceAsync().ConfigureAwait(false);
            Assert.That(messages, Has.Count.EqualTo(1));

            Assert.That(await clock.GetScheduledDelayAsync().ConfigureAwait(false), Is.EqualTo(s_testInterval));
            clock.Advance(s_testInterval);
            Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Standby));
            Assert.That(await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false),
                Is.EqualTo(PubSubComponentRole.Standby));
            await writer.PublishOnceAsync().ConfigureAwait(false);
            Assert.That(writer.State.State, Is.EqualTo(PubSubState.Paused));
            Assert.That(messages, Has.Count.EqualTo(1));
            Assert.That(await store.TryAcquireAsync(WriterComponentId, "publisher-b", s_leaseDuration)
                .ConfigureAwait(false), Is.Null);

            _ = await clock.GetScheduledDelayAsync().ConfigureAwait(false);
            Assert.That(await clock.GetScheduledDelayAsync().ConfigureAwait(false), Is.EqualTo(s_leaseDuration));
            clock.Advance(s_leaseDuration - s_testInterval);
            PubSubLease? peer = await store.TryAcquireAsync(WriterComponentId, "publisher-b", s_leaseDuration)
                .ConfigureAwait(false);
            Assert.That(peer, Is.Not.Null);
            await writer.PublishOnceAsync().ConfigureAwait(false);
            Assert.That(messages, Has.Count.EqualTo(1));

            await store.ReleaseAsync(peer.GetValueOrDefault()).ConfigureAwait(false);
            clock.Advance(s_testInterval);
            Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Active));
            await writer.PublishOnceAsync().ConfigureAwait(false);
            Assert.That(messages, Has.Count.EqualTo(2));
            faultyStore.Verify(x => x.TryRenewAsync(It.IsAny<PubSubLease>(), s_leaseDuration,
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task AcquireFailuresStayStandbyAndRetryAtConfiguredIntervalAsync()
        {
            var clock = new LeaseLoopClock();
            var store = new Mock<IPubSubLeaseStore>(MockBehavior.Strict);
            var attempts = Channel.CreateUnbounded<DateTimeOffset>();
            int calls = 0;
            store
                .Setup(x => x.TryAcquireAsync(WriterComponentId, "publisher-a", s_leaseDuration,
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    DateTimeOffset now = clock.GetUtcNow();
                    _ = attempts.Writer.TryWrite(now);
                    return ++calls switch
                    {
                        1 => throw new TimeoutException("Store unavailable."),
                        2 => throw new OperationCanceledException("Store canceled its own request."),
                        _ => new ValueTask<PubSubLease?>(
                            new PubSubLease(WriterComponentId, "publisher-a", 1, now + s_leaseDuration))
                    };
                });
            store.Setup(x => x.ReleaseAsync(It.IsAny<PubSubLease>(), CancellationToken.None))
                .Returns(default(ValueTask));
            await using LeaseActivationCoordinator coordinator = CreateLeaseCoordinator(store.Object, clock);
            ChannelReader<PubSubComponentRole> roles = ObserveRoles(coordinator);

            DateTimeOffset start = clock.GetUtcNow();
            await StartWriterLeaseAsync(coordinator).ConfigureAwait(false);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.That(await ReadAsync(attempts.Reader).ConfigureAwait(false),
                    Is.EqualTo(start.AddTicks(attempt * s_testInterval.Ticks)));
                Assert.That(await clock.GetScheduledDelayAsync().ConfigureAwait(false), Is.EqualTo(s_testInterval));
                Assert.That(await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false),
                    Is.EqualTo(PubSubComponentRole.Standby));
                Assert.That(roles.TryRead(out _), Is.False);
                clock.Advance(s_testInterval);
            }

            Assert.That(await ReadAsync(attempts.Reader).ConfigureAwait(false),
                Is.EqualTo(start.AddTicks(2 * s_testInterval.Ticks)));
            Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Active));
        }

        [Test]
        public async Task RenewalDeadlineRejectsLateSuccessBeforeReacquiringAsync()
        {
            var clock = new LeaseLoopClock();
            var store = new Mock<IPubSubLeaseStore>(MockBehavior.Strict);
            var renewalStarted = new TaskCompletionSource<PubSubLease>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingRenewal = new TaskCompletionSource<PubSubLease?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var reacquisition = new TaskCompletionSource<PubSubLease?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            int acquisitions = 0;
            store
                .Setup(x => x.TryAcquireAsync(WriterComponentId, "publisher-a", s_leaseDuration,
                    It.IsAny<CancellationToken>()))
                .Returns(() => Interlocked.Increment(ref acquisitions) == 1
                    ? new ValueTask<PubSubLease?>(CreateTestLease(clock))
                    : new ValueTask<PubSubLease?>(reacquisition.Task));
            store
                .Setup(x => x.TryRenewAsync(It.IsAny<PubSubLease>(), s_leaseDuration, It.IsAny<CancellationToken>()))
                .Returns((PubSubLease lease, TimeSpan _, CancellationToken _) =>
                {
                    renewalStarted.SetResult(lease);
                    return new ValueTask<PubSubLease?>(pendingRenewal.Task);
                });
            store.Setup(x => x.ReleaseAsync(It.IsAny<PubSubLease>(), CancellationToken.None))
                .Returns(default(ValueTask));
            await using LeaseActivationCoordinator coordinator = CreateLeaseCoordinator(store.Object, clock);
            ChannelReader<PubSubComponentRole> roles = ObserveRoles(coordinator);

            try
            {
                await StartWriterLeaseAsync(coordinator).ConfigureAwait(false);
                Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Active));
                clock.Advance(await clock.GetScheduledDelayAsync().ConfigureAwait(false));
                PubSubLease initial = await renewalStarted.Task.WaitAsync(s_testTimeout).ConfigureAwait(false);
                Assert.That(await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false),
                    Is.EqualTo(PubSubComponentRole.Active));
                clock.Advance(await clock.GetScheduledDelayAsync().ConfigureAwait(false));

                Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Standby));
                Assert.That(clock.GetUtcNow(), Is.LessThan(initial.ExpiresAt));
                Assert.That(await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false),
                    Is.EqualTo(PubSubComponentRole.Standby));
                Assert.That(Volatile.Read(ref acquisitions), Is.EqualTo(1));

                pendingRenewal.SetResult(initial with { ExpiresAt = clock.GetUtcNow() + s_leaseDuration });
                Assert.That(await clock.GetScheduledDelayAsync().ConfigureAwait(false), Is.EqualTo(s_testInterval));
                Assert.That(roles.TryRead(out _), Is.False);
                Assert.That(await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false),
                    Is.EqualTo(PubSubComponentRole.Standby));
                Assert.That(Volatile.Read(ref acquisitions), Is.EqualTo(1));

                reacquisition.SetResult(CreateTestLease(clock));
                clock.Advance(s_testInterval);
                Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Active));
                Assert.That(Volatile.Read(ref acquisitions), Is.EqualTo(2));
            }
            finally
            {
                _ = pendingRenewal.TrySetResult(null);
                _ = reacquisition.TrySetResult(null);
            }
        }

        [Test]
        public async Task ExpiredAcquireReplyDoesNotActivateAsync()
        {
            var clock = new LeaseLoopClock();
            PubSubLease expired = CreateTestLease(clock);
            var store = new Mock<IPubSubLeaseStore>(MockBehavior.Strict);
            var requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = new TaskCompletionSource<PubSubLease?>(TaskCreationOptions.RunContinuationsAsynchronously);
            store
                .Setup(x => x.TryAcquireAsync(WriterComponentId, "publisher-a", s_leaseDuration,
                    It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    _ = requested.TrySetResult(true);
                    return new ValueTask<PubSubLease?>(reply.Task);
                });
            await using LeaseActivationCoordinator coordinator = CreateLeaseCoordinator(store.Object, clock);
            ChannelReader<PubSubComponentRole> roles = ObserveRoles(coordinator);

            try
            {
                await StartWriterLeaseAsync(coordinator).ConfigureAwait(false);
                await requested.Task.WaitAsync(s_testTimeout).ConfigureAwait(false);
                clock.Advance(s_leaseDuration);
                reply.SetResult(expired);
                Assert.That(await clock.GetScheduledDelayAsync().ConfigureAwait(false), Is.EqualTo(s_testInterval));
                Assert.That(await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false),
                    Is.EqualTo(PubSubComponentRole.Standby));
                Assert.That(roles.TryRead(out _), Is.False);
            }
            finally
            {
                _ = reply.TrySetResult(null);
            }
        }

        [Test]
        public async Task MissedRenewalDoesNotContinueWithExpiredLeaseAsync()
        {
            var clock = new LeaseLoopClock();
            PubSubLease lease = CreateTestLease(clock);
            var store = new Mock<IPubSubLeaseStore>(MockBehavior.Strict);
            store
                .Setup(x => x.TryAcquireAsync(WriterComponentId, "publisher-a", s_leaseDuration,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<PubSubLease?>(lease));
            await using LeaseActivationCoordinator coordinator = CreateLeaseCoordinator(store.Object, clock);
            ChannelReader<PubSubComponentRole> roles = ObserveRoles(coordinator);

            await StartWriterLeaseAsync(coordinator).ConfigureAwait(false);
            Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Active));
            _ = await clock.GetScheduledDelayAsync().ConfigureAwait(false);

            clock.Advance(s_leaseDuration);
            Assert.That(await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false),
                Is.EqualTo(PubSubComponentRole.Standby));
            Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Standby));
            Assert.That(await clock.GetScheduledDelayAsync().ConfigureAwait(false), Is.EqualTo(s_testInterval));
            store.Verify(x => x.TryRenewAsync(lease, s_leaseDuration, It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task StopDemotesBeforeReleasingLeaseAsync()
        {
            var clock = new LeaseLoopClock();
            PubSubLease lease = CreateTestLease(clock);
            var store = new Mock<IPubSubLeaseStore>(MockBehavior.Strict);
            store
                .Setup(x => x.TryAcquireAsync(WriterComponentId, "publisher-a", s_leaseDuration,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<PubSubLease?>(lease));
            bool notifiedBeforeRelease = false;
            await using LeaseActivationCoordinator coordinator = CreateLeaseCoordinator(store.Object, clock);
            ChannelReader<PubSubComponentRole> roles = ObserveRoles(coordinator);
            store
                .Setup(x => x.ReleaseAsync(lease, CancellationToken.None))
                .Callback(() => notifiedBeforeRelease =
                    roles.TryRead(out PubSubComponentRole role) && role == PubSubComponentRole.Standby)
                .ThrowsAsync(new TimeoutException("Release unavailable."));

            await StartWriterLeaseAsync(coordinator).ConfigureAwait(false);
            Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Active));
            await coordinator.StopAsync().AsTask().WaitAsync(s_testTimeout).ConfigureAwait(false);
            Assert.That(notifiedBeforeRelease, Is.True);
            Assert.That(await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false),
                Is.EqualTo(PubSubComponentRole.Standby));

            await coordinator.DisposeAsync().ConfigureAwait(false);
            clock.Advance(s_leaseDuration);
            store.Verify(x => x.ReleaseAsync(lease, CancellationToken.None), Times.Once);
            store.Verify(x => x.TryAcquireAsync(WriterComponentId, "publisher-a", s_leaseDuration,
                It.IsAny<CancellationToken>()), Times.Once);
            store.VerifyNoOtherCalls();
        }

        [Test]
        public async Task DisposeCancelsPendingRenewalWithoutRetryingAsync()
        {
            var clock = new LeaseLoopClock();
            PubSubLease lease = CreateTestLease(clock);
            var store = new Mock<IPubSubLeaseStore>(MockBehavior.Strict);
            var renewalStarted = new TaskCompletionSource<CancellationToken>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var pendingRenewal = new TaskCompletionSource<PubSubLease?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            store
                .Setup(x => x.TryAcquireAsync(WriterComponentId, "publisher-a", s_leaseDuration,
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<PubSubLease?>(lease));
            store
                .Setup(x => x.TryRenewAsync(lease, s_leaseDuration, It.IsAny<CancellationToken>()))
                .Returns((PubSubLease _, TimeSpan _, CancellationToken cancellationToken) =>
                {
                    renewalStarted.SetResult(cancellationToken);
                    return new ValueTask<PubSubLease?>(pendingRenewal.Task);
                });
            await using LeaseActivationCoordinator coordinator = CreateLeaseCoordinator(store.Object, clock);
            ChannelReader<PubSubComponentRole> roles = ObserveRoles(coordinator);

            try
            {
                await StartWriterLeaseAsync(coordinator).ConfigureAwait(false);
                Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Active));
                clock.Advance(await clock.GetScheduledDelayAsync().ConfigureAwait(false));
                CancellationToken renewalToken = await renewalStarted.Task.WaitAsync(s_testTimeout)
                    .ConfigureAwait(false);

                await coordinator.DisposeAsync().AsTask().WaitAsync(s_testTimeout).ConfigureAwait(false);
                Assert.That(renewalToken.IsCancellationRequested, Is.True);
                Assert.That(await ReadAsync(roles).ConfigureAwait(false), Is.EqualTo(PubSubComponentRole.Standby));

                pendingRenewal.SetResult(lease);
                clock.Advance(s_leaseDuration);
                Assert.That(roles.TryRead(out _), Is.False);
                store.Verify(x => x.TryAcquireAsync(WriterComponentId, "publisher-a", s_leaseDuration,
                    It.IsAny<CancellationToken>()), Times.Once);
                store.Verify(x => x.TryRenewAsync(lease, s_leaseDuration, It.IsAny<CancellationToken>()), Times.Once);
                store.VerifyNoOtherCalls();
            }
            finally
            {
                _ = pendingRenewal.TrySetResult(null);
            }
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task InMemoryLeaseStore_IncrementsFencingTokenOnOwnershipChangeAsync()
        {
            var clock = new FakeTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var store = new InMemoryPubSubLeaseStore(clock);
            var ttl = TimeSpan.FromSeconds(30);

            PubSubLease? firstLease = await store.TryAcquireAsync(
                WriterComponentId,
                "owner-a",
                ttl).ConfigureAwait(false);
            Assert.That(firstLease, Is.Not.Null);
            PubSubLease first = firstLease.GetValueOrDefault();

            PubSubLease? blockedLease = await store.TryAcquireAsync(
                WriterComponentId,
                "owner-b",
                ttl).ConfigureAwait(false);
            Assert.That(blockedLease, Is.Null);

            await store.ReleaseAsync(first).ConfigureAwait(false);
            PubSubLease? secondLease = await store.TryAcquireAsync(
                WriterComponentId,
                "owner-b",
                ttl).ConfigureAwait(false);

            Assert.That(secondLease, Is.Not.Null);
            PubSubLease second = secondLease.GetValueOrDefault();
            Assert.That(second.FencingToken, Is.GreaterThan(first.FencingToken));
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task InMemoryLeaseStore_RejectsRenewalOfExpiredLeaseAsync()
        {
            var clock = new FakeTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var store = new InMemoryPubSubLeaseStore(clock);
            var ttl = TimeSpan.FromSeconds(10);

            PubSubLease? acquired = await store.TryAcquireAsync(
                WriterComponentId,
                "owner-a",
                ttl).ConfigureAwait(false);
            Assert.That(acquired, Is.Not.Null);
            PubSubLease lease = acquired.GetValueOrDefault();

            PubSubLease? renewedInTime = await store.TryRenewAsync(lease, ttl).ConfigureAwait(false);
            Assert.That(renewedInTime, Is.Not.Null);

            clock.Advance(ttl + TimeSpan.FromSeconds(1));

            PubSubLease? renewedExpired = await store.TryRenewAsync(
                renewedInTime.GetValueOrDefault(),
                ttl).ConfigureAwait(false);
            Assert.That(renewedExpired, Is.Null);

            PubSubLease? reacquired = await store.TryAcquireAsync(
                WriterComponentId,
                "owner-a",
                ttl).ConfigureAwait(false);
            Assert.That(reacquired, Is.Not.Null);
            Assert.That(
                reacquired.GetValueOrDefault().FencingToken,
                Is.GreaterThan(lease.FencingToken));
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task WriterGroup_StandbyRolePausesPublishingUntilActiveAsync()
        {
            PubSubComponentRole role = PubSubComponentRole.Standby;
            Mock<IPubSubActivationCoordinator> coordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => role);
            var captured = new List<PubSubNetworkMessage>();
            WriterGroup group = CreateWriterGroup(coordinator.Object, captured);

            await group.EnableAsync().ConfigureAwait(false);
            await group.PublishOnceAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(group.State.State, Is.EqualTo(PubSubState.Paused));
                Assert.That(captured, Is.Empty);
            });

            role = PubSubComponentRole.Active;
            coordinator.Raise(
                c => c.RoleChanged += null!,
                new PubSubRoleChangedEventArgs(WriterComponentId, PubSubComponentRole.Active));
            await group.PublishOnceAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(group.State.State, Is.EqualTo(PubSubState.Operational));
                Assert.That(captured, Has.Count.EqualTo(1));
            });
        }

        [Test]
        public async Task WriterGroupCheckpointsOnlyWithTheFenceHeldAcrossPublicationAsync()
        {
            var clock = new FakeTimeProvider();
            using var backend = new InMemorySharedKeyValueStore();
            var checkpoints = new SharedStorePubSubWriterCheckpointStore(backend);
            Mock<IPubSubActivationCoordinator> coordinator =
                CreateCoordinatorMock(WriterComponentId, () => PubSubComponentRole.Active);
            var fenceProvider = new Mock<IPubSubActivationFenceProvider>();
            long firstFence = 1;
            long secondFence = 2;
            fenceProvider.Setup(x => x.TryGetActiveFence(WriterComponentId, out firstFence)).Returns(true);
            List<PubSubNetworkMessage> messages = [];
            await using WriterGroup group = CreateWriterGroup(coordinator.Object, messages, clock);
            group.ConfigureActivationCoordinator(WriterComponentId, coordinator.Object, fenceProvider.Object);
            group.ConfigureWriterCheckpointStore(checkpoints);
            group.PublishSink = (message, _) =>
            {
                messages.Add(message);
                fenceProvider.Setup(x => x.TryGetActiveFence(WriterComponentId, out secondFence)).Returns(true);
                return default;
            };
            await group.EnableAsync().ConfigureAwait(false);
            clock.Advance(TimeSpan.FromSeconds(1));

            await group.PublishOnceAsync().ConfigureAwait(false);
            Assert.That(await checkpoints.GetSequenceNumberAsync(WriterComponentId, 1).ConfigureAwait(false), Is.Null);

            await group.PublishOnceAsync().ConfigureAwait(false);
            uint publishedSequence = GetSingleDataSetMessage(messages[^1]).SequenceNumber;
            Assert.That(messages, Has.Count.EqualTo(2));
            Assert.That(
                await checkpoints.GetSequenceNumberAsync(WriterComponentId, 1).ConfigureAwait(false),
                Is.EqualTo(publishedSequence));
            Assert.That(
                async () => await checkpoints.SetSequenceNumberAsync(WriterComponentId, 1, 5u, firstFence)
                    .ConfigureAwait(false),
                Throws.InvalidOperationException);
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task WriterGroup_HotStandbyContinuesSequenceNumberFromSharedCheckpointAsync()
        {
            var clock = new FakeTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            using var sharedBackend = new InMemorySharedKeyValueStore();
            var checkpointStore = new SharedStorePubSubWriterCheckpointStore(sharedBackend);
            const PubSubComponentRole activeRole = PubSubComponentRole.Active;
            PubSubComponentRole standbyRole = PubSubComponentRole.Standby;
            Mock<IPubSubActivationCoordinator> activeCoordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => activeRole);
            Mock<IPubSubActivationCoordinator> standbyCoordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => standbyRole);
            var activeMessages = new List<PubSubNetworkMessage>();
            var promotedMessages = new List<PubSubNetworkMessage>();
            WriterGroup activeGroup = CreateWriterGroup(activeCoordinator.Object, activeMessages, clock);
            WriterGroup promotedGroup = CreateWriterGroup(standbyCoordinator.Object, promotedMessages, clock);
            activeGroup.ConfigureWriterCheckpointStore(checkpointStore);
            promotedGroup.ConfigureWriterCheckpointStore(checkpointStore);

            await activeGroup.EnableAsync().ConfigureAwait(false);
            await activeGroup.PublishOnceAsync().ConfigureAwait(false);
            clock.Advance(TimeSpan.FromMilliseconds(1100));
            await activeGroup.PublishOnceAsync().ConfigureAwait(false);
            clock.Advance(TimeSpan.FromMilliseconds(1100));
            await activeGroup.PublishOnceAsync().ConfigureAwait(false);
            uint lastActiveSequenceNumber = GetSingleDataSetMessage(activeMessages[^1]).SequenceNumber;

            await promotedGroup.EnableAsync().ConfigureAwait(false);
            standbyRole = PubSubComponentRole.Active;
            standbyCoordinator.Raise(
                c => c.RoleChanged += null!,
                new PubSubRoleChangedEventArgs(WriterComponentId, PubSubComponentRole.Active));
            await promotedGroup.PublishOnceAsync().ConfigureAwait(false);

            Assert.That(promotedMessages, Has.Count.EqualTo(1));
            uint promotedSequenceNumber = GetSingleDataSetMessage(promotedMessages[0]).SequenceNumber;
            Assert.Multiple(() =>
            {
                Assert.That(lastActiveSequenceNumber, Is.GreaterThan(1u));
                Assert.That(promotedSequenceNumber, Is.GreaterThan(lastActiveSequenceNumber));
            });
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task WriterGroupEventWriterHotStandbyContinuesSequenceNumberFromSharedCheckpointAsync()
        {
            var clock = new FakeTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            using var sharedBackend = new InMemorySharedKeyValueStore();
            var checkpointStore = new SharedStorePubSubWriterCheckpointStore(sharedBackend);
            const PubSubComponentRole activeRole = PubSubComponentRole.Active;
            PubSubComponentRole standbyRole = PubSubComponentRole.Standby;
            Mock<IPubSubActivationCoordinator> activeCoordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => activeRole);
            Mock<IPubSubActivationCoordinator> standbyCoordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => standbyRole);
            var activeMessages = new List<PubSubNetworkMessage>();
            var promotedMessages = new List<PubSubNetworkMessage>();
            var activeSampler = new QueuedEventSampler();
            var promotedSampler = new QueuedEventSampler();
            WriterGroup activeGroup = CreateEventWriterGroup(
                activeCoordinator.Object,
                activeMessages,
                activeSampler,
                clock);
            WriterGroup promotedGroup = CreateEventWriterGroup(
                standbyCoordinator.Object,
                promotedMessages,
                promotedSampler,
                clock);
            activeGroup.ConfigureWriterCheckpointStore(checkpointStore);
            promotedGroup.ConfigureWriterCheckpointStore(checkpointStore);

            await activeGroup.EnableAsync().ConfigureAwait(false);
            activeSampler.Enqueue(1);
            await activeGroup.PublishOnceAsync().ConfigureAwait(false);
            clock.Advance(TimeSpan.FromMilliseconds(1100));
            activeSampler.Enqueue(2);
            await activeGroup.PublishOnceAsync().ConfigureAwait(false);
            uint lastActiveSequenceNumber =
                GetSingleDataSetMessage(activeMessages[^1]).SequenceNumber;

            await promotedGroup.EnableAsync().ConfigureAwait(false);
            promotedSampler.Enqueue(3);
            standbyRole = PubSubComponentRole.Active;
            standbyCoordinator.Raise(
                c => c.RoleChanged += null!,
                new PubSubRoleChangedEventArgs(WriterComponentId, PubSubComponentRole.Active));
            await promotedGroup.PublishOnceAsync().ConfigureAwait(false);

            Assert.That(promotedMessages, Has.Count.EqualTo(1));
            uint promotedSequenceNumber =
                GetSingleDataSetMessage(promotedMessages[0]).SequenceNumber;
            Assert.Multiple(() =>
            {
                Assert.That(lastActiveSequenceNumber, Is.GreaterThan(1u));
                Assert.That(promotedSequenceNumber, Is.GreaterThan(lastActiveSequenceNumber));
            });
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task WriterGroup_ColdStandbyWithoutCheckpointResetsSequenceNumberAsync()
        {
            var clock = new FakeTimeProvider(
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            const PubSubComponentRole activeRole = PubSubComponentRole.Active;
            PubSubComponentRole standbyRole = PubSubComponentRole.Standby;
            Mock<IPubSubActivationCoordinator> activeCoordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => activeRole);
            Mock<IPubSubActivationCoordinator> standbyCoordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => standbyRole);
            var activeMessages = new List<PubSubNetworkMessage>();
            var promotedMessages = new List<PubSubNetworkMessage>();
            WriterGroup activeGroup = CreateWriterGroup(activeCoordinator.Object, activeMessages, clock);
            WriterGroup promotedGroup = CreateWriterGroup(standbyCoordinator.Object, promotedMessages, clock);

            await activeGroup.EnableAsync().ConfigureAwait(false);
            await activeGroup.PublishOnceAsync().ConfigureAwait(false);
            await activeGroup.PublishOnceAsync().ConfigureAwait(false);
            uint lastActiveSequenceNumber = GetSingleDataSetMessage(activeMessages[^1]).SequenceNumber;

            await promotedGroup.EnableAsync().ConfigureAwait(false);
            standbyRole = PubSubComponentRole.Active;
            standbyCoordinator.Raise(
                c => c.RoleChanged += null!,
                new PubSubRoleChangedEventArgs(WriterComponentId, PubSubComponentRole.Active));
            await promotedGroup.PublishOnceAsync().ConfigureAwait(false);

            Assert.That(lastActiveSequenceNumber, Is.GreaterThan(1u));
            Assert.That(GetSingleDataSetMessage(promotedMessages[0]).SequenceNumber, Is.EqualTo(1u));
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task WriterGroup_ActiveTakeoverRestoresSequenceNumberFromCheckpointAsync()
        {
            const uint checkpoint = 5000;
            PubSubComponentRole role = PubSubComponentRole.Standby;
            Mock<IPubSubActivationCoordinator> coordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => role);
            var captured = new List<PubSubNetworkMessage>();
            WriterGroup group = CreateWriterGroup(coordinator.Object, captured);
            group.ConfigureWriterCheckpointStore(new FixedCheckpointStore(checkpoint));

            await group.EnableAsync().ConfigureAwait(false);
            role = PubSubComponentRole.Active;
            coordinator.Raise(
                c => c.RoleChanged += null!,
                new PubSubRoleChangedEventArgs(WriterComponentId, PubSubComponentRole.Active));
            await group.PublishOnceAsync().ConfigureAwait(false);

            Assert.That(captured, Has.Count.EqualTo(1));
            UadpDataSetMessage dataSetMessage = GetSingleDataSetMessage(captured[0]);
            Assert.That(dataSetMessage.SequenceNumber, Is.GreaterThan(checkpoint));
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task WriterGroup_NullCheckpointStoreKeepsInitialSequenceNumberAsync()
        {
            PubSubComponentRole role = PubSubComponentRole.Standby;
            Mock<IPubSubActivationCoordinator> coordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => role);
            var captured = new List<PubSubNetworkMessage>();
            WriterGroup group = CreateWriterGroup(coordinator.Object, captured);

            await group.EnableAsync().ConfigureAwait(false);
            role = PubSubComponentRole.Active;
            coordinator.Raise(
                c => c.RoleChanged += null!,
                new PubSubRoleChangedEventArgs(WriterComponentId, PubSubComponentRole.Active));
            await group.PublishOnceAsync().ConfigureAwait(false);

            Assert.That(captured, Has.Count.EqualTo(1));
            UadpDataSetMessage dataSetMessage = GetSingleDataSetMessage(captured[0]);
            Assert.That(dataSetMessage.SequenceNumber, Is.EqualTo(1u));
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task WriterGroup_RetriesRestoreOnNextTickAfterTransientCheckpointFailureAsync()
        {
            const uint checkpoint = 5000;
            PubSubComponentRole role = PubSubComponentRole.Standby;
            Mock<IPubSubActivationCoordinator> coordinator = CreateCoordinatorMock(
                WriterComponentId,
                () => role);
            var captured = new List<PubSubNetworkMessage>();
            WriterGroup group = CreateWriterGroup(coordinator.Object, captured);
            group.ConfigureWriterCheckpointStore(new ThrowOnceCheckpointStore(checkpoint));

            await group.EnableAsync().ConfigureAwait(false);
            role = PubSubComponentRole.Active;
            coordinator.Raise(
                c => c.RoleChanged += null!,
                new PubSubRoleChangedEventArgs(WriterComponentId, PubSubComponentRole.Active));

            await group.PublishOnceAsync().ConfigureAwait(false);
            await group.PublishOnceAsync().ConfigureAwait(false);

            Assert.That(captured, Has.Count.EqualTo(1));
            UadpDataSetMessage dataSetMessage = GetSingleDataSetMessage(captured[0]);
            Assert.That(dataSetMessage.SequenceNumber, Is.GreaterThan(checkpoint));
        }

        [Test]
        [TestSpec("9.1.6")]
        public async Task ReaderGroup_StandbyRoleSuppressesDispatchUntilActiveAsync()
        {
            PubSubComponentRole role = PubSubComponentRole.Standby;
            Mock<IPubSubActivationCoordinator> coordinator = CreateCoordinatorMock(
                ReaderComponentId,
                () => role);
            var sink = new CountingSink();
            ReaderGroup group = CreateReaderGroup(coordinator.Object, sink);
            PubSubNetworkMessage message = CreateNetworkMessage();

            await group.EnableAsync().ConfigureAwait(false);
            await group.DispatchAsync(message).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(group.State.State, Is.EqualTo(PubSubState.Paused));
                Assert.That(sink.CallCount, Is.Zero);
            });

            role = PubSubComponentRole.Active;
            coordinator.Raise(
                c => c.RoleChanged += null!,
                new PubSubRoleChangedEventArgs(ReaderComponentId, PubSubComponentRole.Active));
            await group.DispatchAsync(message).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(group.State.State, Is.EqualTo(PubSubState.Operational));
                Assert.That(sink.CallCount, Is.EqualTo(1));
            });
        }

        private static Mock<IPubSubActivationCoordinator> CreateCoordinatorMock(
            string componentId,
            Func<PubSubComponentRole> role)
        {
            var coordinator = new Mock<IPubSubActivationCoordinator>(MockBehavior.Strict);
            coordinator
                .Setup(c => c.GetRoleAsync(componentId, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<PubSubComponentRole>(role()));
            coordinator
                .Setup(c => c.StartAsync(It.IsAny<CancellationToken>()))
                .Returns(default(ValueTask));
            coordinator
                .Setup(c => c.StopAsync(It.IsAny<CancellationToken>()))
                .Returns(default(ValueTask));
            return coordinator;
        }

        private static WriterGroup CreateWriterGroup(
            IPubSubActivationCoordinator coordinator,
            List<PubSubNetworkMessage> captured,
            TimeProvider? timeProvider = null)
        {
            var dataSetConfig = new PublishedDataSetDataType
            {
                Name = "pds",
                DataSetMetaData = new DataSetMetaDataType
                {
                    Fields = [new FieldMetaData { Name = "value" }]
                }
            };
            var dataSet = new PublishedDataSet(dataSetConfig, new CountingSource());
            return CreateWriterGroup(coordinator, captured, dataSet, timeProvider);
        }

        private static WriterGroup CreateEventWriterGroup(
            IPubSubActivationCoordinator coordinator,
            List<PubSubNetworkMessage> captured,
            IEventSampler sampler,
            TimeProvider? timeProvider = null)
        {
            var eventSource = new PublishedEventsDataType
            {
                EventNotifier = new NodeId("notifier", 1),
                SelectedFields =
                [
                    new SimpleAttributeOperand { TypeDefinitionId = new NodeId("Base", 1) }
                ]
            };
            var dataSetConfig = new PublishedDataSetDataType
            {
                Name = "pds",
                DataSetMetaData = new DataSetMetaDataType
                {
                    Fields = [new FieldMetaData { Name = "value" }]
                },
                DataSetSource = new ExtensionObject(eventSource)
            };
            var dataSet = new EventPublishedDataSet(dataSetConfig, sampler);
            return CreateWriterGroup(coordinator, captured, dataSet, timeProvider);
        }

        private static WriterGroup CreateWriterGroup(
            IPubSubActivationCoordinator coordinator,
            List<PubSubNetworkMessage> captured,
            IPublishedDataSet dataSet,
            TimeProvider? timeProvider)
        {
            var writer = new DataSetWriter(
                new DataSetWriterDataType
                {
                    Name = "writer",
                    DataSetWriterId = 1,
                    DataSetName = "pds",
                    KeyFrameCount = 1
                },
                dataSet,
                NUnitTelemetryContext.Create());
            return new WriterGroup(
                new WriterGroupDataType
                {
                    Name = "wg",
                    WriterGroupId = 1,
                    PublishingInterval = 100
                },
                [writer],
                new PubSubSchedule(
                    TimeSpan.FromMilliseconds(100),
                    TimeSpan.Zero,
                    TimeSpan.Zero,
                    TimeSpan.Zero),
                NoOpScheduler.Instance,
                NUnitTelemetryContext.Create(),
                timeProvider ?? TimeProvider.System,
                coordinator,
                WriterComponentId)
            {
                PublishSink = (message, _) =>
                {
                    captured.Add(message);
                    return default;
                }
            };
        }

        private static ReaderGroup CreateReaderGroup(
            IPubSubActivationCoordinator coordinator,
            ISubscribedDataSetSink sink)
        {
            var reader = new DataSetReader(
                new DataSetReaderDataType
                {
                    Name = "reader",
                    DataSetWriterId = 1
                },
                sink,
                NUnitTelemetryContext.Create(),
                TimeProvider.System);
            return new ReaderGroup(
                new ReaderGroupDataType { Name = "rg" },
                [reader],
                NUnitTelemetryContext.Create(),
                scheduler: null,
                diagnostics: null,
                coordinator,
                ReaderComponentId);
        }

        private static UadpNetworkMessage CreateNetworkMessage()
        {
            return new UadpNetworkMessage
            {
                DataSetMessages =
                [
                    new UadpDataSetMessage
                    {
                        DataSetWriterId = 1,
                        Fields = [new DataSetField { Name = "value", Value = new Variant(1) }]
                    }
                ]
            };
        }

        private static UadpDataSetMessage GetSingleDataSetMessage(PubSubNetworkMessage message)
        {
            var networkMessage = (UadpNetworkMessage)message;
            Assert.That(((PubSubDataSetMessage[]?)networkMessage.DataSetMessages) ?? [], Has.Length.EqualTo(1));
            return (UadpDataSetMessage)networkMessage.DataSetMessages[0];
        }

        private static async Task WaitForRolesAsync(
            FakeTimeProvider clock,
            LeaseActivationCoordinator first,
            LeaseActivationCoordinator second,
            int activeCount)
        {
            await WaitForConditionAsync(clock, async () =>
            {
                int count = 0;
                if (await first.GetRoleAsync(WriterComponentId).ConfigureAwait(false) == PubSubComponentRole.Active)
                {
                    count++;
                }
                if (await second.GetRoleAsync(WriterComponentId).ConfigureAwait(false) == PubSubComponentRole.Active)
                {
                    count++;
                }
                return count == activeCount;
            }).ConfigureAwait(false);
        }

        private static async Task WaitForRoleAsync(
            FakeTimeProvider clock,
            LeaseActivationCoordinator coordinator,
            PubSubComponentRole role)
        {
            await WaitForConditionAsync(clock, async () =>
                await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false) == role).ConfigureAwait(false);
        }

        private static async Task WaitForConditionAsync(
            FakeTimeProvider clock,
            Func<Task<bool>> condition)
        {
            for (int i = 0; i < 80; i++)
            {
                if (await condition().ConfigureAwait(false))
                {
                    return;
                }

                clock.Advance(TimeSpan.FromSeconds(1));

                // The coordinator loops run on background threads driven by the
                // fake clock; a short real delay reliably yields CPU so they can
                // observe the advance and apply the resulting role change before
                // the next check. Task.Yield alone starves them on contended
                // CI agents (observed flaky on the net48 Windows runner).
                await Task.Delay(25).ConfigureAwait(false);
            }

            Assert.Fail("The expected HA role transition did not occur.");
        }

        private static LeaseActivationCoordinator CreateLeaseCoordinator(IPubSubLeaseStore store, TimeProvider clock)
        {
            return new LeaseActivationCoordinator(
                store,
                NUnitTelemetryContext.Create(),
                ownerId: "publisher-a",
                leaseDuration: s_leaseDuration,
                renewInterval: s_testInterval,
                retryInterval: s_testInterval,
                timeProvider: clock);
        }

        private static PubSubLease CreateTestLease(TimeProvider clock)
        {
            return new PubSubLease(WriterComponentId, "publisher-a", 1, clock.GetUtcNow() + s_leaseDuration);
        }

        private static async Task StartWriterLeaseAsync(LeaseActivationCoordinator coordinator)
        {
            await coordinator.StartAsync().ConfigureAwait(false);
            _ = await coordinator.GetRoleAsync(WriterComponentId).ConfigureAwait(false);
        }

        private static ChannelReader<PubSubComponentRole> ObserveRoles(LeaseActivationCoordinator coordinator)
        {
            var roles = Channel.CreateUnbounded<PubSubComponentRole>();
            coordinator.RoleChanged += (_, e) => roles.Writer.TryWrite(e.Role);
            return roles.Reader;
        }

        private static async Task<T> ReadAsync<T>(ChannelReader<T> reader)
        {
            using var timeout = new CancellationTokenSource(s_testTimeout);
            return await reader.ReadAsync(timeout.Token).ConfigureAwait(false);
        }

        private static readonly TimeSpan s_leaseDuration = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan s_testInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan s_testTimeout = TimeSpan.FromSeconds(10);

        private sealed class LeaseLoopClock : TimeProvider
        {
            public override long TimestampFrequency => m_clock.TimestampFrequency;

            public override DateTimeOffset GetUtcNow()
            {
                return m_clock.GetUtcNow();
            }

            public override long GetTimestamp()
            {
                return m_clock.GetTimestamp();
            }

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                ITimer timer = m_clock.CreateTimer(callback, state, dueTime, period);
                _ = m_delays.Writer.TryWrite(dueTime);
                return timer;
            }

            public void Advance(TimeSpan duration)
            {
                m_clock.Advance(duration);
            }

            public Task<TimeSpan> GetScheduledDelayAsync()
            {
                return ReadAsync(m_delays.Reader);
            }

            private readonly FakeTimeProvider m_clock = new();
            private readonly Channel<TimeSpan> m_delays = Channel.CreateUnbounded<TimeSpan>();
        }

        private sealed class CountingSource : IPublishedDataSetSource
        {
            private int m_value;

            public DataSetMetaDataType BuildMetaData()
            {
                return new DataSetMetaDataType
                {
                    Fields = [new FieldMetaData { Name = "value" }]
                };
            }

            public ValueTask<PublishedDataSetSnapshot> SampleAsync(
                DataSetMetaDataType metaData,
                CancellationToken cancellationToken = default)
            {
                int value = Interlocked.Increment(ref m_value);
                return new ValueTask<PublishedDataSetSnapshot>(
                    new PublishedDataSetSnapshot(
                        new ConfigurationVersionDataType(),
                        [new DataSetField { Name = "value", Value = new Variant(value) }],
                        DateTimeUtc.From(DateTimeOffset.UtcNow)));
            }
        }

        private sealed class QueuedEventSampler : IEventSampler
        {
            public string Name => "events";

            public void Enqueue(int value)
            {
                m_pending.Add([new Variant(value)]);
            }

            public ValueTask<IReadOnlyList<IReadOnlyList<Variant>>> SampleEventsAsync(
                ArrayOf<SimpleAttributeOperand> selectedFields,
                ContentFilter? filter,
                CancellationToken cancellationToken = default)
            {
                _ = selectedFields;
                _ = filter;
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<IReadOnlyList<Variant>> result = [.. m_pending];
                m_pending.Clear();
                return new ValueTask<IReadOnlyList<IReadOnlyList<Variant>>>(result);
            }

            private readonly List<IReadOnlyList<Variant>> m_pending = [];
        }

        private sealed class CountingSink : ISubscribedDataSetSink
        {
            public int CallCount { get; private set; }

            public ValueTask WriteAsync(
                IReadOnlyList<DataSetField> fields,
                CancellationToken cancellationToken = default)
            {
                CallCount++;
                return default;
            }
        }

        private sealed class FixedCheckpointStore : IPubSubWriterCheckpointStore
        {
            private readonly uint m_checkpoint;

            public FixedCheckpointStore(uint checkpoint)
            {
                m_checkpoint = checkpoint;
            }

            public ValueTask<uint?> GetSequenceNumberAsync(
                string writerGroupComponentId,
                ushort dataSetWriterId,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<uint?>(m_checkpoint);
            }

            public ValueTask SetSequenceNumberAsync(
                string writerGroupComponentId,
                ushort dataSetWriterId,
                uint sequenceNumber,
                CancellationToken cancellationToken = default)
            {
                return default;
            }

            public ValueTask SetSequenceNumberAsync(
                string writerGroupComponentId,
                ushort dataSetWriterId,
                uint sequenceNumber,
                long fencingToken,
                CancellationToken cancellationToken = default)
            {
                return default;
            }
        }

        private sealed class ThrowOnceCheckpointStore : IPubSubWriterCheckpointStore
        {
            private readonly uint m_checkpoint;
            private int m_shouldThrow = 1;

            public ThrowOnceCheckpointStore(uint checkpoint)
            {
                m_checkpoint = checkpoint;
            }

            public ValueTask<uint?> GetSequenceNumberAsync(
                string writerGroupComponentId,
                ushort dataSetWriterId,
                CancellationToken cancellationToken = default)
            {
                if (Interlocked.Exchange(ref m_shouldThrow, 0) == 1)
                {
                    throw new InvalidOperationException("Transient checkpoint read failure.");
                }

                return new ValueTask<uint?>(m_checkpoint);
            }

            public ValueTask SetSequenceNumberAsync(
                string writerGroupComponentId,
                ushort dataSetWriterId,
                uint sequenceNumber,
                CancellationToken cancellationToken = default)
            {
                return default;
            }

            public ValueTask SetSequenceNumberAsync(
                string writerGroupComponentId,
                ushort dataSetWriterId,
                uint sequenceNumber,
                long fencingToken,
                CancellationToken cancellationToken = default)
            {
                return default;
            }
        }

        private sealed class NoOpScheduler : IPubSubScheduler
        {
            public static NoOpScheduler Instance { get; } = new();

            public ValueTask<IAsyncDisposable> ScheduleAsync(
                PubSubSchedule schedule,
                Func<CancellationToken, ValueTask> action,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncDisposable>(NoOpHandle.Instance);
            }

            private sealed class NoOpHandle : IAsyncDisposable
            {
                public static NoOpHandle Instance { get; } = new();

                public ValueTask DisposeAsync()
                {
                    return default;
                }
            }
        }
    }
}
