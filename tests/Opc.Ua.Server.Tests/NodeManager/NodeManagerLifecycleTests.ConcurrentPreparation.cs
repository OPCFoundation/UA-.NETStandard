// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.RuntimeNodeSet;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Prepared changes on disjoint NodeManagers commit after each other; overlapping changes are rejected with a
    /// retryable <see cref="NodeManagerLifecycleConflictException"/> before the decision.
    /// </summary>
    public sealed partial class NodeManagerLifecycleTests
    {
        /// <summary>
        /// A reload prepared before a reload of another manager publishes is rebased and commits.
        /// </summary>
        [Test]
        public async Task PreparedReloadCommitsAfterDisjointReloadPublishesAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            NodeManagerSlot first = await AddRuntimeManagerAsync(
                lifecycle, kModelNamespaceUri, kFirstRegistrationValue, timeout.Token).ConfigureAwait(false);
            NodeManagerSlot second = await AddRuntimeManagerAsync(
                lifecycle, kSecondModelNamespaceUri, kSecondRegistrationValue, timeout.Token).ConfigureAwait(false);

            await using IPreparedChanges prepared = await lifecycle.PrepareAsync(
                [LifecycleChange.Reload(first, RuntimeFactory(kModelNamespaceUri, 303))], timeout.Token)
                .ConfigureAwait(false);
            LifecycleResult intervening = await lifecycle.ApplyAsync(
                [LifecycleChange.Reload(second, RuntimeFactory(kSecondModelNamespaceUri, 404))], timeout.Token)
                .ConfigureAwait(false);
            int decisions = 0;
            LifecycleResult committed = await prepared.CommitAsync(_ =>
            {
                decisions++;
                return default;
            }, timeout.Token).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(decisions, Is.EqualTo(1));
                Assert.That(prepared.IsCommitted, Is.True);
                Assert.That(committed.Revision, Is.GreaterThan(intervening.Revision));
                Assert.That(first.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
                Assert.That(current.Generation, Is.EqualTo(2));
                Assert.That(second.TryGetCurrent(out NodeManagerSlotSnapshot other), Is.True);
                Assert.That(other.Generation, Is.EqualTo(2));
            }
            await AssertReadinessValueAsync(kModelNamespaceUri, 303).ConfigureAwait(false);
            await AssertReadinessValueAsync(kSecondModelNamespaceUri, 404).ConfigureAwait(false);
        }

        /// <summary>
        /// An addition of a new namespace prepared before an unrelated reload publishes is rebased and commits.
        /// </summary>
        [Test]
        public async Task PreparedAdditionCommitsAfterDisjointReloadPublishesAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            NodeManagerSlot first = await AddRuntimeManagerAsync(
                lifecycle, kModelNamespaceUri, kFirstRegistrationValue, timeout.Token).ConfigureAwait(false);

            await using IPreparedChanges prepared = await lifecycle.PrepareAsync(
                [LifecycleChange.Add(RuntimeFactory(kSecondModelNamespaceUri, kSecondRegistrationValue))],
                timeout.Token).ConfigureAwait(false);
            await lifecycle.ApplyAsync(
                [LifecycleChange.Reload(first, RuntimeFactory(kModelNamespaceUri, 303))], timeout.Token)
                .ConfigureAwait(false);
            LifecycleResult committed = await prepared.CommitAsync(cancellationToken: timeout.Token)
                .ConfigureAwait(false);

            Assert.That(committed.Registrations.Count, Is.EqualTo(1));
            await AssertReadinessValueAsync(kModelNamespaceUri, 303).ConfigureAwait(false);
            await AssertReadinessValueAsync(kSecondModelNamespaceUri, kSecondRegistrationValue).ConfigureAwait(false);
        }

        /// <summary>
        /// Two reloads prepared for the same slot overlap: the second commit is a retryable conflict that publishes
        /// nothing, and preparing it again succeeds.
        /// </summary>
        [Test]
        public async Task OverlappingReloadOfSameSlotIsRetryableConflictAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            NodeManagerSlot slot = await AddRuntimeManagerAsync(
                lifecycle, kModelNamespaceUri, kFirstRegistrationValue, timeout.Token).ConfigureAwait(false);

            await using IPreparedChanges stale = await lifecycle.PrepareAsync(
                [LifecycleChange.Reload(slot, RuntimeFactory(kModelNamespaceUri, 303))], timeout.Token)
                .ConfigureAwait(false);
            await lifecycle.ApplyAsync(
                [LifecycleChange.Reload(slot, RuntimeFactory(kModelNamespaceUri, 505))], timeout.Token)
                .ConfigureAwait(false);
            int decisions = 0;
            await Assert.ThatAsync(async () => await stale.CommitAsync(_ =>
            {
                decisions++;
                return default;
            }, timeout.Token).ConfigureAwait(false), Throws.InstanceOf<NodeManagerLifecycleConflictException>())
                .ConfigureAwait(false);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(decisions, Is.Zero);
                Assert.That(stale.IsCommitted, Is.False);
            }
            await AssertReadinessValueAsync(kModelNamespaceUri, 505).ConfigureAwait(false);

            await lifecycle.ApplyAsync(
                [LifecycleChange.Reload(slot, RuntimeFactory(kModelNamespaceUri, 303))], timeout.Token)
                .ConfigureAwait(false);
            await AssertReadinessValueAsync(kModelNamespaceUri, 303).ConfigureAwait(false);
        }

        /// <summary>
        /// Two additions that append different namespaces at the same index overlap: the second commit is a
        /// retryable conflict that publishes nothing, and preparing it again succeeds.
        /// </summary>
        [Test]
        public async Task OverlappingNamespaceAdditionIsRetryableConflictAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            int namespaceCount = m_server.CurrentInstance.NamespaceUris.Count;

            await using IPreparedChanges stale = await lifecycle.PrepareAsync(
                [LifecycleChange.Add(RuntimeFactory(kModelNamespaceUri, kFirstRegistrationValue))], timeout.Token)
                .ConfigureAwait(false);
            await AddRuntimeManagerAsync(
                lifecycle, kSecondModelNamespaceUri, kSecondRegistrationValue, timeout.Token).ConfigureAwait(false);
            await Assert.ThatAsync(
                async () => await stale.CommitAsync(cancellationToken: timeout.Token).ConfigureAwait(false),
                Throws.InstanceOf<NodeManagerLifecycleConflictException>()).ConfigureAwait(false);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(stale.IsCommitted, Is.False);
                Assert.That(m_server.CurrentInstance.NamespaceUris.GetIndex(kModelNamespaceUri), Is.LessThan(0));
                Assert.That(
                    m_server.CurrentInstance.NamespaceUris.GetIndex(kSecondModelNamespaceUri),
                    Is.EqualTo(namespaceCount));
            }

            await AddRuntimeManagerAsync(
                lifecycle, kModelNamespaceUri, kFirstRegistrationValue, timeout.Token).ConfigureAwait(false);
            await AssertReadinessValueAsync(kModelNamespaceUri, kFirstRegistrationValue).ConfigureAwait(false);
            await AssertReadinessValueAsync(kSecondModelNamespaceUri, kSecondRegistrationValue).ConfigureAwait(false);
        }

        /// <summary>
        /// Concurrent reloads of disjoint managers all commit.
        /// </summary>
        [Test]
        public async Task ConcurrentReloadsOfDisjointManagersAllCommitAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            NodeManagerSlot first = await AddRuntimeManagerAsync(
                lifecycle, kModelNamespaceUri, kFirstRegistrationValue, timeout.Token).ConfigureAwait(false);
            NodeManagerSlot second = await AddRuntimeManagerAsync(
                lifecycle, kSecondModelNamespaceUri, kSecondRegistrationValue, timeout.Token).ConfigureAwait(false);
            const int rounds = 8;

            await Task.WhenAll(
                ReloadAsync(first, kModelNamespaceUri, 1000),
                ReloadAsync(second, kSecondModelNamespaceUri, 2000)).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
                Assert.That(current.Generation, Is.EqualTo(rounds + 1));
                Assert.That(second.TryGetCurrent(out NodeManagerSlotSnapshot other), Is.True);
                Assert.That(other.Generation, Is.EqualTo(rounds + 1));
            }
            await AssertReadinessValueAsync(kModelNamespaceUri, 1000 + rounds - 1).ConfigureAwait(false);
            await AssertReadinessValueAsync(kSecondModelNamespaceUri, 2000 + rounds - 1).ConfigureAwait(false);

            async Task ReloadAsync(NodeManagerSlot slot, string namespaceUri, int baseValue)
            {
                for (int round = 0; round < rounds; round++)
                {
                    await using IPreparedChanges prepared = await lifecycle.PrepareAsync(
                        [LifecycleChange.Reload(slot, RuntimeFactory(namespaceUri, baseValue + round))],
                        timeout.Token).ConfigureAwait(false);
                    await Task.Yield();
                    await prepared.CommitAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// A batch whose reference discovery keeps losing to commits of other managers is not starved: once it
        /// was rebased it holds the rebase priority, later commits wait until it published, and it commits.
        /// </summary>
        [Test]
        public async Task RebasedBatchIsNotStarvedByDisjointCommitsAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            var host = (NodeManagerLifecycle)lifecycle;
            using var probeEntered = new SemaphoreSlim(0);
            using var probeReleased = new SemaphoreSlim(0);
            bool blocking = false;
            NodeId blockedSource = NodeId.Null;
            (IPreparedChanges starved, NodeManagerSlot other, blockedSource) =
                await PrepareStarvedBatchAsync(ProbeAsync, timeout.Token).ConfigureAwait(false);
            await using IPreparedChanges scope = starved;

            // Every discovery of the batch that runs without the priority is overtaken by a disjoint reload, which
            // without the priority exhausts the rebase attempts. The reload started while the batch holds the
            // priority must wait for it.
            blocking = true;
            Task<LifecycleResult> pending = starved.CommitAsync(cancellationToken: timeout.Token).AsTask();
            int interventions = 0;
            Task<LifecycleResult>? gated = null;
            while (true)
            {
                Task entered = probeEntered.WaitAsync(timeout.Token);
                if (await Task.WhenAny(entered, pending).ConfigureAwait(false) == pending)
                {
                    break;
                }
                if (host.IsRebasePriorityHeld)
                {
                    blocking = false;
                    gated = lifecycle.ApplyAsync(
                        [LifecycleChange.Reload(other, RuntimeFactory(kSecondModelNamespaceUri, 2999))],
                        timeout.Token).AsTask();
                    Assert.That(gated.IsCompleted, Is.False);
                }
                else
                {
                    interventions++;
                    await lifecycle.ApplyAsync(
                        [LifecycleChange.Reload(other, RuntimeFactory(kSecondModelNamespaceUri, 2000 + interventions))],
                        timeout.Token).ConfigureAwait(false);
                }
                probeReleased.Release();
            }
            LifecycleResult committed = await pending.ConfigureAwait(false);
            LifecycleResult later = await RequireLifecycleValue(gated).WaitAsync(timeout.Token).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(starved.IsCommitted, Is.True);
                Assert.That(interventions, Is.InRange(1, 7));
                Assert.That(later.Revision, Is.GreaterThan(committed.Revision));
                Assert.That(host.IsRebasePriorityHeld, Is.False);
                Assert.That(other.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
                Assert.That(current.Generation, Is.EqualTo(interventions + 2));
            }
            await AssertReadinessValueAsync(kSecondModelNamespaceUri, 2999).ConfigureAwait(false);

            // Only the starved batch contributes a reference to the blocked source, so only its discovery waits.
            async ValueTask<NodeHandle?> ProbeAsync(NodeId nodeId, CancellationToken token)
            {
                if (blocking && nodeId.Equals(blockedSource))
                {
                    probeEntered.Release();
                    await probeReleased.WaitAsync(token).ConfigureAwait(false);
                }
                return null;
            }
        }

        /// <summary>
        /// An owner lookup in the discovery of the batch that holds the rebase priority can await a commit of its
        /// own: that commit does not wait for the priority its caller holds, and both commit.
        /// </summary>
        [Test]
        public async Task CommitAwaitedByPriorityHolderDiscoveryDoesNotWaitForPriorityAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            var host = (NodeManagerLifecycle)lifecycle;
            using var probeEntered = new SemaphoreSlim(0);
            using var probeReleased = new SemaphoreSlim(0);
            bool blocking = false;
            NodeId blockedSource = NodeId.Null;
            NodeManagerSlot? other = null;
            LifecycleResult? nested = null;
            (IPreparedChanges starved, other, blockedSource) =
                await PrepareStarvedBatchAsync(ProbeAsync, timeout.Token).ConfigureAwait(false);
            await using IPreparedChanges scope = starved;

            // The first discovery is overtaken by a disjoint reload, so the batch is rebased and takes the
            // priority. Its next owner lookup awaits a reload of its own.
            blocking = true;
            Task<LifecycleResult> pending = starved.CommitAsync(cancellationToken: timeout.Token).AsTask();
            Task entered = probeEntered.WaitAsync(timeout.Token);
            Assert.That(await Task.WhenAny(entered, pending).ConfigureAwait(false), Is.SameAs(entered));
            await lifecycle.ApplyAsync(
                [LifecycleChange.Reload(other, RuntimeFactory(kSecondModelNamespaceUri, 2001))],
                timeout.Token).ConfigureAwait(false);
            probeReleased.Release();
            LifecycleResult committed = await pending.ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(starved.IsCommitted, Is.True);
                LifecycleResult awaited = RequireLifecycleValue(nested);
                Assert.That(committed.Revision, Is.GreaterThan(awaited.Revision));
                Assert.That(host.IsRebasePriorityHeld, Is.False);
                Assert.That(other.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
                Assert.That(current.Generation, Is.EqualTo(3));
            }
            await AssertReadinessValueAsync(kSecondModelNamespaceUri, 2002).ConfigureAwait(false);

            async ValueTask<NodeHandle?> ProbeAsync(NodeId nodeId, CancellationToken token)
            {
                if (!blocking || !nodeId.Equals(blockedSource))
                {
                    return null;
                }
                if (!host.IsRebasePriorityHeld)
                {
                    probeEntered.Release();
                    await probeReleased.WaitAsync(token).ConfigureAwait(false);
                    return null;
                }
                blocking = false;
                NodeManagerSlot reloaded = RequireLifecycleValue(other);
                nested = await lifecycle.ApplyAsync(
                    [LifecycleChange.Reload(reloaded, RuntimeFactory(kSecondModelNamespaceUri, 2002))],
                    token).ConfigureAwait(false);
                return null;
            }
        }

        /// <summary>
        /// When the priority holder of one server awaits a priority holder of another server whose discovery awaits
        /// a commit on the first, that commit runs inside a holder's discovery and bypasses the first server's
        /// priority, and all of them commit.
        /// </summary>
        [Test]
        public async Task CommitChainAcrossServersDoesNotWaitForItsOwnPriorityAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await WithOtherServerAsync(async otherServer =>
            {
                var first = (NodeManagerLifecycle)m_server.NodeManagerLifecycle;
                var second = (NodeManagerLifecycle)otherServer.NodeManagerLifecycle;
                NodeId firstSource = NodeId.Null;
                NodeId secondSource = NodeId.Null;
                NodeManagerSlot? firstOther = null;
                NodeManagerSlot? secondOther = null;
                IPreparedChanges? secondStarved = null;
                bool firstDone = false;
                bool secondDone = false;
                LifecycleResult? secondCommitted = null;
                LifecycleResult? innermost = null;
                (IPreparedChanges firstStarved, firstOther, firstSource) = await PrepareStarvedBatchAsync(
                    FirstProbeAsync, timeout.Token).ConfigureAwait(false);
                await using IPreparedChanges firstScope = firstStarved;
                (secondStarved, secondOther, secondSource) = await PrepareStarvedBatchAsync(
                    SecondProbeAsync, timeout.Token, otherServer).ConfigureAwait(false);
                await using IPreparedChanges secondScope = secondStarved;

                LifecycleResult committed = await firstStarved.CommitAsync(cancellationToken: timeout.Token)
                    .ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(firstStarved.IsCommitted, Is.True);
                    Assert.That(secondStarved.IsCommitted, Is.True);
                    Assert.That(RequireLifecycleValue(secondCommitted), Is.Not.Null);
                    Assert.That(committed.Revision, Is.GreaterThan(RequireLifecycleValue(innermost).Revision));
                    Assert.That(first.IsRebasePriorityHeld, Is.False);
                    Assert.That(second.IsRebasePriorityHeld, Is.False);
                    Assert.That(firstOther.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
                    Assert.That(current.Generation, Is.EqualTo(3));
                    Assert.That(secondOther.TryGetCurrent(out NodeManagerSlotSnapshot other), Is.True);
                    Assert.That(other.Generation, Is.EqualTo(2));
                }

                // Unprioritized lookups are overtaken by a reload of their own server, so both batches are rebased
                // and take their priority. The first holder then awaits the second batch, whose holder awaits a
                // reload on the first server.
                async ValueTask<NodeHandle?> FirstProbeAsync(NodeId nodeId, CancellationToken token)
                {
                    if (firstDone || !nodeId.Equals(firstSource))
                    {
                        return null;
                    }
                    if (!first.IsRebasePriorityHeld)
                    {
                        await first.ApplyAsync(
                            [LifecycleChange.Reload(RequireLifecycleValue(firstOther),
                                RuntimeFactory(kSecondModelNamespaceUri, 2001))],
                            token).ConfigureAwait(false);
                        return null;
                    }
                    firstDone = true;
                    secondCommitted = await RequireLifecycleValue(secondStarved)
                        .CommitAsync(cancellationToken: token).ConfigureAwait(false);
                    return null;
                }

                async ValueTask<NodeHandle?> SecondProbeAsync(NodeId nodeId, CancellationToken token)
                {
                    if (secondDone || !nodeId.Equals(secondSource))
                    {
                        return null;
                    }
                    if (!second.IsRebasePriorityHeld)
                    {
                        await second.ApplyAsync(
                            [LifecycleChange.Reload(RequireLifecycleValue(secondOther),
                                RuntimeFactory(kSecondModelNamespaceUri, 3001))],
                            token).ConfigureAwait(false);
                        return null;
                    }
                    secondDone = true;
                    innermost = await first.ApplyAsync(
                        [LifecycleChange.Reload(RequireLifecycleValue(firstOther),
                            RuntimeFactory(kSecondModelNamespaceUri, 2002))],
                        token).ConfigureAwait(false);
                    return null;
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Priority holders of two servers on independent flows whose discoveries each await a commit on the other
        /// server do not deadlock: those commits run inside a holder's discovery, so they never wait for a priority,
        /// and both batches commit.
        /// </summary>
        [Test]
        public async Task ReciprocalCommitsOfPriorityHoldersAcrossServersDoNotDeadlockAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await WithOtherServerAsync(async otherServer =>
            {
                var first = (NodeManagerLifecycle)m_server.NodeManagerLifecycle;
                var second = (NodeManagerLifecycle)otherServer.NodeManagerLifecycle;
                var firstHeld = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var secondHeld = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                NodeId firstSource = NodeId.Null;
                NodeId secondSource = NodeId.Null;
                NodeManagerSlot? firstOther = null;
                NodeManagerSlot? secondOther = null;
                bool firstDone = false;
                bool secondDone = false;
                LifecycleResult? intoFirst = null;
                LifecycleResult? intoSecond = null;
                (IPreparedChanges firstStarved, firstOther, firstSource) = await PrepareStarvedBatchAsync(
                    FirstProbeAsync, timeout.Token).ConfigureAwait(false);
                await using IPreparedChanges firstScope = firstStarved;
                (IPreparedChanges secondStarved, secondOther, secondSource) = await PrepareStarvedBatchAsync(
                    SecondProbeAsync, timeout.Token, otherServer).ConfigureAwait(false);
                await using IPreparedChanges secondScope = secondStarved;

                // The batches commit on independent flows; each holder waits until the other holds its priority
                // before it awaits a commit on the other server.
                Task<LifecycleResult> firstPending = Task.Run(
                    () => firstStarved.CommitAsync(cancellationToken: timeout.Token).AsTask(), timeout.Token);
                Task<LifecycleResult> secondPending = Task.Run(
                    () => secondStarved.CommitAsync(cancellationToken: timeout.Token).AsTask(), timeout.Token);
                LifecycleResult[] committed = await Task.WhenAll(firstPending, secondPending)
                    .WaitAsync(timeout.Token).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(firstStarved.IsCommitted, Is.True);
                    Assert.That(secondStarved.IsCommitted, Is.True);
                    Assert.That(committed, Has.Length.EqualTo(2));
                    Assert.That(RequireLifecycleValue(intoFirst), Is.Not.Null);
                    Assert.That(RequireLifecycleValue(intoSecond), Is.Not.Null);
                    Assert.That(first.IsRebasePriorityHeld, Is.False);
                    Assert.That(second.IsRebasePriorityHeld, Is.False);
                    Assert.That(firstOther.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
                    Assert.That(current.Generation, Is.EqualTo(3));
                    Assert.That(secondOther.TryGetCurrent(out NodeManagerSlotSnapshot other), Is.True);
                    Assert.That(other.Generation, Is.EqualTo(3));
                }

                async ValueTask<NodeHandle?> FirstProbeAsync(NodeId nodeId, CancellationToken token)
                {
                    if (firstDone || !nodeId.Equals(firstSource))
                    {
                        return null;
                    }
                    if (!first.IsRebasePriorityHeld)
                    {
                        await first.ApplyAsync(
                            [LifecycleChange.Reload(RequireLifecycleValue(firstOther),
                                RuntimeFactory(kSecondModelNamespaceUri, 2001))],
                            token).ConfigureAwait(false);
                        return null;
                    }
                    firstDone = true;
                    firstHeld.TrySetResult(true);
                    await secondHeld.Task.WaitAsync(token).ConfigureAwait(false);
                    intoSecond = await second.ApplyAsync(
                        [LifecycleChange.Reload(RequireLifecycleValue(secondOther),
                            RuntimeFactory(kSecondModelNamespaceUri, 3002))],
                        token).ConfigureAwait(false);
                    return null;
                }

                async ValueTask<NodeHandle?> SecondProbeAsync(NodeId nodeId, CancellationToken token)
                {
                    if (secondDone || !nodeId.Equals(secondSource))
                    {
                        return null;
                    }
                    if (!second.IsRebasePriorityHeld)
                    {
                        await second.ApplyAsync(
                            [LifecycleChange.Reload(RequireLifecycleValue(secondOther),
                                RuntimeFactory(kSecondModelNamespaceUri, 3001))],
                            token).ConfigureAwait(false);
                        return null;
                    }
                    secondDone = true;
                    secondHeld.TrySetResult(true);
                    await firstHeld.Task.WaitAsync(token).ConfigureAwait(false);
                    intoFirst = await first.ApplyAsync(
                        [LifecycleChange.Reload(RequireLifecycleValue(firstOther),
                            RuntimeFactory(kSecondModelNamespaceUri, 2002))],
                        token).ConfigureAwait(false);
                    return null;
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Work captured in a priority holder's discovery and resumed after that discovery ended no longer runs
        /// inside it: a commit started from it waits for a later holder of the priority.
        /// </summary>
        [Test]
        public async Task WorkCapturedInHolderDiscoveryWaitsForLaterHolderAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await WithOtherServerAsync(async otherServer =>
            {
                var first = (NodeManagerLifecycle)m_server.NodeManagerLifecycle;
                var second = (NodeManagerLifecycle)otherServer.NodeManagerLifecycle;
                using var probeEntered = new SemaphoreSlim(0);
                using var probeReleased = new SemaphoreSlim(0);
                NodeId firstSource = NodeId.Null;
                NodeId secondSource = NodeId.Null;
                NodeManagerSlot? firstOther = null;
                NodeManagerSlot? secondOther = null;
                bool firstDone = false;
                bool secondDone = false;
                bool insideWhileHeld = false;
                ExecutionContext? captured = null;
                (IPreparedChanges firstStarved, firstOther, firstSource) = await PrepareStarvedBatchAsync(
                    FirstProbeAsync, timeout.Token).ConfigureAwait(false);
                await using IPreparedChanges firstScope = firstStarved;
                (IPreparedChanges secondStarved, secondOther, secondSource) = await PrepareStarvedBatchAsync(
                    SecondProbeAsync, timeout.Token, otherServer).ConfigureAwait(false);
                await using IPreparedChanges secondScope = secondStarved;

                await firstStarved.CommitAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                ExecutionContext context = RequireLifecycleValue(captured);
                bool insideAfter = true;
                ExecutionContext.Run(
                    context.CreateCopy(), _ => insideAfter = NodeManagerLifecycle.IsInsideRebasePriorityDiscovery, null);

                // The second batch holds its priority and is blocked in its discovery. A commit resumed from the
                // captured context must wait for it.
                Task<LifecycleResult> pending = secondStarved.CommitAsync(cancellationToken: timeout.Token).AsTask();
                await probeEntered.WaitAsync(timeout.Token).ConfigureAwait(false);
                Task<LifecycleResult>? resumed = null;
                ExecutionContext.Run(
                    context.CreateCopy(),
                    _ => resumed = second.ApplyAsync(
                        [LifecycleChange.Reload(RequireLifecycleValue(secondOther),
                            RuntimeFactory(kSecondModelNamespaceUri, 3999))],
                        timeout.Token).AsTask(),
                    null);
                Task<LifecycleResult> resumedCommit = RequireLifecycleValue(resumed);
                Task finished = await Task.WhenAny(
                    resumedCommit, Task.Delay(TimeSpan.FromSeconds(1), timeout.Token)).ConfigureAwait(false);
                bool bypassed = ReferenceEquals(finished, resumedCommit);
                probeReleased.Release();
                LifecycleResult committed = await pending.WaitAsync(timeout.Token).ConfigureAwait(false);
                LifecycleResult later = await resumedCommit.WaitAsync(timeout.Token).ConfigureAwait(false);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(insideWhileHeld, Is.True);
                    Assert.That(insideAfter, Is.False);
                    Assert.That(bypassed, Is.False, "Captured work must not bypass a later priority holder.");
                    Assert.That(later.Revision, Is.GreaterThan(committed.Revision));
                    Assert.That(second.IsRebasePriorityHeld, Is.False);
                }

                async ValueTask<NodeHandle?> FirstProbeAsync(NodeId nodeId, CancellationToken token)
                {
                    if (firstDone || !nodeId.Equals(firstSource))
                    {
                        return null;
                    }
                    if (!first.IsRebasePriorityHeld)
                    {
                        await first.ApplyAsync(
                            [LifecycleChange.Reload(RequireLifecycleValue(firstOther),
                                RuntimeFactory(kSecondModelNamespaceUri, 2001))],
                            token).ConfigureAwait(false);
                        return null;
                    }
                    firstDone = true;
                    insideWhileHeld = NodeManagerLifecycle.IsInsideRebasePriorityDiscovery;
                    captured = ExecutionContext.Capture();
                    return null;
                }

                async ValueTask<NodeHandle?> SecondProbeAsync(NodeId nodeId, CancellationToken token)
                {
                    if (secondDone || !nodeId.Equals(secondSource))
                    {
                        return null;
                    }
                    if (!second.IsRebasePriorityHeld)
                    {
                        await second.ApplyAsync(
                            [LifecycleChange.Reload(RequireLifecycleValue(secondOther),
                                RuntimeFactory(kSecondModelNamespaceUri, 3001))],
                            token).ConfigureAwait(false);
                        return null;
                    }
                    secondDone = true;
                    probeEntered.Release();
                    await probeReleased.WaitAsync(token).ConfigureAwait(false);
                    return null;
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Starts a second lifecycle test server next to the fixture server, runs <paramref name="body"/> against it,
        /// and stops it.
        /// </summary>
        private async Task WithOtherServerAsync(Func<LifecycleTestServer, Task> body)
        {
            string pkiRoot = CreatePkiRoot();
            var fixture = new ServerFixture<LifecycleTestServer>(telemetry => new LifecycleTestServer(telemetry))
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                ReuseCachedCertificates = true,
                AutoAccept = true
            };
            LifecycleTestServer? server = null;
            try
            {
                server = await fixture.StartAsync(pkiRoot).ConfigureAwait(false);
                await body(server).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    server?.Dispose();
                    await fixture.StopAsync().ConfigureAwait(false);
                }
                finally
                {
                    DeletePkiRoot(pkiRoot);
                }
            }
        }

        /// <summary>
        /// Adds an owner whose lookups run <paramref name="probeAsync"/> and a runtime manager, and prepares the
        /// addition of a manager that contributes a reference to a node of that owner, so that every discovery of
        /// the prepared batch looks the node up. Uses the fixture server unless <paramref name="server"/> is given.
        /// </summary>
        private async Task<(IPreparedChanges Starved, NodeManagerSlot Other, NodeId Source)>
            PrepareStarvedBatchAsync(
            Func<NodeId, CancellationToken, ValueTask<NodeHandle?>> probeAsync,
            CancellationToken cancellationToken,
            LifecycleTestServer? server = null)
        {
            server ??= m_server;
            INodeManagerLifecycle lifecycle = server.NodeManagerLifecycle;
            Mock<IAsyncNodeManager> owner = CreateLifecycleNodeManager(kModelNamespaceUri);
            owner.Setup(value => value.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns((NodeId nodeId, CancellationToken token) => probeAsync(nodeId, token));
            var ownerFactory = new Mock<IAsyncNodeManagerFactory>();
            ownerFactory.Setup(value => value.CreateAsync(
                It.IsAny<IServerInternal>(), It.IsAny<ApplicationConfiguration>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(owner.Object);
            await lifecycle.ApplyAsync([LifecycleChange.Add(ownerFactory.Object)], cancellationToken)
                .ConfigureAwait(false);
            NodeManagerSlot other = await AddRuntimeManagerAsync(
                lifecycle, kSecondModelNamespaceUri, kSecondRegistrationValue, cancellationToken).ConfigureAwait(false);
            var source = new NodeId(9911, (ushort)server.CurrentInstance.NamespaceUris.GetIndex(kModelNamespaceUri));
            Mock<IAsyncNodeManager> candidate = CreateLifecycleNodeManager(kModelNamespaceUri + ":Starved");
            candidate.Setup(value => value.CreateAddressSpaceAsync(
                It.IsAny<IDictionary<NodeId, IList<IReference>>>(), It.IsAny<CancellationToken>()))
                .Callback((IDictionary<NodeId, IList<IReference>> references, CancellationToken _) =>
                    references.Add(source,
                        [new NodeStateReference(ReferenceTypeIds.HasComponent, false, new NodeId(9912))]))
                .Returns(default(ValueTask));
            var factory = new Mock<IAsyncNodeManagerFactory>();
            factory.Setup(value => value.CreateAsync(
                It.IsAny<IServerInternal>(), It.IsAny<ApplicationConfiguration>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(candidate.Object);
            IPreparedChanges starved = await lifecycle.PrepareAsync(
                [LifecycleChange.Add(factory.Object)], cancellationToken).ConfigureAwait(false);
            return (starved, other, source);
        }

        /// <summary>
        /// A conflict raised by the durable decision callback itself is not reported as the host's retryable
        /// conflict: the callback already ran, so it reaches the caller unchanged.
        /// </summary>
        [Test]
        public async Task DecisionCallbackConflictIsNotReportedAsRetryableAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            await using IPreparedChanges prepared = await lifecycle.PrepareAsync(
                [LifecycleChange.Add(RuntimeFactory(kModelNamespaceUri, kFirstRegistrationValue))], timeout.Token)
                .ConfigureAwait(false);
            var failure = new OptimisticPublicationConflictException("Raised by the decision callback.");

            await Assert.ThatAsync(
                async () => await prepared.CommitAsync(_ => throw failure, timeout.Token).ConfigureAwait(false),
                Throws.Exception.SameAs(failure)).ConfigureAwait(false);
            Assert.That(prepared.IsCommitted, Is.False);
        }

        private static RuntimeNodeSetNodeManagerFactory RuntimeFactory(string namespaceUri, int value)
        {
            return new RuntimeNodeSetNodeManagerFactory(CreateOptions(namespaceUri, value));
        }

        private static async Task<NodeManagerSlot> AddRuntimeManagerAsync(
            INodeManagerLifecycle lifecycle,
            string namespaceUri,
            int value,
            CancellationToken cancellationToken)
        {
            LifecycleResult added = await lifecycle.ApplyAsync(
                [LifecycleChange.Add(RuntimeFactory(namespaceUri, value))], cancellationToken).ConfigureAwait(false);
            return added.Registrations[0].Slot;
        }
    }
}
