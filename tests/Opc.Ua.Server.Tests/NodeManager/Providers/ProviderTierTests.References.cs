// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// The references other node managers declare on the nodes of a raw provider, while a reload
    /// prepares its replacement and after the provider stopped.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        /// <summary>
        /// A change that fails at the provider or at its replacement takes effect at neither, so the
        /// caller can repeat it.
        /// </summary>
        [Test]
        public async Task FailedReferenceChangeTakesNoEffectAsync(
            [Values] bool isAddition,
            [Values] bool failsAtReplacement)
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            (IAsyncNodeManager next, DictionaryNodeProvider replacement) = await HostAsync().ConfigureAwait(false);
            NodeId target = InMemoryId("Plant.Line");
            if (!isAddition)
            {
                await AddEventSourceAsync(host, provider, target).ConfigureAwait(false);
            }
            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next).ConfigureAwait(false);
            ExpandedNodeId[] before = isAddition ? [] : [target];
            DictionaryNodeProvider failing = failsAtReplacement ? replacement : provider;
            failing.BeforeReferenceChange = () => throw new ServiceResultException(StatusCodes.BadDeviceFailure);

            ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(ChangeAsync)
                .ConfigureAwait(false);

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadDeviceFailure));
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.EqualTo(before));
            Assert.That(await EventSourcesAsync(replacement).ConfigureAwait(false), Is.EqualTo(before));
            // nor does a later reload know a reference that was not added.
            List<LocalReference> removed = await RemovedReferencesAsync(next).ConfigureAwait(false);
            Assert.That(removed, Has.Count.EqualTo(before.Length));

            failing.BeforeReferenceChange = null;
            await ChangeAsync().ConfigureAwait(false);
            ExpandedNodeId[] after = isAddition ? [target] : [];
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.EqualTo(after));
            Assert.That(await EventSourcesAsync(replacement).ConfigureAwait(false), Is.EqualTo(after));

            Task ChangeAsync()
            {
                return isAddition
                    ? AddEventSourceAsync(host, provider, target)
                    : DeleteEventSourceAsync(host, provider, target);
            }
        }

        /// <summary>
        /// Taking back an addition does not remove a reference the provider had before.
        /// </summary>
        [Test]
        public async Task FailedAdditionKeepsTheReferencesOfTheProviderAsync()
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            (IAsyncNodeManager next, DictionaryNodeProvider replacement) = await HostAsync().ConfigureAwait(false);
            NodeId target = InMemoryId("Plant.Line");
            provider.Refer("Tools", ReferenceTypeIds.HasEventSource, target);
            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next).ConfigureAwait(false);
            replacement.BeforeReferenceChange = () => throw new ServiceResultException(StatusCodes.BadDeviceFailure);

            await Assert.ThrowsAsync<ServiceResultException>(
                () => AddEventSourceAsync(host, provider, target)).ConfigureAwait(false);

            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Has.Member((ExpandedNodeId)target));
        }

        /// <summary>
        /// A provider can fail after it has removed the reference. The host adds it again, because the
        /// caller is told that nothing changed.
        /// </summary>
        [Test]
        public async Task RemovalThatFailsLateIsTakenBackAsync([Values] bool isOwn)
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            NodeId target = InMemoryId("Plant.Line");
            if (isOwn)
            {
                provider.Refer("Tools", ReferenceTypeIds.HasEventSource, target);
            }
            else
            {
                await AddEventSourceAsync(host, provider, target).ConfigureAwait(false);
            }
            provider.AfterReferenceChange = () =>
            {
                provider.AfterReferenceChange = null;
                throw new ServiceResultException(StatusCodes.BadDeviceFailure);
            };

            await Assert.ThrowsAsync<ServiceResultException>(
                () => DeleteEventSourceAsync(host, provider, target)).ConfigureAwait(false);

            ExpandedNodeId[] expected = [target];
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.EqualTo(expected));
            Assert.That(
                await RemovedReferencesAsync(host).ConfigureAwait(false),
                Has.Count.EqualTo(isOwn ? 0 : 1));
            await DeleteEventSourceAsync(host, provider, target).ConfigureAwait(false);
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.Empty);
        }

        /// <summary>
        /// Without the references the provider has, a change could not be taken back. The host does
        /// not begin it when the provider cannot tell.
        /// </summary>
        [Test]
        public async Task ReferencesDoNotChangeWhenTheProviderCannotTellAsync([Values] bool isAddition)
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            (IAsyncNodeManager next, DictionaryNodeProvider replacement) = await HostAsync().ConfigureAwait(false);
            NodeId target = InMemoryId("Plant.Line");
            provider.Refer("Tools", ReferenceTypeIds.HasEventSource, target);
            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next).ConfigureAwait(false);
            provider.Overlays["Tools"] = _ => throw new ServiceResultException(StatusCodes.BadDeviceFailure);
            replacement.BeforeReferenceChange = () => throw new ServiceResultException(StatusCodes.BadOutOfMemory);
            int changes = 0;
            provider.AfterReferenceChange = () => changes++;

            ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(
                () => isAddition
                    ? AddEventSourceAsync(host, provider, target)
                    : DeleteEventSourceAsync(host, provider, target)).ConfigureAwait(false);

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadDeviceFailure));
            Assert.That(changes, Is.Zero);
            ExpandedNodeId[] expected = [target];
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.EqualTo(expected));
        }

        /// <summary>
        /// The replacement can be prepared after the dispatcher asked whether the providers keep a
        /// reference. One that would be lost with the replacement is refused.
        /// </summary>
        [Test]
        public async Task ReferenceTheReplacementWouldLoseIsRefusedAsync()
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            IAsyncNodeManager next = NodeProviders.Host(
                m_server.CurrentInstance.AsNodeProviderContext(),
                new ReadOnlyNodeProvider(new DictionaryNodeProvider(ProviderTierTestServer.RawNamespaceUri)
                {
                    Omitted = "Plant.Line"
                }),
                new ApplicationConfiguration());
            await next.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next).ConfigureAwait(false);

            ServiceResultException? failure = await Assert.ThrowsAsync<ServiceResultException>(
                () => AddEventSourceAsync(host, provider, InMemoryId("Plant.Line"))).ConfigureAwait(false);

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.Empty);
            Assert.That(await RemovedReferencesAsync(host).ConfigureAwait(false), Is.Empty);

            // a node that goes with the provider loses its references anyway.
            var references = new ExternalReferences();
            references.Add(
                provider.Id("Plant.Line"), ReferenceTypeIds.HasEventSource, false, InMemoryId("Plant.Line"));
            await host.AddReferencesAsync(references).ConfigureAwait(false);
            Assert.That(await RemovedReferencesAsync(host).ConfigureAwait(false), Has.Count.EqualTo(1));
        }

        /// <summary>
        /// The provider does not stop while it changes a reference, also when an earlier call gave up
        /// waiting. A change that comes later reaches its replacement only.
        /// </summary>
        [Test]
        public async Task ProviderStopsAfterTheLastReferenceChangeAsync([Values] bool isDisposed)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            (IAsyncNodeManager next, DictionaryNodeProvider replacement) = await HostAsync().ConfigureAwait(false);
            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next, timeout.Token).ConfigureAwait(false);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.BeforeReferenceChange = async () => await release.Task.ConfigureAwait(false);
            Task addition = AddEventSourceAsync(host, provider, InMemoryId("Plant.Line"));
            Task stop;
            try
            {
                using var impatient = new CancellationTokenSource(100);
                await Assert.CatchAsync<OperationCanceledException>(
                    async () => await host.DeleteAddressSpaceAsync(impatient.Token).ConfigureAwait(false))
                    .ConfigureAwait(false);
                stop = isDisposed
                    ? ((IAsyncDisposable)host).DisposeAsync().AsTask()
                    : host.DeleteAddressSpaceAsync(timeout.Token).AsTask();
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);
                Assert.That(stop.IsCompleted, Is.False);
                Assert.That(provider.Stopped, Is.False);
            }
            finally
            {
                release.SetResult(true);
            }
            await Task.WhenAll(addition, stop).WaitAsync(timeout.Token).ConfigureAwait(false);
            // the disposal also completes the deletion that was given up.
            Assert.That(provider.Stopped, Is.True);

            await AddEventSourceAsync(host, provider, InMemoryId("Plant")).ConfigureAwait(false);
            await DeleteEventSourceAsync(host, provider, InMemoryId("Plant.Line")).ConfigureAwait(false);

            ExpandedNodeId[] last = [InMemoryId("Plant.Line")];
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.EqualTo(last));
            ExpandedNodeId[] expected = [InMemoryId("Plant")];
            Assert.That(await EventSourcesAsync(replacement).ConfigureAwait(false), Is.EqualTo(expected));
        }

        /// <summary>
        /// The other half of a reference that comes after the stop is removed with those the provider
        /// had.
        /// </summary>
        [Test]
        public async Task ReferenceThatComesAfterTheStopIsRemovedAsync()
        {
            // the server has another node manager with the node Tools, so that reference stays.
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync("Tools", "Own")
                .ConfigureAwait(false);
            await host.DeleteAddressSpaceAsync().ConfigureAwait(false);

            await AddEventSourceAsync(host, provider, InMemoryId("Plant.Line"), "Own").ConfigureAwait(false);
            await AddEventSourceAsync(host, provider, InMemoryId("Plant.Line")).ConfigureAwait(false);

            Assert.That(await EventSourcesAsync(provider, "Own").ConfigureAwait(false), Is.Empty);
            List<LocalReference> removed = await RemovedReferencesAsync(host).ConfigureAwait(false);
            Assert.That(removed, Has.Count.EqualTo(1));
            Assert.That(removed[0].SourceId, Is.EqualTo(InMemoryId("Plant.Line")));
            Assert.That(removed[0].TargetId, Is.EqualTo(provider.Id("Own")));
        }

        /// <summary>
        /// A stopped host still passes an addition on to its replacement. When that one fails, the host does
        /// not remember the reference: its cleanup would remove the other half of one nobody has added.
        /// </summary>
        [Test]
        public async Task FailedAdditionAfterTheStopIsForgottenAsync()
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync("Tools", "Own")
                .ConfigureAwait(false);
            (IAsyncNodeManager next, DictionaryNodeProvider replacement) = await HostAsync("Tools", "Own")
                .ConfigureAwait(false);
            NodeId target = InMemoryId("Plant.Line");
            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next).ConfigureAwait(false);
            await host.DeleteAddressSpaceAsync().ConfigureAwait(false);
            int calls = provider.Received.Count;
            replacement.BeforeReferenceChange = () => throw new ServiceResultException(StatusCodes.BadDeviceFailure);

            await Assert.ThrowsAsync<ServiceResultException>(
                () => AddEventSourceAsync(host, provider, target, "Own")).ConfigureAwait(false);

            Assert.That(await RemovedReferencesAsync(host).ConfigureAwait(false), Is.Empty);
            Assert.That(provider.Received, Has.Count.EqualTo(calls));

            replacement.BeforeReferenceChange = null;
            await AddEventSourceAsync(host, provider, target, "Own").ConfigureAwait(false);
            ExpandedNodeId[] expected = [target];
            Assert.That(await EventSourcesAsync(replacement, "Own").ConfigureAwait(false), Is.EqualTo(expected));
        }

        /// <summary>
        /// A stop that is cancelled while the host asks the provider for its nodes does not make the
        /// references on the nodes of another manager go, whether or not the stop is repeated.
        /// </summary>
        [Test]
        public async Task CancelledStopKeepsTheReferencesOnNodesOfAnotherManagerAsync([Values] bool isRepeated)
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync("Tools", "Own")
                .ConfigureAwait(false);
            await AddEventSourceAsync(host, provider, InMemoryId("Plant.Line"), "Own").ConfigureAwait(false);
            await AddEventSourceAsync(host, provider, InMemoryId("Plant.Line")).ConfigureAwait(false);
            using var cancellation = new CancellationTokenSource();
            provider.Overlays["Own"] = _ =>
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            };
            await Assert.CatchAsync<OperationCanceledException>(
                async () => await host.DeleteAddressSpaceAsync(cancellation.Token).ConfigureAwait(false))
                .ConfigureAwait(false);
            Assert.That(provider.Stopped, Is.True);
            provider.Overlays.Clear();
            if (isRepeated)
            {
                await host.DeleteAddressSpaceAsync().ConfigureAwait(false);
            }

            List<LocalReference> removed = await RemovedReferencesAsync(host).ConfigureAwait(false);

            Assert.That(removed, Has.Count.EqualTo(1));
            Assert.That(removed[0].TargetId, Is.EqualTo(provider.Id("Own")));
        }

        /// <summary>
        /// A provider can drop a reference that the host has added. When its removal fails, the host
        /// does not add it again.
        /// </summary>
        [Test]
        public async Task FailedRemovalDoesNotAddAReferenceTheProviderDroppedAsync()
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            await AddEventSourceAsync(host, provider, InMemoryId("Plant.Line")).ConfigureAwait(false);
            provider.ForgetReferences("Tools", ReferenceTypeIds.HasEventSource);
            provider.AfterReferenceChange = () =>
            {
                provider.AfterReferenceChange = null;
                throw new ServiceResultException(StatusCodes.BadDeviceFailure);
            };

            await Assert.ThrowsAsync<ServiceResultException>(
                () => DeleteEventSourceAsync(host, provider, InMemoryId("Plant.Line"))).ConfigureAwait(false);

            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.Empty);
        }

        /// <summary>
        /// The provider still serves its last requests when its replacement is itself replaced. A
        /// change reaches the one that serves by then.
        /// </summary>
        [Test]
        public async Task ReferenceChangesReachTheReplacementOfAReplacementAsync([Values] bool isStopped)
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            (IAsyncNodeManager second, _) = await HostAsync().ConfigureAwait(false);
            (IAsyncNodeManager third, DictionaryNodeProvider last) = await HostAsync().ConfigureAwait(false);
            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(second).ConfigureAwait(false);
            await ((INodeManagerReloadParticipant)second).PrepareReloadAsync(third).ConfigureAwait(false);
            if (isStopped)
            {
                await second.DeleteAddressSpaceAsync().ConfigureAwait(false);
            }

            await AddEventSourceAsync(host, provider, InMemoryId("Plant.Line")).ConfigureAwait(false);

            ExpandedNodeId[] expected = [InMemoryId("Plant.Line")];
            Assert.That(await EventSourcesAsync(last).ConfigureAwait(false), Is.EqualTo(expected));
        }

        /// <summary>
        /// The provider goes on serving after a reload that was given up, and does not keep the
        /// provider that was meant to replace it.
        /// </summary>
        [Test]
        public async Task AbandonedReplacementIsNotKeptAsync()
        {
            (IAsyncNodeManager host, _) = await HostAsync().ConfigureAwait(false);

            WeakReference abandoned = await AbandonAsync().ConfigureAwait(false);

            for (int ii = 0; ii < 20 && abandoned.IsAlive; ii++)
            {
                await Task.Delay(50).ConfigureAwait(false);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.That(abandoned.IsAlive, Is.False);
            GC.KeepAlive(host);

            [MethodImpl(MethodImplOptions.NoInlining)]
            async Task<WeakReference> AbandonAsync()
            {
                (IAsyncNodeManager next, DictionaryNodeProvider replacement) = await HostAsync()
                    .ConfigureAwait(false);
                await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next).ConfigureAwait(false);
                await next.DeleteAddressSpaceAsync().ConfigureAwait(false);
                await ((IAsyncDisposable)next).DisposeAsync().ConfigureAwait(false);
                return new WeakReference(replacement);
            }
        }

        /// <summary>
        /// Node managers can share a namespace. The references on a node of another one stay when the
        /// provider goes; those on its own nodes go too, also when it cannot tell any more whether it
        /// has the node.
        /// </summary>
        [Test]
        public async Task ReferencesOnNodesOfAnotherManagerSurviveTheProviderAsync()
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            NodeId target = InMemoryId("Plant.Line");
            var references = new ExternalReferences();
            // the form of the last id is enough for a handle of this provider, but it does not have the node.
            foreach (string source in new[] { "Tools", "Plant.Line.Station", "Elsewhere", "Remote.Station" })
            {
                references.Add(provider.Id(source), ReferenceTypeIds.HasEventSource, false, target);
            }
            await host.AddReferencesAsync(references).ConfigureAwait(false);
            provider.Overlays["Plant.Line.Station"] = _ => throw new ServiceResultException(StatusCodes.BadDeviceFailure);

            await host.DeleteAddressSpaceAsync().ConfigureAwait(false);

            List<LocalReference> removed = await RemovedReferencesAsync(host).ConfigureAwait(false);
            Assert.That(
                removed.ConvertAll(reference => reference.TargetId),
                Is.EquivalentTo(new[] { provider.Id("Tools"), provider.Id("Plant.Line.Station") }));
            Assert.That(removed, Has.All.Matches<LocalReference>(reference => reference!.SourceId == target));
        }

        private static async Task<List<LocalReference>> RemovedReferencesAsync(IAsyncNodeManager host)
        {
            return await ((NodeProviderNodeManager)host)
                .GetRemovedExternalReferencesAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
