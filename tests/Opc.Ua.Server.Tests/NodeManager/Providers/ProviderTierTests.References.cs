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
