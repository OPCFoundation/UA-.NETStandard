// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies generation admission, retirement, quiescence, and deferred event behavior
    /// without starting a server.
    /// </summary>
    [TestFixture]
    [Category("NodeManagerLifecycle")]
    [Category("Server")]
    [Parallelizable(ParallelScope.All)]
    public sealed class NodeManagerGenerationTests
    {
        /// <summary>
        /// A prepared generation refuses admission until activated, then admits a lease.
        /// </summary>
        [Test]
        public void PreparedGenerationRejectsAdmissionUntilActivated()
        {
            NodeManagerGeneration generation = CreateGeneration(NodeManagerGenerationState.Prepared);

            Assert.That(generation.Gate.TryEnter(out GenerationGate.Lease? rejected), Is.False);
            Assert.That(rejected, Is.Null);
            Assert.That(generation.Gate.ActiveCount, Is.Zero);

            generation.Gate.Activate();

            Assert.That(generation.Gate.TryEnter(out GenerationGate.Lease? lease), Is.True);
            Assert.That(generation.Gate.State, Is.EqualTo(NodeManagerGenerationState.Live));
            Assert.That(generation.Gate.ActiveCount, Is.EqualTo(1));
            lease!.Dispose();
            Assert.That(generation.IsQuiescent, Is.True);
        }

        /// <summary>
        /// Retiring with no admitted work closes the gate and makes the drain immediately complete.
        /// </summary>
        [Test]
        public async Task RetiringIdleGenerationClosesAdmissionAndDrainsImmediatelyAsync()
        {
            NodeManagerGeneration generation = CreateGeneration();

            generation.Gate.Retire();
            generation.Gate.Retire();
            Task drained = generation.Gate.WaitForDrainAsync();

            Assert.Multiple(() =>
            {
                Assert.That(generation.Gate.State, Is.EqualTo(NodeManagerGenerationState.Retiring));
                Assert.That(generation.Gate.TryEnter(out GenerationGate.Lease? rejected), Is.False);
                Assert.That(rejected, Is.Null);
                Assert.That(generation.Gate.ActiveCount, Is.Zero);
                Assert.That(generation.IsQuiescent, Is.True);
                Assert.That(drained.IsCompleted, Is.True);
            });

            await drained.ConfigureAwait(false);
        }

        /// <summary>
        /// Every admitted lease keeps retirement non-quiescent until the exact zero-active boundary.
        /// </summary>
        [Test]
        public async Task RetiringGenerationWaitsForEveryAdmittedLeaseAsync()
        {
            NodeManagerGeneration generation = CreateGeneration();
            Assert.That(generation.Gate.TryEnter(out GenerationGate.Lease? first), Is.True);
            Assert.That(generation.Gate.TryEnter(out GenerationGate.Lease? second), Is.True);
            generation.Gate.Retire();

            Task drained = generation.Gate.WaitForDrainAsync();
            bool admittedAfterRetirement = generation.Gate.TryEnter(out GenerationGate.Lease? rejected);
            Assert.Multiple(() =>
            {
                Assert.That(generation.Gate.ActiveCount, Is.EqualTo(2));
                Assert.That(admittedAfterRetirement, Is.False);
                Assert.That(rejected, Is.Null);
                Assert.That(generation.IsQuiescent, Is.False);
                Assert.That(drained.IsCompleted, Is.False);
            });

            first!.Dispose();
            first.Dispose();
            Assert.Multiple(() =>
            {
                Assert.That(generation.Gate.ActiveCount, Is.EqualTo(1));
                Assert.That(generation.IsQuiescent, Is.False);
                Assert.That(drained.IsCompleted, Is.False);
            });

            second!.Dispose();
            await drained.ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(generation.Gate.ActiveCount, Is.Zero);
                Assert.That(generation.IsQuiescent, Is.True);
                Assert.That(generation.Gate.WaitForDrainAsync().IsCompleted, Is.True);
            });
        }

        /// <summary>
        /// A failed retained event is retried before later events to preserve emission order.
        /// </summary>
        [Test]
        public async Task RetainedEventDeliveryFailureRetriesBeforeLaterEventsAsync()
        {
            Mock<IAsyncNodeManager> manager = CreateNodeManager();
            NodeManagerGeneration generation = new NodeManagerGenerationRegistry().GetOrCreate(manager.Object);
            var failure = new InvalidOperationException("The retained delivery failed.");
            var delivered = new List<int>();
            int failedDeliveryAttempts = 0;
            generation.ReadinessPending = true;
            Assert.That(generation.TryDeferEvent(1, () =>
            {
                if (Interlocked.Increment(ref failedDeliveryAttempts) == 1)
                {
                    return Task.FromException(failure);
                }
                delivered.Add(1);
                return Task.CompletedTask;
            }, 1, out _), Is.True);
            Assert.That(generation.TryDeferEvent(2, () =>
            {
                delivered.Add(2);
                return Task.CompletedTask;
            }, 1, out _), Is.True);
            generation.ReadinessPending = false;

            AggregateException? observed = await Assert.ThrowsAsync<AggregateException>(
                () => generation.FlushDeferredEventsAsync()).ConfigureAwait(false);

            Assert.That(observed!.InnerExceptions, Has.Exactly(1).SameAs(failure));
            Assert.That(delivered, Is.Empty);
            Assert.That(generation.TryDeferEvent(3, () =>
            {
                delivered.Add(3);
                return Task.CompletedTask;
            }, 1, out _), Is.True);
            await generation.FlushDeferredEventsAsync().ConfigureAwait(false);
            Assert.That(failedDeliveryAttempts, Is.EqualTo(2));
            Assert.That(delivered, Has.Count.EqualTo(3));
            Assert.That(delivered[0], Is.EqualTo(1));
            Assert.That(delivered[1], Is.EqualTo(2));
            Assert.That(delivered[2], Is.EqualTo(3));
        }

        /// <summary>
        /// Retention counts event identities, preserves delivery order and drops the oldest event at capacity.
        /// </summary>
        [Test]
        public async Task DeferredEventCapacityCountsEventsAndRetainsAllItemDeliveriesAsync()
        {
            Mock<IAsyncNodeManager> manager = CreateNodeManager();
            NodeManagerGeneration generation = new NodeManagerGenerationRegistry().GetOrCreate(manager.Object);
            generation.ReadinessPending = true;
            var delivered = new List<(int EventId, int DeliveryCount)>();

            for (int eventId = 1; eventId <= NodeManagerGeneration.MaxDeferredEvents; eventId++)
            {
                int retainedEventId = eventId;
                Assert.That(
                    generation.TryDeferEvent(
                        retainedEventId,
                        () =>
                        {
                            delivered.Add((retainedEventId, 2));
                            return Task.CompletedTask;
                        },
                        2,
                        out _),
                    Is.True);
                Assert.That(
                    generation.TryDeferEvent(
                        retainedEventId,
                        () =>
                        {
                            delivered.Add((retainedEventId, 3));
                            return Task.CompletedTask;
                        },
                        3,
                        out _),
                    Is.True);
            }

            int overflowEventId = NodeManagerGeneration.MaxDeferredEvents + 1;
            Assert.That(
                generation.TryDeferEvent(
                    overflowEventId,
                    () =>
                    {
                        delivered.Add((overflowEventId, 4));
                        return Task.CompletedTask;
                    },
                    4,
                    out bool overflowed),
                Is.True);
            Assert.That(overflowed, Is.True);
            Assert.That(generation.DroppedDeferredEvents, Is.EqualTo(1));
            Assert.That(generation.DroppedDeferredDeliveries, Is.EqualTo(5));

            generation.ReadinessPending = false;
            await generation.FlushDeferredEventsAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(generation.IsDeferringEvents, Is.False);
                Assert.That(
                    delivered,
                    Has.Count.EqualTo((NodeManagerGeneration.MaxDeferredEvents * 2) - 1));
                for (int eventId = 2; eventId <= NodeManagerGeneration.MaxDeferredEvents; eventId++)
                {
                    int deliveryIndex = (eventId - 2) * 2;
                    Assert.That(delivered[deliveryIndex], Is.EqualTo((eventId, 2)));
                    Assert.That(delivered[deliveryIndex + 1], Is.EqualTo((eventId, 3)));
                }
                Assert.That(delivered[delivered.Count - 1], Is.EqualTo((overflowEventId, 4)));
                Assert.That(delivered.Exists(delivery => delivery.EventId == 1), Is.False);
                Assert.That(
                    delivered.Exists(delivery => delivery.EventId == NodeManagerGeneration.MaxDeferredEvents),
                    Is.True);
                Assert.That(
                    generation.TryDeferEvent(overflowEventId + 1, () => Task.CompletedTask, 1, out _),
                    Is.False);
            });
        }

        /// <summary>
        /// Flushing waits for every admitted readiness emission and rejects premature readiness completion.
        /// </summary>
        [Test]
        public async Task DeferredEventFlushWaitsForAdmittedReadinessEmissionsAsync()
        {
            Mock<IAsyncNodeManager> manager = CreateNodeManager();
            NodeManagerGeneration generation = new NodeManagerGenerationRegistry().GetOrCreate(manager.Object);
            generation.ReadinessPending = true;
            Assert.That(generation.CaptureSourceEmission(1, out bool readinessPending), Is.True);
            Assert.That(readinessPending, Is.True);
            Assert.That(generation.CaptureSourceEmission(1, out readinessPending), Is.True);
            Assert.That(readinessPending, Is.True);
            int deliveries = 0;
            Assert.That(generation.TryDeferEvent(1, () =>
            {
                Interlocked.Increment(ref deliveries);
                return Task.CompletedTask;
            }, 1, out _), Is.True);

            InvalidOperationException? notReady = await Assert.ThrowsAsync<InvalidOperationException>(
                () => generation.FlushDeferredEventsAsync()).ConfigureAwait(false);
            Assert.That(notReady!.Message, Does.Contain("readiness succeeds"));
            Assert.That(generation.IsDeferringEvents, Is.True);
            Assert.That(Volatile.Read(ref deliveries), Is.Zero);

            generation.ReadinessPending = false;

            Task flush = generation.FlushDeferredEventsAsync();

            Assert.That(flush.IsCompleted, Is.False);
            Assert.That(Volatile.Read(ref deliveries), Is.Zero);
            generation.ReleaseSourceEmission(1);
            Assert.That(flush.IsCompleted, Is.False);
            Assert.That(Volatile.Read(ref deliveries), Is.Zero);
            generation.ReleaseSourceEmission(1);
            await flush.ConfigureAwait(false);
            Assert.That(generation.IsDeferringEvents, Is.False);
            Assert.That(Volatile.Read(ref deliveries), Is.EqualTo(1));
        }

        /// <summary>
        /// Terminal synchronization disposal waits for an active cleanup lease and rejects its stale queued waiter.
        /// </summary>
        [Test]
        public async Task TerminalPhysicalDisposalWaitsForActiveLeaseAndPendingWaiterAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var registry = new NodeManagerGenerationRegistry();
            NodeManagerGeneration generation = registry.CreateAddition(CreateNodeManager().Object);
            NodeManagerGenerationRegistry.ResourceLifetime resource = generation.ResourceOwnership;
            Assert.That(resource.Dispose, Throws.InvalidOperationException);
            generation.Gate.Abort();
            using NodeManagerGenerationRegistry.ResourceLifetime.CleanupLease cleanup =
                await resource.EnterCleanupAsync(generation).ConfigureAwait(false);
            Task<NodeManagerGenerationRegistry.ResourceLifetime.CleanupLease> pending =
                resource.EnterCleanupAsync(generation).AsTask();
            Assert.That(pending.IsCompleted, Is.False);
            await cleanup.WaitForQuiescenceAsync().ConfigureAwait(false);
            generation.CleanupRecoveryGate.DisposeGeneration();
            NodeManagerGenerationRegistry.CompleteCleanup(generation);
            Assert.That(resource.Dispose, Throws.Nothing);
            cleanup.Dispose();
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                using NodeManagerGenerationRegistry.ResourceLifetime.CleanupLease stale =
                    await pending.WaitAsync(timeout.Token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            Assert.That(resource.Dispose, Throws.Nothing);
            Assert.That(resource.Dispose, Throws.Nothing);
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => resource.EnterCleanupAsync(generation).AsTask()).ConfigureAwait(false);
            Assert.That(() => registry.CreateAddition(generation.NodeManager),
                Throws.InvalidOperationException);
        }

        /// <summary>
        /// Resolving a registered generation finds the owner, and fails clearly for a
        /// manager the registry does not know, without creating a generation for it.
        /// </summary>
        [Test]
        public void GetRegisteredResolvesKnownOwnersAndRejectsUnknownManagersWithoutCreating()
        {
            var manager = new Mock<IAsyncNodeManager>();
            var unknown = new Mock<IAsyncNodeManager>();

            var registry = new NodeManagerGenerationRegistry();
            NodeManagerGeneration generation = registry.CreateAddition(manager.Object);

            Assert.Multiple(() =>
            {
                Assert.That(registry.GetRegistered(manager.Object), Is.SameAs(generation));
                Assert.That(() => registry.GetRegistered(unknown.Object),
                    Throws.InvalidOperationException.With.Message.Contains("not registered"));
                Assert.That(registry.TryGet(unknown.Object, out _), Is.False);
                Assert.That(() => registry.GetRegistered(null!), Throws.ArgumentNullException);
            });
        }

        /// <summary>
        /// Different managers never share a generation or slot.
        /// </summary>
        [Test]
        public void UnrelatedManagersHaveDifferentGenerationIdentities()
        {
            var registry = new NodeManagerGenerationRegistry();
            NodeManagerGeneration first = registry.GetOrCreate(Mock.Of<IAsyncNodeManager>());
            NodeManagerGeneration second = registry.GetOrCreate(Mock.Of<IAsyncNodeManager>());

            Assert.That(first, Is.Not.SameAs(second));
            Assert.That(first.Slot, Is.Not.SameAs(second.Slot));
        }

        /// <summary>
        /// A claimed confirmation remains owned until cleanup succeeds or reconciliation is needed.
        /// </summary>
        [Test]
        public void CleanupConfirmationClaimRetainsEvidenceAfterFailure()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var handle = new NodeManagerCleanupFailureHandle(
                generation.CleanupRecoveryId, Guid.NewGuid(), Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(handle);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();

            Assert.That(generation.HasPendingCleanupConfirmation, Is.True);
            Assert.That(generation.CanAttemptCleanup, Is.True);
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim, Is.EqualTo(handle));
            Assert.That(generation.CanAttemptCleanup, Is.False);
            Assert.That(generation.TryBeginCleanupRecovery(), Is.False);

            generation.FinishCleanupConfirmationClaim(handle, completed: false);
            Assert.That(generation.HasPendingCleanupConfirmation, Is.True);
            Assert.That(generation.CanAttemptCleanup, Is.False);
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            Assert.That(generation.HasCleanupConfirmation(handle), Is.True);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.TryClaimCleanupConfirmation(out claim), Is.True);
            Assert.That(claim, Is.EqualTo(handle));
            generation.FinishCleanupConfirmationClaim(handle, completed: true);
            Assert.That(generation.HasPendingCleanupConfirmation, Is.False);
        }

        /// <summary>
        /// An unclaimed confirmation cannot pass cleanup after its resumption request fails.
        /// </summary>
        [Test]
        public void WithdrawnCleanupConfirmationOfferKeepsCleanupBlocked()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var handle = new NodeManagerCleanupFailureHandle(
                generation.CleanupRecoveryId, Guid.NewGuid(), Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(handle);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.WithdrawCleanupConfirmationOffer(handle);
            Assert.That(generation.TryClaimCleanupConfirmation(out _), Is.False);
            generation.EndCleanupRecovery();

            Assert.That(generation.HasPendingCleanupConfirmation, Is.True);
            Assert.That(generation.CanAttemptCleanup, Is.False);
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            Assert.That(generation.HasCleanupConfirmation(handle), Is.True);
            var later = new NodeManagerCleanupFailureHandle(
                generation.CleanupRecoveryId, handle.ParticipantId, Guid.NewGuid());
            generation.RememberCleanupConfirmation(later);
            Assert.That(generation.OfferCleanupConfirmation(later, otherFailures: false), Is.False);
            generation.EndCleanupRecovery();
            Assert.That(generation.HasCleanupConfirmation(handle), Is.True);
            Assert.That(generation.HasCleanupConfirmation(later), Is.False);
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim, Is.EqualTo(handle));
            generation.FinishCleanupConfirmationClaim(handle, completed: true);
        }

        /// <summary>
        /// A later recovery attempt retains an offered confirmation until its outcome is reconciled.
        /// </summary>
        [Test]
        public void NewRecoveryCannotWithdrawAnOfferedConfirmation()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var handle = new NodeManagerCleanupFailureHandle(
                generation.CleanupRecoveryId, Guid.NewGuid(), Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(handle);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            Assert.That(generation.HasCleanupConfirmation(handle), Is.True);
            Assert.That(generation.CanAttemptCleanup, Is.False);
            Assert.That(generation.TryClaimCleanupConfirmation(out _), Is.False);
            generation.EndCleanupRecovery();
            Assert.That(generation.HasCleanupConfirmation(handle), Is.True);
            Assert.That(generation.CanAttemptCleanup, Is.False);

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.CanAttemptCleanup, Is.True);
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim, Is.EqualTo(handle));
            generation.FinishCleanupConfirmationClaim(handle, completed: true);
            Assert.That(generation.HasPendingCleanupConfirmation, Is.False);
        }

        /// <summary>
        /// A newly confirmed failure can replace a suspended offer without losing its audited predecessor.
        /// </summary>
        [Test]
        public void NewConfirmedFailureCanSupersedeSuspendedOffer()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var participantId = Guid.NewGuid();
            var first = new NodeManagerCleanupFailureHandle(generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            var second = new NodeManagerCleanupFailureHandle(generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(first);
            Assert.That(generation.OfferCleanupConfirmation(first, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            Assert.That(generation.CanAttemptCleanup, Is.False);
            generation.RememberCleanupConfirmation(second);
            Assert.That(generation.OfferCleanupConfirmation(second, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.HasCleanupConfirmation(first), Is.False);
            Assert.That(generation.HasCleanupConfirmation(second), Is.True);
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim, Is.EqualTo(second));
            generation.FinishCleanupConfirmationClaim(second, completed: true);
            Assert.That(generation.HasPendingCleanupConfirmation, Is.False);
        }

        /// <summary>
        /// A new confirmation with another retained failure cannot release a suspended offer.
        /// </summary>
        [Test]
        public void RetainedFailuresKeepSuspendedConfirmationBlocked()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var participantId = Guid.NewGuid();
            var first = new NodeManagerCleanupFailureHandle(generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            var second = new NodeManagerCleanupFailureHandle(generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            var last = new NodeManagerCleanupFailureHandle(generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(first);
            Assert.That(generation.OfferCleanupConfirmation(first, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(second);
            Assert.That(generation.OfferCleanupConfirmation(second, otherFailures: true), Is.False);
            generation.EndCleanupRecovery();
            Assert.That(generation.HasCleanupConfirmation(first), Is.True);
            Assert.That(generation.HasCleanupConfirmation(second), Is.True);
            Assert.That(generation.CanAttemptCleanup, Is.False);

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(last);
            Assert.That(generation.OfferCleanupConfirmation(last, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.HasCleanupConfirmation(first), Is.False);
            Assert.That(generation.HasCleanupConfirmation(second), Is.False);
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim, Is.EqualTo(last));
            generation.FinishCleanupConfirmationClaim(last, completed: true);
        }

        /// <summary>
        /// Forgetting a suspended confirmation removes its stale offer as well as its evidence.
        /// </summary>
        [Test]
        public void ForgettingSuspendedConfirmationClearsItsOffer()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var handle = new NodeManagerCleanupFailureHandle(
                generation.CleanupRecoveryId, Guid.NewGuid(), Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(handle);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.ForgetCleanupConfirmation(handle);
            generation.EndCleanupRecovery();
            Assert.That(generation.HasPendingCleanupConfirmation, Is.False);
            Assert.That(generation.CanAttemptCleanup, Is.True);
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim.HasValue, Is.False);
        }

        /// <summary>
        /// A failed claimed cleanup needs reconciliation even if another failure is later confirmed.
        /// </summary>
        [Test]
        public void FailedCleanupClaimRequiresSeparateReconciliation()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var participantId = Guid.NewGuid();
            var first = new NodeManagerCleanupFailureHandle(generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            var second = new NodeManagerCleanupFailureHandle(generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(first);
            Assert.That(generation.OfferCleanupConfirmation(first, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim, Is.EqualTo(first));
            generation.FinishCleanupConfirmationClaim(first, completed: false);

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(second);
            Assert.That(generation.OfferCleanupConfirmation(second, otherFailures: false), Is.False);
            generation.EndCleanupRecovery();
            Assert.That(generation.HasCleanupConfirmation(first), Is.True);
            Assert.That(generation.HasCleanupConfirmation(second), Is.False);
            Assert.That(generation.CanAttemptCleanup, Is.False);

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            Assert.That(generation.OfferCleanupConfirmation(first, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.TryClaimCleanupConfirmation(out claim), Is.True);
            Assert.That(claim, Is.EqualTo(first));
            generation.FinishCleanupConfirmationClaim(first, completed: true);
            Assert.That(generation.HasPendingCleanupConfirmation, Is.False);
        }

        /// <summary>
        /// An attempt failure cannot leave a suspended offer eligible for another worker.
        /// </summary>
        [Test]
        public void FailedAttemptInvalidatesSuspendedOfferWithoutDroppingEvidence()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var handle = new NodeManagerCleanupFailureHandle(
                generation.CleanupRecoveryId, Guid.NewGuid(), Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(handle);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.InvalidateOfferedCleanupConfirmation();
            generation.EndCleanupRecovery();
            Assert.That(generation.HasCleanupConfirmation(handle), Is.True);
            Assert.That(generation.CanAttemptCleanup, Is.False);
            Assert.That(generation.TryClaimCleanupConfirmation(out _), Is.False);

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim, Is.EqualTo(handle));
            generation.FinishCleanupConfirmationClaim(handle, completed: true);
        }

        /// <summary>
        /// A deferred worker returns its confirmation without requiring another verification.
        /// </summary>
        [Test]
        public void DeferredCleanupReturnsItsConfirmationToTheScheduler()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var handle = new NodeManagerCleanupFailureHandle(
                generation.CleanupRecoveryId, Guid.NewGuid(), Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(handle);
            Assert.That(generation.OfferCleanupConfirmation(handle, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim, Is.EqualTo(handle));

            generation.FinishCleanupConfirmationClaim(handle, completed: false, allowRetry: true);
            Assert.That(generation.HasPendingCleanupConfirmation, Is.True);
            Assert.That(generation.CanAttemptCleanup, Is.True);
            Assert.That(generation.TryClaimCleanupConfirmation(out claim), Is.True);
            Assert.That(claim, Is.EqualTo(handle));
            generation.FinishCleanupConfirmationClaim(handle, completed: true);
            Assert.That(generation.HasPendingCleanupConfirmation, Is.False);
        }

        /// <summary>
        /// Audited confirmations wait for remaining failures without clearing uncertain confirmations.
        /// </summary>
        [Test]
        public void RemainingFailuresKeepCleanupBlockedUntilUncertainEvidenceIsReconciled()
        {
            NodeManagerGeneration generation = CreateGeneration();
            var participantId = Guid.NewGuid();
            var first = new NodeManagerCleanupFailureHandle(generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            var unknown = new NodeManagerCleanupFailureHandle(
                generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            var last = new NodeManagerCleanupFailureHandle(generation.CleanupRecoveryId, participantId, Guid.NewGuid());
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(first);
            Assert.That(generation.OfferCleanupConfirmation(first, otherFailures: true), Is.False);
            generation.EndCleanupRecovery();
            Assert.That(generation.CanAttemptCleanup, Is.False);
            Assert.That(generation.TryClaimCleanupConfirmation(out _), Is.False);

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(unknown);
            generation.EndCleanupRecovery();
            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            generation.RememberCleanupConfirmation(last);
            Assert.That(generation.OfferCleanupConfirmation(last, otherFailures: false), Is.False);
            Assert.That(generation.HasCleanupConfirmation(first), Is.False);
            Assert.That(generation.HasCleanupConfirmation(last), Is.False);
            Assert.That(generation.HasCleanupConfirmation(unknown), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.CanAttemptCleanup, Is.False);

            Assert.That(generation.TryBeginCleanupRecovery(), Is.True);
            Assert.That(generation.OfferCleanupConfirmation(unknown, otherFailures: false), Is.True);
            generation.EndCleanupRecovery();
            Assert.That(generation.TryClaimCleanupConfirmation(out NodeManagerCleanupFailureHandle? claim), Is.True);
            Assert.That(claim, Is.EqualTo(unknown));
            generation.FinishCleanupConfirmationClaim(unknown, completed: true);
            Assert.That(generation.HasPendingCleanupConfirmation, Is.False);
        }

        /// <summary>
        /// Unpublishing an old generation cannot clear its replacement from the shared slot.
        /// </summary>
        [Test]
        public void StaleUnpublishDoesNotWithdrawReplacement()
        {
            var slot = new NodeManagerSlot();
            IAsyncNodeManager originalManager = CreateNodeManager().Object;
            IAsyncNodeManager replacementManager = CreateNodeManager().Object;
            var original = new NodeManagerGeneration(slot, 1, originalManager, NodeManagerGenerationState.Live);
            var replacement = new NodeManagerGeneration(slot, 2, replacementManager, NodeManagerGenerationState.Live);

            Assert.That(slot.TryGetCurrent(out _), Is.False);
            slot.Publish(original);
            Assert.That(slot.TryGetCurrent(out NodeManagerSlotSnapshot captured), Is.True);

            slot.Publish(replacement);
            slot.Unpublish(original);

            Assert.That(slot.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(current.Slot, Is.SameAs(slot));
                Assert.That(current.Generation, Is.EqualTo(2));
                Assert.That(current.NodeManager, Is.SameAs(replacementManager));
                Assert.That(captured.Slot, Is.SameAs(slot));
                Assert.That(captured.Generation, Is.EqualTo(1));
                Assert.That(captured.NodeManager, Is.SameAs(originalManager));
            }

            slot.Unpublish(replacement);
            slot.Unpublish(original);
            Assert.That(slot.TryGetCurrent(out _), Is.False);
        }

        /// <summary>
        /// A generation token follows the assigned slot identifier and distinguishes other generations.
        /// </summary>
        [Test]
        public void GenerationReferenceTracksAssignedSlotAndExactGeneration()
        {
            var slot = new NodeManagerSlot();
            var otherSlot = new NodeManagerSlot();
            var original = new NodeManagerGeneration(
                slot, 1, CreateNodeManager().Object, NodeManagerGenerationState.Live);
            var replacement = new NodeManagerGeneration(
                slot, 2, CreateNodeManager().Object, NodeManagerGenerationState.Live);
            var sameNumberCandidate = new NodeManagerGeneration(
                slot, 1, original.NodeManager, NodeManagerGenerationState.Prepared);
            var unrelated = new NodeManagerGeneration(
                otherSlot, 1, CreateNodeManager().Object, NodeManagerGenerationState.Live);
            NodeManagerGenerationReference reference = original.Reference;
            Guid initialId = slot.Id;
            var registrationId = Guid.Parse("36df9618-23ff-44aa-bdcb-72fcaa291f6e");
            var ignoredId = Guid.Parse("5d539f6b-d940-4db4-b4b2-95e42fc43a45");
            otherSlot.SetRegistrationId(ignoredId);

            Assert.That(reference.SlotId, Is.EqualTo(initialId));
            slot.SetRegistrationId(registrationId);
            slot.SetRegistrationId(ignoredId);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(slot.Id, Is.EqualTo(registrationId));
                Assert.That(reference.SlotId, Is.EqualTo(registrationId));
                Assert.That(reference.Number, Is.EqualTo(1));
                Assert.That(reference.Identifies(original), Is.True);
                Assert.That(reference.Identifies(replacement), Is.False);
                Assert.That(reference.Identifies(sameNumberCandidate), Is.False);
                Assert.That(sameNumberCandidate.Reference.Identifies(original), Is.False);
                Assert.That(reference.Identifies(unrelated), Is.False);
                Assert.That(reference.TryGetGeneration(out NodeManagerGeneration? resolved), Is.True);
                Assert.That(resolved, Is.SameAs(original));
            }
        }

        /// <summary>
        /// A retained slot and generation token do not own an unpublished generation or its manager.
        /// </summary>
        [Test]
        public void UnpublishedGenerationReferenceDoesNotRetainManager()
        {
            (
                NodeManagerSlot slot,
                NodeManagerGenerationReference reference,
                WeakReference<IAsyncNodeManager> manager,
                WeakReference<NodeManagerGeneration> generation) = CreateUnpublishedGenerationReference();

            CollectGenerationTargets();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(slot.TryGetCurrent(out _), Is.False);
                Assert.That(reference.SlotId, Is.EqualTo(slot.Id));
                Assert.That(reference.Number, Is.EqualTo(1));
                Assert.That(reference.TryGetGeneration(out _), Is.False);
                Assert.That(generation.TryGetTarget(out _), Is.False);
                Assert.That(manager.TryGetTarget(out _), Is.False);
            }
            GC.KeepAlive(slot);
            GC.KeepAlive(reference);
        }

        /// <summary>
        /// A captured slot snapshot retains the manager, but not the generation, after unpublication.
        /// </summary>
        [Test]
        public void CapturedSlotSnapshotRetainsManagerAfterUnpublication()
        {
            (
                NodeManagerSlotSnapshot snapshot,
                WeakReference<IAsyncNodeManager> manager,
                WeakReference<NodeManagerGeneration> generation) = CaptureUnpublishedSlotSnapshot();

            CollectGenerationTargets();

            Assert.That(manager.TryGetTarget(out IAsyncNodeManager? retained), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshot.Slot.TryGetCurrent(out _), Is.False);
                Assert.That(snapshot.Generation, Is.EqualTo(1));
                Assert.That(snapshot.NodeManager, Is.SameAs(retained));
                Assert.That(generation.TryGetTarget(out _), Is.False);
            }
            GC.KeepAlive(snapshot);
        }

        /// <summary>
        /// The registry does not retain a manager or its generation after its last owner is released.
        /// </summary>
        [Test]
        public void IdentityCachesDoNotRetainUnownedManagers()
        {
            var registry = new NodeManagerGenerationRegistry();
            (
                WeakReference<IAsyncNodeManager> manager,
                WeakReference<NodeManagerGeneration> generation) = CreateCollectibleIdentity(registry);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Assert.That(manager.TryGetTarget(out _), Is.False);
            Assert.That(generation.TryGetTarget(out _), Is.False);
            GC.KeepAlive(registry);
        }

        /// <summary>
        /// Ends the manager owner's stack frame before checking weak identity cache ownership.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (
            WeakReference<IAsyncNodeManager> Manager,
            WeakReference<NodeManagerGeneration> Generation) CreateCollectibleIdentity(
            NodeManagerGenerationRegistry registry)
        {
            IAsyncNodeManager manager = Mock.Of<IAsyncNodeManager>();
            NodeManagerGeneration generation = registry.GetOrCreate(manager);
            return (new(manager), new(generation));
        }

        /// <summary>
        /// Returns a slot and token after removing their published generation.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (
            NodeManagerSlot Slot,
            NodeManagerGenerationReference Reference,
            WeakReference<IAsyncNodeManager> Manager,
            WeakReference<NodeManagerGeneration> Generation) CreateUnpublishedGenerationReference()
        {
            var slot = new NodeManagerSlot();
            IAsyncNodeManager manager = CreateNodeManager().Object;
            var generation = new NodeManagerGeneration(slot, 1, manager, NodeManagerGenerationState.Live);
            slot.Publish(generation);
            slot.Unpublish(generation);
            return (slot, generation.Reference, new(manager), new(generation));
        }

        /// <summary>
        /// Captures a slot snapshot before removing its published generation.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (
            NodeManagerSlotSnapshot Snapshot,
            WeakReference<IAsyncNodeManager> Manager,
            WeakReference<NodeManagerGeneration> Generation) CaptureUnpublishedSlotSnapshot()
        {
            var slot = new NodeManagerSlot();
            IAsyncNodeManager manager = CreateNodeManager().Object;
            var generation = new NodeManagerGeneration(slot, 1, manager, NodeManagerGenerationState.Live);
            slot.Publish(generation);
            Assert.That(slot.TryGetCurrent(out NodeManagerSlotSnapshot snapshot), Is.True);
            slot.Unpublish(generation);
            return (snapshot, new(manager), new(generation));
        }

        /// <summary>
        /// Collects generation targets after their construction frames have returned.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CollectGenerationTargets()
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
        }

        /// <summary>
        /// Creates an isolated generation in the requested initial state.
        /// </summary>
        private static NodeManagerGeneration CreateGeneration(
            NodeManagerGenerationState state = NodeManagerGenerationState.Live)
        {
            return new NodeManagerGeneration(
                new NodeManagerSlot(),
                1,
                CreateNodeManager().Object,
                state);
        }

        /// <summary>
        /// Creates a strict manager mock for server-free generation checks.
        /// </summary>
        private static Mock<IAsyncNodeManager> CreateNodeManager()
        {
            var manager = new Mock<IAsyncNodeManager>(MockBehavior.Strict);
            return manager;
        }
    }
}
