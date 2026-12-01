// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.RuntimeNodeSet;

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
        /// A reload whose reference discovery is slower than every commit of a disjoint manager that keeps
        /// reloading still commits: the other manager's publications rebase it, but cannot starve it.
        /// </summary>
        [Test]
        public async Task SlowDiscoveryReloadCommitsWhileDisjointManagerKeepsReloadingAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            NodeManagerSlot slow = await AddRuntimeManagerAsync(
                lifecycle, kModelNamespaceUri, kFirstRegistrationValue, timeout.Token).ConfigureAwait(false);
            NodeManagerSlot busy = await AddRuntimeManagerAsync(
                lifecycle, kSecondModelNamespaceUri, kSecondRegistrationValue, timeout.Token).ConfigureAwait(false);
            // Discovery asks every visible manager whether it owns each reference source. This one answers slowly
            // for one source, and only to the slow reload, so each of its discovery passes outlasts several busy
            // commits.
            var slowDiscovery = new AsyncLocal<bool>();
            var slowSourceLock = new object();
            string? slowSource = null;
            await lifecycle.ApplyAsync(
                [LifecycleChange.Add(CreateTrackingNodeManagementFactory(
                    kFirstRegistrationValue,
                    manager => manager.ManagerHandleCallback = (nodeId, cancellationToken) =>
                    {
                        if (!slowDiscovery.Value)
                        {
                            return default;
                        }
                        lock (slowSourceLock)
                        {
                            slowSource ??= nodeId.ToString();
                            if (slowSource != nodeId.ToString())
                            {
                                return default;
                            }
                        }
                        return new ValueTask(Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken));
                    }))],
                timeout.Token).ConfigureAwait(false);

            using var stop = new CancellationTokenSource();
            int busyCommits = 0;
            Task busyReloads = Task.Run(async () =>
            {
                for (int round = 0; !stop.IsCancellationRequested; round++)
                {
                    await using IPreparedChanges prepared = await lifecycle.PrepareAsync(
                        [LifecycleChange.Reload(busy, RuntimeFactory(kSecondModelNamespaceUri, 2000 + round))],
                        timeout.Token).ConfigureAwait(false);
                    await prepared.CommitAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref busyCommits);
                }
            });
            try
            {
                slowDiscovery.Value = true;
                await using IPreparedChanges reload = await lifecycle.PrepareAsync(
                    [LifecycleChange.Reload(slow, RuntimeFactory(kModelNamespaceUri, 1000))],
                    timeout.Token).ConfigureAwait(false);
                await reload.CommitAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                slowDiscovery.Value = false;
                Assert.That(reload.IsCommitted, Is.True);
            }
            finally
            {
                stop.Cancel();
                await busyReloads.ConfigureAwait(false);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(slow.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
                Assert.That(current.Generation, Is.EqualTo(2));
                Assert.That(Volatile.Read(ref busyCommits), Is.GreaterThan(0));
            }
            await AssertReadinessValueAsync(kModelNamespaceUri, 1000).ConfigureAwait(false);
        }

        /// <summary>
        /// An owner callback of a batch that holds publication priority can await a nested publication: reference
        /// discovery runs the callback without a callback permit, and the nested batch must not wait for the
        /// priority its own outer batch holds.
        /// </summary>
        [Test]
        public async Task PriorityBatchDiscoveryCallbackAwaitsNestedPublicationAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            NodeManagerSlot slow = await AddRuntimeManagerAsync(
                lifecycle, kModelNamespaceUri, kFirstRegistrationValue, timeout.Token).ConfigureAwait(false);
            NodeManagerSlot busy = await AddRuntimeManagerAsync(
                lifecycle, kSecondModelNamespaceUri, kSecondRegistrationValue, timeout.Token).ConfigureAwait(false);
            NodeManagerSlot nestedSlot = await AddRuntimeManagerAsync(
                lifecycle, kThirdModelNamespaceUri, 3000, timeout.Token).ConfigureAwait(false);
            var slowDiscovery = new AsyncLocal<bool>();
            var slowSourceLock = new object();
            string? slowSource = null;
            int nestedStarted = 0;
            var nestedCommitted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await lifecycle.ApplyAsync(
                [LifecycleChange.Add(CreateTrackingNodeManagementFactory(
                    kFirstRegistrationValue,
                    manager => manager.ManagerHandleCallback = OnManagerHandleAsync))],
                timeout.Token).ConfigureAwait(false);

            using var stop = new CancellationTokenSource();
            Task busyReloads = Task.Run(async () =>
            {
                for (int round = 0; !stop.IsCancellationRequested; round++)
                {
                    await using IPreparedChanges prepared = await lifecycle.PrepareAsync(
                        [LifecycleChange.Reload(busy, RuntimeFactory(kSecondModelNamespaceUri, 2000 + round))],
                        timeout.Token).ConfigureAwait(false);
                    await prepared.CommitAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                }
            });
            try
            {
                slowDiscovery.Value = true;
                await using IPreparedChanges reload = await lifecycle.PrepareAsync(
                    [LifecycleChange.Reload(slow, RuntimeFactory(kModelNamespaceUri, 1000))],
                    timeout.Token).ConfigureAwait(false);
                await reload.CommitAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                slowDiscovery.Value = false;
                Assert.That(reload.IsCommitted, Is.True);
            }
            finally
            {
                stop.Cancel();
                await busyReloads.ConfigureAwait(false);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(nestedCommitted.Task.IsCompleted, Is.True, "the nested publication never ran");
                Assert.That(slow.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
                Assert.That(current.Generation, Is.EqualTo(2));
                Assert.That(nestedSlot.TryGetCurrent(out NodeManagerSlotSnapshot nested), Is.True);
                Assert.That(nested.Generation, Is.EqualTo(2));
            }
            await AssertReadinessValueAsync(kModelNamespaceUri, 1000).ConfigureAwait(false);
            await AssertReadinessValueAsync(kThirdModelNamespaceUri, 3001).ConfigureAwait(false);

            async ValueTask OnManagerHandleAsync(NodeId nodeId, CancellationToken cancellationToken)
            {
                if (!slowDiscovery.Value)
                {
                    return;
                }
                lock (slowSourceLock)
                {
                    slowSource ??= nodeId.ToString();
                    if (slowSource != nodeId.ToString())
                    {
                        return;
                    }
                }
                // Only the slow reload is rebased often enough to take publication priority. Once it holds it,
                // its discovery callback publishes a nested batch and awaits it, once.
                if (((NodeManagerLifecycle)lifecycle).HasPublicationPriority &&
                    Interlocked.Exchange(ref nestedStarted, 1) == 0)
                {
                    slowDiscovery.Value = false;
                    await lifecycle.ApplyAsync(
                        [LifecycleChange.Reload(nestedSlot, RuntimeFactory(kThirdModelNamespaceUri, 3001))],
                        cancellationToken).ConfigureAwait(false);
                    nestedCommitted.TrySetResult(true);
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Work a discovery callback starts in the background is not nested once the completion that ran the
        /// callback has returned: its later commit still waits while another batch holds publication priority.
        /// </summary>
        [Test]
        public async Task CallbackWorkerCommitAfterCompletionWaitsForPublicationPriorityAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            NodeManagerSlot slow = await AddRuntimeManagerAsync(
                lifecycle, kModelNamespaceUri, kFirstRegistrationValue, timeout.Token).ConfigureAwait(false);
            NodeManagerSlot busy = await AddRuntimeManagerAsync(
                lifecycle, kSecondModelNamespaceUri, kSecondRegistrationValue, timeout.Token).ConfigureAwait(false);
            NodeManagerSlot workerSlot = await AddRuntimeManagerAsync(
                lifecycle, kThirdModelNamespaceUri, 3000, timeout.Token).ConfigureAwait(false);
            var slowDiscovery = new AsyncLocal<bool>();
            var slowSourceLock = new object();
            string? slowSource = null;
            int spawnWorker = 0;
            int signalled = 0;
            int workerCommitted = 0;
            bool committedDuringPriority = false;
            Task? worker = null;
            var go = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await lifecycle.ApplyAsync(
                [LifecycleChange.Add(CreateTrackingNodeManagementFactory(
                    kFirstRegistrationValue,
                    manager => manager.ManagerHandleCallback = OnManagerHandleAsync))],
                timeout.Token).ConfigureAwait(false);

            // The worker starts inside the discovery of this reload's completion and commits only later.
            Volatile.Write(ref spawnWorker, 1);
            await lifecycle.ApplyAsync(
                [LifecycleChange.Reload(workerSlot, RuntimeFactory(kThirdModelNamespaceUri, 3001))],
                timeout.Token).ConfigureAwait(false);
            Assert.That(worker, Is.Not.Null, "the discovery callback did not start the worker");

            using var stop = new CancellationTokenSource();
            Task busyReloads = Task.Run(async () =>
            {
                for (int round = 0; !stop.IsCancellationRequested; round++)
                {
                    await using IPreparedChanges prepared = await lifecycle.PrepareAsync(
                        [LifecycleChange.Reload(busy, RuntimeFactory(kSecondModelNamespaceUri, 2000 + round))],
                        timeout.Token).ConfigureAwait(false);
                    await prepared.CommitAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                }
            });
            try
            {
                slowDiscovery.Value = true;
                await using IPreparedChanges reload = await lifecycle.PrepareAsync(
                    [LifecycleChange.Reload(slow, RuntimeFactory(kModelNamespaceUri, 1000))],
                    timeout.Token).ConfigureAwait(false);
                await reload.CommitAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                slowDiscovery.Value = false;
                Assert.That(reload.IsCommitted, Is.True);
            }
            finally
            {
                stop.Cancel();
                go.TrySetResult(true);
                await busyReloads.ConfigureAwait(false);
            }
            await worker!.WaitAsync(timeout.Token).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(Volatile.Read(ref signalled), Is.EqualTo(1), "the slow reload never held priority");
                Assert.That(committedDuringPriority, Is.False,
                    "the callback's worker published while another batch held publication priority");
                Assert.That(Volatile.Read(ref workerCommitted), Is.EqualTo(1));
                Assert.That(workerSlot.TryGetCurrent(out NodeManagerSlotSnapshot current), Is.True);
                Assert.That(current.Generation, Is.EqualTo(3));
            }
            await AssertReadinessValueAsync(kThirdModelNamespaceUri, 3002).ConfigureAwait(false);

            async ValueTask OnManagerHandleAsync(NodeId nodeId, CancellationToken cancellationToken)
            {
                if (Interlocked.Exchange(ref spawnWorker, 0) == 1)
                {
                    worker = Task.Run(async () =>
                    {
                        await go.Task.ConfigureAwait(false);
                        await lifecycle.ApplyAsync(
                            [LifecycleChange.Reload(workerSlot, RuntimeFactory(kThirdModelNamespaceUri, 3002))],
                            timeout.Token).ConfigureAwait(false);
                        Interlocked.Exchange(ref workerCommitted, 1);
                    }, CancellationToken.None);
                    return;
                }
                if (!slowDiscovery.Value)
                {
                    return;
                }
                lock (slowSourceLock)
                {
                    slowSource ??= nodeId.ToString();
                    if (slowSource != nodeId.ToString())
                    {
                        return;
                    }
                }
                // Once the slow reload holds priority, release the worker and give it time to publish if it
                // wrongly skipped the wait.
                if (((NodeManagerLifecycle)lifecycle).HasPublicationPriority &&
                    Interlocked.Exchange(ref signalled, 1) == 0)
                {
                    go.TrySetResult(true);
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                    committedDuringPriority = Volatile.Read(ref workerCommitted) == 1;
                    return;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
            }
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
