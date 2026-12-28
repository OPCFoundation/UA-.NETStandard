// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// What the host of a raw provider checks for every sample, when the provider replaces another
    /// one, and before the provider stops.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        private const string LevelPath = "Tools.Level";

        /// <summary>
        /// Nothing tells the host that the provider changed a permission, so no sample relies on
        /// the check of an earlier one.
        /// </summary>
        [Test]
        public async Task RevokedPermissionHidesTheNextValueAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That((await client.NextAsync().ConfigureAwait(false)).StatusCode, Is.EqualTo(StatusCodes.Good));
            try
            {
                // a cached check could end by chance at the time of the change, but not every time.
                for (int ii = 0; ii < 4; ii++)
                {
                    await SampledAsync(raw).ConfigureAwait(false);
                    raw.Overlays[SpeedPath] = DenyAccess;
                    raw.SetValue(SpeedPath, Variant.From(100.0 + ii));

                    DataValue denied = await client.NextAsync().ConfigureAwait(false);

                    Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                    Assert.That(denied.WrappedValue.IsNull, Is.True);
                    raw.Overlays.Clear();
                    Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0 + ii));
                }
            }
            finally
            {
                raw.Overlays.Clear();
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }
        }

        /// <summary>
        /// The host does not stop the provider while a sample still reads from it and ignores the
        /// cancellation, also when an earlier call gave up waiting.
        /// </summary>
        [Test]
        public async Task ProviderStopsAfterTheLastSampleAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            IAsyncNodeManager host = HostOf(ReloadNamespaceUri);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.BeforeRead = async () =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
            };
            Task deletion;
            try
            {
                await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                using var impatient = new CancellationTokenSource(100);
                await Assert.CatchAsync<OperationCanceledException>(
                    async () => await host.DeleteAddressSpaceAsync(impatient.Token).ConfigureAwait(false))
                    .ConfigureAwait(false);
                deletion = host.DeleteAddressSpaceAsync(timeout.Token).AsTask();
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);
                Assert.That(provider.Stopped, Is.False);
            }
            finally
            {
                release.SetResult(true);
            }
            await deletion.ConfigureAwait(false);

            Assert.That(provider.Stopped, Is.True);
            Assert.That(provider.ReadsAtStop, Is.Zero);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The subscriber gets the first value of a replacement only with access to its node.
        /// </summary>
        [Test]
        public async Task ReplacementDeniesTheAccessToItsNodesAsync([Values] bool restricted)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));

            await ReplaceProviderAsync(
                slot,
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri) { InitialSpeed = 7.0 };
                    provider.Overlays[SpeedPath] = restricted
                        ? metadata => metadata.AccessRestrictions = AccessRestrictionType.EncryptionRequired
                        : DenyAccess;
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);

            DataValue denied = await client.NextAsync().ConfigureAwait(false);
            Assert.That(
                denied.StatusCode,
                Is.EqualTo(restricted ? StatusCodes.BadSecurityModeInsufficient : StatusCodes.BadUserAccessDenied));
            Assert.That(denied.WrappedValue.IsNull, Is.True);

            // the item continues once the subscriber has access.
            provider.Overlays.Clear();
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(7.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The provider that takes over an item is not asked for a value the subscriber may not see.
        /// </summary>
        [Test]
        public async Task ReplacementReadsNoValueWithoutAccessAsync([Values] bool denied)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager current = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var items = new IMonitoredItem[1];
            await current.RestoreMonitoredItemsAsync([StoreItem(raw.Id(SpeedPath), 1)], items, new UserIdentity())
                .ConfigureAwait(false);
            var provider = new DictionaryNodeProvider(ProviderTierTestServer.RawNamespaceUri);
            IAsyncNodeManager host = NodeProviders.Host(m_server.CurrentInstance.AsNodeProviderContext(), provider);
            await host.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            if (denied)
            {
                provider.Overlays[SpeedPath] = DenyAccess;
            }

            ServiceResult result = await ((INodeManagerMonitoredItemSource)host)
                .ValidateSourceAsync(items[0], CancellationToken.None).ConfigureAwait(false);

            // the item moves in both cases: without access it reports the denial.
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(provider.Received, Has.Count.EqualTo(denied ? 0 : 1));
            await ((IAsyncDisposable)host).DisposeAsync().ConfigureAwait(false);
            using var context = new OperationContext(items[0]);
            await current.DeleteMonitoredItemsAsync(
                context, NodeManagerOperations.CreateMonitoredItem([items[0]], out _)).ConfigureAwait(false);
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            items[0].Dispose();
        }

        /// <summary>
        /// A deadband in percent refers to the EURange of the provider that is sampled.
        /// </summary>
        [Test]
        public async Task PercentDeadbandUsesTheEuRangeOfTheReplacementAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));

            await ReplaceProviderAsync(
                slot,
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri) { LevelHigh = 2000 },
                timeout.Token).ConfigureAwait(false);

            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            // 10 % are 200 now, and were 20 before.
            provider.SetValue(LevelPath, Variant.From(150.0));
            await SampledAsync(provider).ConfigureAwait(false);
            provider.SetValue(LevelPath, Variant.From(350.0));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(350.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The EURange can belong to another node manager, which the reload does not touch.
        /// </summary>
        [Test]
        public async Task PercentDeadbandUsesTheEuRangeOfAnotherNodeManagerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            // 10 % of the foreign range are 20, and of the own one 200.
            DictionaryNodeProvider Create()
            {
                return provider = new DictionaryNodeProvider(ReloadNamespaceUri)
                {
                    LevelHigh = 2000,
                    ForeignRange = m_server.RawProvider.Id("Tools.Level.EURange")
                };
            }
            NodeManagerSlot slot = await AddProviderAsync(Create, timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult created = await client
                .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            Assert.That(created.StatusCode, Is.EqualTo(StatusCodes.Good));
            await ReportsAboveTheDeadbandAsync().ConfigureAwait(false);

            await ReplaceProviderAsync(slot, Create, timeout.Token).ConfigureAwait(false);

            await ReportsAboveTheDeadbandAsync().ConfigureAwait(false);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            async Task ReportsAboveTheDeadbandAsync()
            {
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
                provider.SetValue(LevelPath, Variant.From(115.0));
                await SampledAsync(provider).ConfigureAwait(false);
                provider.SetValue(LevelPath, Variant.From(125.0));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(125.0));
            }
        }

        /// <summary>
        /// When the EURange cannot be read, the filter is refused for the item that needs it; the
        /// other items continue with the replacement.
        /// </summary>
        [Test]
        public async Task UnreadableEuRangeAffectsItsItemOnlyAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber level = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await using Subscriber speed = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await level.MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            await speed.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await level.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            Assert.That(await speed.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));

            await ReplaceProviderAsync(
                slot,
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri)
                {
                    InitialSpeed = 7.0,
                    Unreachable = LevelPath
                },
                timeout.Token).ConfigureAwait(false);

            Assert.That(await speed.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(7.0));
            Assert.That(
                StatusCode.IsBad((await level.NextAsync().ConfigureAwait(false)).StatusCode), Is.True);
            MonitoredItemCreateResult refused = await level
                .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadDeviceFailure));
            MonitoredItemCreateResult accepted = await level
                .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Absolute, 10)).ConfigureAwait(false);
            Assert.That(accepted.StatusCode, Is.EqualTo(StatusCodes.Good));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        private static void DenyAccess(NodeMetadata metadata)
        {
            metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
            metadata.UserRolePermissions = DictionaryNodeProvider.SecretPermissions;
        }

        private async Task<NodeManagerSlot> AddProviderAsync(
            Func<INodeProvider> create,
            CancellationToken cancellationToken)
        {
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync(
                    [LifecycleChange.Add(NodeProviders.CreateFactory((_, _) => create(), ReloadNamespaceUri))],
                    cancellationToken)
                .ConfigureAwait(false);
            return added.Registrations[0].Slot;
        }

        private async Task ReplaceProviderAsync(
            NodeManagerSlot slot,
            Func<INodeProvider> create,
            CancellationToken cancellationToken)
        {
            LifecycleResult replaced = await m_server.NodeManagerLifecycle
                .ApplyAsync(
                    [LifecycleChange.Replace(slot, NodeProviders.CreateFactory((_, _) => create(), ReloadNamespaceUri))],
                    cancellationToken)
                .ConfigureAwait(false);
            await replaced.Retired.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
