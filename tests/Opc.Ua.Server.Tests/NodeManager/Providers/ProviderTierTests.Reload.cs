// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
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
        /// A read that never seems to end does not hold up the teardown forever. The provider is neither
        /// stopped nor disposed under it, but once the read has ended: a sample as well as a request.
        /// </summary>
        [Test]
        public async Task ProviderOutlivesTheTeardownWhileItIsReadAsync([Values] bool isRequest)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var inner = new DictionaryNodeProvider(ReloadNamespaceUri);
            var provider = new ReadOnlyNodeProvider(inner);
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync(
                    [LifecycleChange.Add(NodeProviders.CreateFactory((_, _) => provider, ReloadNamespaceUri))],
                    timeout.Token)
                .ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            var host = (SampledNodeProviderNodeManager)HostOf(ReloadNamespaceUri);
            host.DrainLimit = TimeSpan.FromMilliseconds(300);
            if (!isRequest)
            {
                await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            }
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            inner.BeforeRead = async () =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
            };
            Task request = isRequest ? client.MonitorAsync(provider.Id(SpeedPath)) : Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                await host.DeleteAddressSpaceAsync(timeout.Token).ConfigureAwait(false);
                await host.DisposeAsync().AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);
                Assert.That((inner.Stopped, provider.IsDisposed), Is.EqualTo((false, false)));
            }
            finally
            {
                release.SetResult(true);
            }
            await provider.Disposed.WaitAsync(timeout.Token).ConfigureAwait(false);

            Assert.That(inner.Stopped, Is.True);
            Assert.That(inner.ReadsAtStop, Is.Zero);
            await request.ConfigureAwait(false);
            await RemoveStepsAsync(added.Registrations[0].Slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The provider does not stop while the host reads from it to create an item or to continue a
        /// restored one. The request then has no item, and nothing samples the stopped provider.
        /// </summary>
        [Test]
        public async Task RequestsDuringTheStopStartNoSamplingAsync([Values] bool restores)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ReloadNamespaceUri);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.BeforeRead = async () =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
            };

            StoredMonitoredItem stored = StoreItem(provider.Id(SpeedPath), 1);
            var items = new IMonitoredItem[1];
            Task request = restores ? RestoreAsync() : CreateAsync();
            Task deletion;
            try
            {
                await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                deletion = host.DeleteAddressSpaceAsync(timeout.Token).AsTask();
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);
                Assert.That(provider.Stopped, Is.False);
            }
            finally
            {
                release.SetResult(true);
            }
            await deletion.ConfigureAwait(false);

            Assert.That(provider.ReadsAtStop, Is.Zero);
            await request.ConfigureAwait(false);
            Assert.That(stored.IsRestored, Is.EqualTo(restores));
            if (restores)
            {
                // nothing samples the item.
                Assert.That(items[0].DataChangeItem!.MinimumSamplingInterval, Is.Zero);
                items[0].Dispose();
                stored.IsRestored = false;
            }
            // the same for the requests that come later.
            await RestoreAsync().ConfigureAwait(false);
            Assert.That(stored.IsRestored, Is.False);
            await CreateAsync().ConfigureAwait(false);
            await SamplingStoppedAsync(provider).ConfigureAwait(false);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            async Task RestoreAsync()
            {
                await host.RestoreMonitoredItemsAsync([stored], items, new UserIdentity(), timeout.Token)
                    .ConfigureAwait(false);
            }

            async Task CreateAsync()
            {
                MonitoredItemCreateResult created = await client.MonitorAsync(provider.Id(SpeedPath))
                    .ConfigureAwait(false);
                Assert.That(created.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            }
        }

        /// <summary>
        /// The provider can revoke the access while it reads the first value of an item. The item
        /// then starts with the denial.
        /// </summary>
        [Test]
        public async Task AccessRevokedDuringTheFirstReadHidesTheValueAsync([Values] bool unreadable)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            raw.BeforeRead = () =>
            {
                raw.Overlays[SpeedPath] = Revoke(unreadable);
                return default;
            };
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);

                Assert.That(item.StatusCode, Is.EqualTo(StatusCodes.Good));
                DataValue denied = await client.NextAsync().ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo(RevokedStatus(unreadable)));
                Assert.That(denied.WrappedValue.IsNull, Is.True);
            }
            finally
            {
                raw.BeforeRead = null;
                raw.Overlays.Clear();
            }
            // a read that was still running can have revoked the access once more.
            await SampledAsync(raw).ConfigureAwait(false);
            raw.Overlays.Clear();
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
        }

        /// <summary>
        /// The same for the first value of a replacement, which it reads when it takes the item over. It
        /// can also revoke the access when the host asks for the metadata after that read.
        /// </summary>
        [Test]
        public async Task AccessRevokedDuringTheTakeoverHidesTheValueAsync(
            [Values(0, 1, 2)] int lookup, [Values] bool unreadable)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            int reads = 0;

            await ReplaceProviderAsync(
                slot,
                () =>
                {
                    var next = new DictionaryNodeProvider(ReloadNamespaceUri) { InitialSpeed = 7.0 };
                    next.BeforeRead = () =>
                    {
                        // the interval, and then the value.
                        if (Interlocked.Increment(ref reads) == 2)
                        {
                            if (lookup == 0)
                            {
                                next.Overlays[SpeedPath] = Revoke(unreadable);
                            }
                            else
                            {
                                RevokeAt(next, lookup, unreadable);
                            }
                        }
                        return default;
                    };
                    return provider = next;
                },
                timeout.Token).ConfigureAwait(false);

            DataValue denied = await client.NextAsync().ConfigureAwait(false);
            Assert.That(denied.StatusCode, Is.EqualTo(RevokedStatus(unreadable)));
            Assert.That(denied.WrappedValue.IsNull, Is.True);
            provider.Overlays.Clear();
            DataValue value = await client.NextAsync().ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue, Is.EqualTo(Variant.From(7.0)));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The first UserWriteMask of an item is restricted to the permissions of the subscriber like
        /// every sample, when the item is created and when a replacement takes it over.
        /// </summary>
        [Test]
        public async Task FirstUserWriteMaskIsRestrictedToThePermissionsOfTheSubscriberAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = Create(AttributeWriteMask.DisplayName), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(provider.Id(SpeedPath), attributeId: Attributes.UserWriteMask)
                .ConfigureAwait(false);
            Assert.That(
                await client.NextAsync<uint>().ConfigureAwait(false), Is.EqualTo((uint)AttributeWriteMask.DisplayName));

            // the replacement reads the value once for the takeover. The samples after that wait, so
            // that they do not replace the value the item continues with.
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            try
            {
                await ReplaceProviderAsync(
                    slot,
                    () =>
                    {
                        provider = Create(AttributeWriteMask.Description);
                        provider.BeforeRead = () => Interlocked.Increment(ref reads) <= 1
                            ? default
                            : new ValueTask(release.Task.WaitAsync(timeout.Token));
                        return provider;
                    },
                    timeout.Token).ConfigureAwait(false);

                Assert.That(
                    await client.NextAsync<uint>().ConfigureAwait(false),
                    Is.EqualTo((uint)AttributeWriteMask.Description));
            }
            finally
            {
                release.SetResult(true);
            }
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            static DictionaryNodeProvider Create(AttributeWriteMask visible)
            {
                AttributeWriteMask mask = visible | AttributeWriteMask.RolePermissions;
                var created = new DictionaryNodeProvider(ReloadNamespaceUri);
                created.OwnAttributes[Attributes.UserWriteMask] = Variant.From((uint)mask);
                created.Overlays[SpeedPath] = metadata =>
                {
                    metadata.WriteMask = mask;
                    AllowWriteAttribute(metadata);
                };
                return created;
            }
        }

        /// <summary>
        /// The subscriber gets the first value of a replacement only with access to its node, also when only
        /// the node itself denies it.
        /// </summary>
        [Test]
        public async Task ReplacementDeniesTheAccessToItsNodesAsync([Values] bool restricted, [Values] bool ofNode)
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
                    provider.Overlays[SpeedPath] = metadata =>
                    {
                        if (restricted)
                        {
                            metadata.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
                        }
                        else
                        {
                            DenyAccess(metadata);
                        }
                        if (ofNode)
                        {
                            AllowUser(metadata);
                        }
                    };
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);

            DataValue denied = await client.NextAsync().ConfigureAwait(false);
            Assert.That(
                denied.StatusCode,
                Is.EqualTo(restricted ? StatusCodes.BadSecurityModeInsufficient : StatusCodes.BadUserAccessDenied));
            Assert.That(denied.WrappedValue.IsNull, Is.True);
            // it is not asked for a value the subscriber may not see.
            Assert.That(provider.Received, Has.No.Member("Read " + SpeedPath));

            // the item continues once the subscriber has access.
            provider.Overlays.Clear();
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(7.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether a provider can take over an item is found out without a read of the value. The item moves
        /// also when the subscriber has no access: it reports the denial then.
        /// </summary>
        [Test]
        public async Task ReplacementIsCheckedWithoutReadingTheValueAsync([Values] bool denied)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager current = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var items = new IMonitoredItem[1];
            await current.RestoreMonitoredItemsAsync([StoreItem(raw.Id(SpeedPath), 1)], items, new UserIdentity())
                .ConfigureAwait(false);
            var provider = new DictionaryNodeProvider(ProviderTierTestServer.RawNamespaceUri);
            IAsyncNodeManager host = NodeProviders.Host(
                m_server.CurrentInstance.AsNodeProviderContext(), provider, new ApplicationConfiguration());
            await host.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            if (denied)
            {
                provider.Overlays[SpeedPath] = DenyAccess;
            }

            ServiceResult result = await ((INodeManagerMonitoredItemSource)host)
                .ValidateSourceAsync(items[0], CancellationToken.None).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(provider.Received, Has.No.Member("Read " + SpeedPath));
            await ((IAsyncDisposable)host).DisposeAsync().ConfigureAwait(false);
            using var context = new OperationContext(items[0]);
            await current.DeleteMonitoredItemsAsync(
                context, NodeManagerOperations.CreateMonitoredItem([items[0]], out _)).ConfigureAwait(false);
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            items[0].Dispose();
        }

        /// <summary>
        /// The replacement can tell with the result of the read that a value is uncertain, for the value the
        /// item continues with as for a sample.
        /// </summary>
        [Test]
        public async Task UncertainReadDuringTheTakeoverKeepsItsStatusAsync()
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
                    provider.ReadResults[SpeedPath] = new ServiceResult(StatusCodes.UncertainLastUsableValue);
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);

            DataValue uncertain = await client.NextAsync().ConfigureAwait(false);
            Assert.That(uncertain.StatusCode, Is.EqualTo(StatusCodes.UncertainLastUsableValue));
            Assert.That(uncertain.WrappedValue, Is.EqualTo(Variant.From(7.0)));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The replacement can fail to read the value when it takes over an item. It serves by then, so the
        /// item reports the failure and goes on. When the replacement had answered before, the answer counts.
        /// </summary>
        [Test]
        public async Task FailedReadDuringTheTakeoverEndsNoItemAsync([Values] bool isAnswered)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            int reads = 0;

            await ReplaceProviderAsync(
                slot,
                () => new DictionaryNodeProvider(ReloadNamespaceUri)
                {
                    InitialSpeed = 7.0,
                    BeforeRead = isAnswered ? null : Fail,
                    AfterRead = isAnswered ? _ => Fail() : null
                },
                timeout.Token).ConfigureAwait(false);

            if (!isAnswered)
            {
                DataValue failed = await client.NextAsync().ConfigureAwait(false);
                Assert.That(failed.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(failed.WrappedValue.IsNull, Is.True);
            }
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(7.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            // the first read is the one of the interval, and the second the one of the value.
            ValueTask Fail()
            {
                return Interlocked.Increment(ref reads) == 2
                    ? throw new InvalidOperationException("The device is gone.")
                    : default;
            }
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
        /// The deadband of an item applies to the types of the provider that is sampled, also while the
        /// server does not route requests to it yet.
        /// </summary>
        [Test]
        public async Task DeadbandOfAnItemAppliesToTheTypesOfTheReplacementAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(() => Create("Pressure"), timeout.Token)
                .ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult created = await client
                .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Absolute, 20)).ConfigureAwait(false);
            Assert.That(created.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));

            await ReplaceProviderAsync(slot, () => Create("Force"), timeout.Token).ConfigureAwait(false);

            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            provider.SetValue(LevelPath, Variant.From(115.0));
            await SampledAsync(provider).ConfigureAwait(false);
            provider.SetValue(LevelPath, Variant.From(125.0));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(125.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            DictionaryNodeProvider Create(string dataType)
            {
                var next = new DictionaryNodeProvider(ReloadNamespaceUri) { OwnDataType = dataType };
                next.Overlays[LevelPath] = metadata => metadata.DataType = next.Id(dataType);
                return provider = next;
            }
        }

        /// <summary>
        /// The type tree knows a type of the provider while a type in memory derives from it. The deadband of
        /// an item applies to the type as the replacement describes it nevertheless.
        /// </summary>
        [Test]
        public async Task DeadbandNeedsANumericTypeOfTheReplacementAsync([Values] bool isNumeric)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(() => Create(DataTypeIds.Double), timeout.Token)
                .ConfigureAwait(false);
            NodeId pressure = provider.Id("Pressure");
            var derived = new NodeId("DerivedPressure", provider.NamespaceIndex);
            TypeTable typeTree = m_server.CurrentInstance.TypeTree;
            typeTree.AddSubtype(pressure, DataTypeIds.Double);
            typeTree.AddSubtype(derived, pressure);
            try
            {
                await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
                MonitoredItemCreateResult created = await client
                    .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Absolute, 20)).ConfigureAwait(false);
                Assert.That(created.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));

                await ReplaceProviderAsync(
                    slot,
                    () => Create(isNumeric ? DataTypeIds.Float : DataTypeIds.String),
                    timeout.Token).ConfigureAwait(false);

                DataValue next = await client.NextAsync().ConfigureAwait(false);
                Assert.That(
                    next.StatusCode,
                    Is.EqualTo(isNumeric ? StatusCodes.Good : StatusCodes.BadNodeIdUnknown));
            }
            finally
            {
                typeTree.Remove(derived);
                typeTree.Remove(pressure);
            }
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            DictionaryNodeProvider Create(NodeId superType)
            {
                var next = new DictionaryNodeProvider(ReloadNamespaceUri)
                {
                    OwnDataType = "Pressure",
                    OwnSuperType = superType
                };
                next.Overlays[LevelPath] = metadata => metadata.DataType = next.Id("Pressure");
                return provider = next;
            }
        }

        /// <summary>
        /// A provider can claim the id of a type that another node manager with the same namespace has. The
        /// deadband applies to the type of that one, for new and modified items and after a reload.
        /// </summary>
        [Test]
        public async Task DeadbandAppliesToATypeThatTheProviderOnlyClaimsAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(Create, timeout.Token).ConfigureAwait(false);
            NodeId force = provider.Id("Remote.Force");
            Assert.That(await provider.ResolveAsync(force, timeout.Token).ConfigureAwait(false), Is.Not.Null);
            TypeTable typeTree = m_server.CurrentInstance.TypeTree;
            typeTree.AddSubtype(force, DataTypeIds.Double);
            try
            {
                await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
                MonitoredItemCreateResult created = await client
                    .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Absolute, 20)).ConfigureAwait(false);
                Assert.That(created.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
                Assert.That(
                    await client.ModifyAsync(created.MonitoredItemId, Deadband(DeadbandType.Absolute, 30))
                        .ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));

                await ReplaceProviderAsync(slot, Create, timeout.Token).ConfigureAwait(false);

                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            }
            finally
            {
                typeTree.Remove(force);
            }
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            DictionaryNodeProvider Create()
            {
                var next = new DictionaryNodeProvider(ReloadNamespaceUri);
                next.Overlays[LevelPath] = metadata => metadata.DataType = next.Id("Remote.Force");
                return provider = next;
            }
        }

        /// <summary>
        /// After a reload the deadband applies to a type of a provider that the same change adds, when that one
        /// comes first.
        /// </summary>
        [Test]
        public async Task DeadbandAppliesToATypeOfAProviderOfTheSameChangeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var source = new DictionaryNodeProvider(SourceNamespaceUri)
            {
                OwnDataType = "Pressure",
                OwnSuperType = DataTypeIds.Double
            };
            var provider = new DictionaryNodeProvider(ReloadNamespaceUri);
            var next = new DictionaryNodeProvider(ReloadNamespaceUri);
            next.Overlays[LevelPath] = metadata => metadata.DataType = source.Id("Pressure");
            NodeManagerSlot slot = await AddProviderAsync(() => provider, timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult created = await client
                .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Absolute, 20)).ConfigureAwait(false);
            Assert.That(created.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));

            // a refused item is asked for again when the grants of its session have changed meanwhile, which
            // other tests can cause. So the item continuing does not tell that the type was found in time.
            INodeManagerLifecycle lifecycle = m_server.NodeManagerLifecycle;
            int publishedCount = lifecycle.Registrations.Count;
            bool isAskedBeforePublication = false;
            source.Overlays["Pressure"] = _ =>
                isAskedBeforePublication |= lifecycle.Registrations.Count == publishedCount;
            LifecycleResult changed = await lifecycle
                .ApplyAsync(
                    [
                        LifecycleChange.Add(NodeProviders.CreateFactory((_, _) => source, SourceNamespaceUri)),
                        LifecycleChange.Replace(slot, NodeProviders.CreateFactory((_, _) => next, ReloadNamespaceUri))
                    ],
                    timeout.Token)
                .ConfigureAwait(false);
            await changed.Retired.WaitAsync(timeout.Token).ConfigureAwait(false);

            try
            {
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
                Assert.That(isAskedBeforePublication, Is.True);
            }
            finally
            {
                foreach (NodeManagerRegistrationSnapshot registration in changed.Registrations.ToList())
                {
                    await RemoveStepsAsync(registration.Slot, timeout.Token).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// The deadband of a new item applies to the type as the replacement describes it, although a type in
        /// memory that derives from it keeps the one of the replaced provider in the type tree.
        /// </summary>
        [Test]
        public async Task DeadbandOfANewItemNeedsANumericTypeOfTheReplacementAsync(
            [Values] bool isNumeric, [Values] bool isDerived)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(() => Create(DataTypeIds.Double), timeout.Token)
                .ConfigureAwait(false);
            NodeId pressure = provider.Id("Pressure");
            var derived = new NodeId("DerivedPressure", provider.NamespaceIndex);
            TypeTable typeTree = m_server.CurrentInstance.TypeTree;
            typeTree.AddSubtype(pressure, DataTypeIds.Double);
            typeTree.AddSubtype(derived, pressure);
            try
            {
                await ReplaceProviderAsync(
                    slot,
                    () => Create(isNumeric ? DataTypeIds.Float : DataTypeIds.String),
                    timeout.Token).ConfigureAwait(false);
                await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);

                MonitoredItemCreateResult created = await client
                    .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Absolute, 20)).ConfigureAwait(false);
                StatusCode expected = isNumeric ? StatusCodes.Good : StatusCodes.BadFilterNotAllowed;
                Assert.That(created.StatusCode, Is.EqualTo(expected));

                created = await client.MonitorAsync(provider.Id(LevelPath)).ConfigureAwait(false);
                Assert.That(
                    await client.ModifyAsync(created.MonitoredItemId, Deadband(DeadbandType.Absolute, 20))
                        .ConfigureAwait(false),
                    Is.EqualTo(expected));
            }
            finally
            {
                typeTree.Remove(derived);
                typeTree.Remove(pressure);
            }
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            DictionaryNodeProvider Create(NodeId superType)
            {
                var next = new DictionaryNodeProvider(ReloadNamespaceUri)
                {
                    OwnDataType = "Pressure",
                    OwnSuperType = superType
                };
                next.Overlays[LevelPath] = metadata =>
                    metadata.DataType = next.Id(isDerived ? "DerivedPressure" : "Pressure");
                return provider = next;
            }
        }

        /// <summary>
        /// The EURange that was read for the takeover does not count when the item has another subscriber by
        /// then, or its grants have changed: the host reads it again.
        /// </summary>
        [Test]
        public async Task EuRangeOfAnotherSubscriberIsReadAgainAsync([Values] bool isTransferred)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber source = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await using Subscriber destination = await Subscriber.CreateAsync(m_server, TransferApplicationUri)
                .ConfigureAwait(false);
            await source.MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            Assert.That(await source.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            int reads = 0;

            await ReplaceProviderAsync(
                slot,
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri);
                    provider.BeforeReadOf[LevelPath] = async () =>
                    {
                        // the interval, and then the value.
                        if (Interlocked.Increment(ref reads) != 2)
                        {
                            return;
                        }
                        provider.SetValue(LevelRangePath, Variant.FromStructure(new Range { Low = 0, High = 2000 }));
                        if (isTransferred)
                        {
                            await destination.TransferAsync(source).WaitAsync(timeout.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            ChangeRoles();
                        }
                    };
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);

            Subscriber owner = isTransferred ? destination : source;
            Assert.That(await owner.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            // 10 % are 200 now, and were 20 before.
            provider.SetValue(LevelPath, Variant.From(150.0));
            await SampledAsync(provider).ConfigureAwait(false);
            provider.SetValue(LevelPath, Variant.From(350.0));
            Assert.That(await owner.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(350.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// A client can remove the filter of an item while the replacement is asked whether it fits. The item
        /// goes on, without a status in between.
        /// </summary>
        [Test]
        public async Task FilterRemovedDuringTheCheckOfTheReplacementEndsNoItemAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client.MonitorAsync(
                provider.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            StatusCode? modified = null;

            await ReplaceProviderAsync(
                slot,
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri) { InitialLevel = 300.0 };
                    provider.Statuses[LevelRangePath] = StatusCodes.BadNoData;
                    provider.BeforeReadOf[LevelRangePath] = async () => modified ??= await client
                        .ModifyAsync(item.MonitoredItemId, null).WaitAsync(timeout.Token).ConfigureAwait(false);
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);

            Assert.That(modified, Is.EqualTo(StatusCodes.Good));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(300.0));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// A client can modify an item after the replaced provider has released it and before the new one
        /// has bound it. The replacement serves the item with the settings the client asked for, also when
        /// the filter it had before does not fit any more.
        /// </summary>
        [Test]
        public async Task ItemModifiedDuringTheTakeoverKeepsItsNewSettingsAsync([Values] bool isFilterRemoved)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client.MonitorAsync(
                provider.Id(LevelPath),
                isFilterRemoved ? Deadband(DeadbandType.Percent, 10) : null).ConfigureAwait(false);
            Assert.That(item.RevisedSamplingInterval, Is.LessThan(2000));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            MonitoredItemModifyResult? modified = null;
            int reads = 0;

            await ReplaceProviderAsync(
                slot,
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri);
                    provider.BeforeReadOf[isFilterRemoved ? LevelRangePath : LevelPath] = async () =>
                    {
                        // the EURange once before the publication and once for the takeover; of the variable
                        // itself the interval and the value, both for the takeover.
                        if (Interlocked.Increment(ref reads) == 2)
                        {
                            modified = await client.ModifyItemAsync(item.MonitoredItemId, null, 2000)
                                .WaitAsync(timeout.Token).ConfigureAwait(false);
                            provider.Statuses[LevelRangePath] = StatusCodes.BadNoData;
                        }
                    };
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);

            Assert.That(modified?.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
            provider.ForgetReceived();
            await Task.Delay(1000, timeout.Token).ConfigureAwait(false);
            Assert.That(
                provider.Received.Count(operation => operation == "Read " + LevelPath), Is.LessThanOrEqualTo(1));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The EURange can belong to another node manager, which the reload does not touch. A property
        /// of the provider that cannot be read does not hide it.
        /// </summary>
        [Test]
        public async Task PercentDeadbandUsesTheEuRangeOfAnotherNodeManagerAsync([Values] bool ownFails)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            // 10 % of the foreign range are 20, and of the own one 200.
            DictionaryNodeProvider Create()
            {
                provider = new DictionaryNodeProvider(ReloadNamespaceUri)
                {
                    LevelHigh = 2000,
                    ForeignRange = m_server.RawProvider.Id(LevelRangePath),
                    HasBothRanges = ownFails
                };
                if (ownFails)
                {
                    provider.Overlays[LevelRangePath] =
                        _ => throw new ServiceResultException(StatusCodes.BadDeviceFailure);
                }
                return provider;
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
        /// Why the EURange of a node is not available.
        /// </summary>
        public enum RangeFailure
        {
            /// <summary>The references of the node cannot be read.</summary>
            References,

            /// <summary>The metadata of the property cannot be read.</summary>
            Property,

            /// <summary>The subscriber may not read the property.</summary>
            Denied,

            /// <summary>The property itself denies the read that the subscriber is granted.</summary>
            DeniedByNode
        }

        /// <summary>
        /// When the EURange cannot be read, or not by the subscriber, the filter is refused for the
        /// item that needs it, although the replaced provider still has the range; the other items
        /// continue with the replacement.
        /// </summary>
        [Test]
        public async Task UnreadableEuRangeAffectsItsItemOnlyAsync([Values] RangeFailure failure)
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
                () =>
                {
                    provider = new DictionaryNodeProvider(ReloadNamespaceUri)
                    {
                        InitialSpeed = 7.0,
                        Unreachable = failure == RangeFailure.References ? LevelPath : null
                    };
                    if (failure != RangeFailure.References)
                    {
                        provider.Overlays[LevelRangePath] = failure switch
                        {
                            RangeFailure.Denied => DenyAccess,
                            RangeFailure.DeniedByNode => metadata =>
                            {
                                DenyAccess(metadata);
                                AllowUser(metadata);
                            },
                            _ => _ => throw new ServiceResultException(StatusCodes.BadDeviceFailure)
                        };
                    }
                    return provider;
                },
                timeout.Token).ConfigureAwait(false);

            Assert.That(await speed.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(7.0));
            Assert.That(
                StatusCode.IsBad((await level.NextAsync().ConfigureAwait(false)).StatusCode), Is.True);
            MonitoredItemCreateResult refused = await level
                .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Percent, 10)).ConfigureAwait(false);
            Assert.That(
                refused.StatusCode,
                Is.EqualTo(failure is RangeFailure.Denied or RangeFailure.DeniedByNode
                    ? StatusCodes.BadDeadbandFilterInvalid
                    : StatusCodes.BadDeviceFailure));
            MonitoredItemCreateResult accepted = await level
                .MonitorAsync(provider.Id(LevelPath), Deadband(DeadbandType.Absolute, 10)).ConfigureAwait(false);
            Assert.That(accepted.StatusCode, Is.EqualTo(StatusCodes.Good));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The provider and the record the host keeps for a reload change together: a deletion waits
        /// for the addition of the same reference.
        /// </summary>
        [Test]
        public async Task ReferencesChangeOneAtATimeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            (IAsyncNodeManager next, DictionaryNodeProvider replacement) = await HostAsync().ConfigureAwait(false);
            int changes = 0;
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.BeforeReferenceChange = async () =>
            {
                Interlocked.Increment(ref changes);
                await release.Task.ConfigureAwait(false);
            };

            Task addition = AddEventSourceAsync(host, provider, InMemoryId("Plant.Line"));
            Task deletion = DeleteEventSourceAsync(host, provider, InMemoryId("Plant.Line"));
            await Task.Delay(200, timeout.Token).ConfigureAwait(false);
            Assert.That(Volatile.Read(ref changes), Is.EqualTo(1));
            release.SetResult(true);
            await Task.WhenAll(addition, deletion).WaitAsync(timeout.Token).ConfigureAwait(false);

            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.Empty);
            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next, timeout.Token).ConfigureAwait(false);
            Assert.That(await EventSourcesAsync(replacement).ConfigureAwait(false), Is.Empty);
        }

        /// <summary>
        /// The provider serves until its replacement is published, so both get the references that
        /// change in between.
        /// </summary>
        [Test]
        public async Task ReferencesThatChangeDuringTheReloadReachTheReplacementAsync()
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            (IAsyncNodeManager next, DictionaryNodeProvider replacement) = await HostAsync().ConfigureAwait(false);
            await AddEventSourceAsync(host, provider, InMemoryId("Plant.Line")).ConfigureAwait(false);
            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next).ConfigureAwait(false);

            await AddEventSourceAsync(host, provider, InMemoryId("Plant")).ConfigureAwait(false);
            await DeleteEventSourceAsync(host, provider, InMemoryId("Plant.Line")).ConfigureAwait(false);

            ExpandedNodeId[] expected = [InMemoryId("Plant")];
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.EqualTo(expected));
            Assert.That(await EventSourcesAsync(replacement).ConfigureAwait(false), Is.EqualTo(expected));

            // a replacement that was given up gets nothing, and does not disturb the provider.
            await next.DeleteAddressSpaceAsync().ConfigureAwait(false);
            await ((IAsyncDisposable)next).DisposeAsync().ConfigureAwait(false);
            await DeleteEventSourceAsync(host, provider, InMemoryId("Plant")).ConfigureAwait(false);
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.Empty);
            Assert.That(await EventSourcesAsync(replacement).ConfigureAwait(false), Is.EqualTo(expected));
        }

        /// <summary>
        /// A provider does not get a reference on a node it does not have. The host remembers it, so a
        /// replacement that has the node gets it.
        /// </summary>
        [Test]
        public async Task ReferenceOnAMissingNodeReachesAReplacementThatHasItAsync()
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync("Tools").ConfigureAwait(false);
            (IAsyncNodeManager next, DictionaryNodeProvider replacement) = await HostAsync().ConfigureAwait(false);
            await AddEventSourceAsync(host, provider, InMemoryId("Plant.Line")).ConfigureAwait(false);
            Assert.That(provider.ReferenceSources, Is.Empty);

            await ((INodeManagerReloadParticipant)host).PrepareReloadAsync(next).ConfigureAwait(false);

            ExpandedNodeId[] expected = [InMemoryId("Plant.Line")];
            Assert.That(await EventSourcesAsync(replacement).ConfigureAwait(false), Is.EqualTo(expected));
        }

        /// <summary>
        /// A target can name a node of this server with the URI of its namespace. It is the same
        /// reference as the one with the namespace index.
        /// </summary>
        [Test]
        public async Task TargetWithANamespaceUriIsALocalNodeAsync()
        {
            (IAsyncNodeManager host, DictionaryNodeProvider provider) = await HostAsync().ConfigureAwait(false);
            (IAsyncNodeManager next, _) = await HostAsync("Tools").ConfigureAwait(false);
            var line = new ExpandedNodeId("Plant.Line", 0, ProviderTierTestServer.InMemoryNamespaceUri, 0);
            var plant = new ExpandedNodeId("Plant", 0, ProviderTierTestServer.InMemoryNamespaceUri, 0);
            await AddEventSourceAsync(host, provider, line).ConfigureAwait(false);
            await AddEventSourceAsync(host, provider, plant).ConfigureAwait(false);
            await DeleteEventSourceAsync(host, provider, InMemoryId("Plant")).ConfigureAwait(false);
            ExpandedNodeId[] expected = [InMemoryId("Plant.Line")];
            Assert.That(await EventSourcesAsync(provider).ConfigureAwait(false), Is.EqualTo(expected));

            // the replacement does not have the source, so the other half has to go.
            ArrayOf<LocalReference> dropped = await ((INodeManagerReloadParticipant)host)
                .PrepareReloadAsync(next).ConfigureAwait(false);

            Assert.That(dropped.Count, Is.EqualTo(1));
            Assert.That(dropped[0].SourceId, Is.EqualTo(InMemoryId("Plant.Line")));
            Assert.That(dropped[0].TargetId, Is.EqualTo(provider.Id("Tools")));
            Assert.That(dropped[0].IsInverse, Is.True);
        }

        /// <summary>
        /// A started host of the raw provider that the server does not know.
        /// </summary>
        private async Task<(IAsyncNodeManager Host, DictionaryNodeProvider Provider)> HostAsync(
            string? omitted = null,
            string? extra = null)
        {
            var provider = new DictionaryNodeProvider(ProviderTierTestServer.RawNamespaceUri)
            {
                Omitted = omitted,
                Extra = extra
            };
            IAsyncNodeManager host = NodeProviders.Host(
                m_server.CurrentInstance.AsNodeProviderContext(), provider, new ApplicationConfiguration());
            await host.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            return (host, provider);
        }

        private static async Task AddEventSourceAsync(
            IAsyncNodeManager host,
            DictionaryNodeProvider provider,
            ExpandedNodeId targetId,
            string source = "Tools")
        {
            var references = new ExternalReferences();
            references.Add(provider.Id(source), ReferenceTypeIds.HasEventSource, false, targetId);
            await host.AddReferencesAsync(references).ConfigureAwait(false);
        }

        private static async Task DeleteEventSourceAsync(
            IAsyncNodeManager host,
            DictionaryNodeProvider provider,
            ExpandedNodeId targetId)
        {
            ServiceResult deleted = await host.DeleteReferenceAsync(
                new NodeHandle { NodeId = provider.Id("Tools") },
                ReferenceTypeIds.HasEventSource,
                false,
                targetId,
                false).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(deleted), Is.True);
        }

        private static async Task<List<ExpandedNodeId>> EventSourcesAsync(
            DictionaryNodeProvider provider,
            string source = "Tools")
        {
            ArrayOf<ProviderReference> references = await provider.GetReferencesAsync(
                null, new NodeHandle { NodeId = provider.Id(source) }, CancellationToken.None).ConfigureAwait(false);
            return references.ToList()
                .FindAll(reference => reference.ReferenceTypeId == ReferenceTypeIds.HasEventSource)
                .ConvertAll(reference => reference.TargetId);
        }

        private static Action<NodeMetadata> Revoke(bool unreadable)
        {
            return unreadable ? metadata => metadata.AccessLevel = AccessLevels.CurrentWrite : DenyAccess;
        }

        private static StatusCode RevokedStatus(bool unreadable)
        {
            return unreadable ? StatusCodes.BadNotReadable : StatusCodes.BadUserAccessDenied;
        }

        /// <summary>
        /// Everybody may write the attributes of the node, but not its permissions.
        /// </summary>
        private static void AllowWriteAttribute(NodeMetadata metadata)
        {
            metadata.RolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Anonymous,
                    Permissions = (uint)(PermissionType.Browse | PermissionType.WriteAttribute)
                }
            ];
        }

        private static void DenyAccess(NodeMetadata metadata)
        {
            metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
            metadata.UserRolePermissions = DictionaryNodeProvider.SecretPermissions;
        }

        /// <summary>
        /// Only the node itself denies the access. Nothing limits the user, also not a restored subscriber,
        /// which has no roles.
        /// </summary>
        private static void DenyNode(NodeMetadata metadata)
        {
            metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
        }

        /// <summary>
        /// The user is granted the access, whatever the node itself allows.
        /// </summary>
        private static void AllowUser(NodeMetadata metadata)
        {
            metadata.UserRolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Anonymous,
                    Permissions = (uint)(PermissionType.Browse |
                        PermissionType.Read |
                        PermissionType.Write |
                        PermissionType.ReadRolePermissions)
                }
            ];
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
