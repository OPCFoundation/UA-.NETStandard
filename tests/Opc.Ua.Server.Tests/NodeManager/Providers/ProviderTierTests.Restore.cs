// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// When the host reads a raw provider for the items of stored subscriptions, which it restores
    /// before the server runs.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        /// <summary>
        /// A provider that is not ready before the server runs decides neither about the filter nor about
        /// the settings of a restored item.
        /// </summary>
        [Test]
        public async Task SettingsOfARestoredItemAreReadWhenTheServerRunsAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var server = (ServerInternalData)m_server.CurrentInstance;
            StoredMonitoredItem stored = StorePercentItem();
            var items = new IMonitoredItem[1];
            server.CurrentState = ServerState.Suspended;
            raw.Statuses[LevelRangePath] = StatusCodes.BadNoCommunication;
            raw.MinimumSamplingIntervals[LevelPath] = 1;
            try
            {
                await host.RestoreMonitoredItemsAsync([stored], items, new UserIdentity()).ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);

                Assert.That(stored.IsRestored, Is.True);
                Assert.That(raw.Received, Is.Empty);

                raw.Statuses.Clear();
                raw.MinimumSamplingIntervals[LevelPath] = 5000;
                server.CurrentState = ServerState.Running;
                await ContinuedAsync(items[0]).ConfigureAwait(false);
                IStoredMonitoredItem continued = items[0].DataChangeItem!.ToStorableMonitoredItem();
                Assert.That(continued.Range, Is.EqualTo(200));
                Assert.That(continued.SamplingInterval, Is.GreaterThanOrEqualTo(5000));
            }
            finally
            {
                server.CurrentState = ServerState.Running;
                raw.Statuses.Clear();
                raw.MinimumSamplingIntervals.Clear();
            }
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
        }

        /// <summary>
        /// The handle of a node claims it for the provider. The server starts without an answer whether the
        /// provider has the node, and an item on a missing one ends when the server runs.
        /// </summary>
        [Test]
        public async Task RestoreDoesNotWaitForTheMetadataOfANodeAsync([Values] bool exists)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var server = (ServerInternalData)m_server.CurrentInstance;
            StoredMonitoredItem stored = StoreItem(raw.Id(exists ? SpeedPath : "Remote.Speed"), 1);
            var items = new IMonitoredItem[1];
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.CurrentState = ServerState.Suspended;
            raw.BeforeMetadata = async () => await release.Task.ConfigureAwait(false);
            try
            {
                await host.RestoreMonitoredItemsAsync([stored], items, new UserIdentity()).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                Assert.That(stored.IsRestored, Is.True);
            }
            finally
            {
                raw.BeforeMetadata = null;
                release.SetResult(true);
                server.CurrentState = ServerState.Running;
            }

            await ContinuedAsync(items[0], exists).ConfigureAwait(false);
            if (exists)
            {
                await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
            }
            else
            {
                items[0].Dispose();
            }
        }

        /// <summary>
        /// The provider can fail for a restored item when the server runs already. The item reports that,
        /// and the host tries again.
        /// </summary>
        [Test]
        public async Task RestoredItemIsTriedAgainAsync([Values] bool unknown)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            if (unknown)
            {
                raw.Overlays[SpeedPath] = _ =>
                {
                    failed.TrySetResult(true);
                    throw new ServiceResultException(StatusCodes.BadNoCommunication);
                };
            }
            else
            {
                raw.BeforeRead = () =>
                {
                    // the first read is the one of the interval.
                    if (Interlocked.Increment(ref reads) == 1)
                    {
                        return default;
                    }
                    failed.TrySetResult(true);
                    throw new InvalidOperationException("The device is gone.");
                };
            }
            var items = new IMonitoredItem[1];
            try
            {
                await host.RestoreMonitoredItemsAsync([StoreItem(raw.Id(SpeedPath), 1)], items, new UserIdentity())
                    .ConfigureAwait(false);
                await failed.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                Assert.That(items[0].DataChangeItem!.MinimumSamplingInterval, Is.Zero);
            }
            finally
            {
                raw.Overlays.Clear();
                raw.BeforeRead = null;
            }

            await ContinuedAsync(items[0]).ConfigureAwait(false);
            await SampledAsync(raw).ConfigureAwait(false);
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
        }

        /// <summary>
        /// The client can modify or delete a restored item before the host has read the provider for it.
        /// </summary>
        [Test]
        public async Task RestoredItemCanChangeDuringItsFirstReadAsync([Values] bool isDeleted)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            raw.BeforeRead = async () =>
            {
                // holds up the host only and not the change, which has to come first.
                if (Interlocked.Increment(ref reads) == 1)
                {
                    entered.SetResult(true);
                    await release.Task.ConfigureAwait(false);
                }
            };
            var items = new IMonitoredItem[1];
            try
            {
                // the restore does not wait for the provider.
                await host.RestoreMonitoredItemsAsync([StoreItem(raw.Id(SpeedPath), 1)], items, new UserIdentity())
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(30))
                    .ConfigureAwait(false);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                Task change = isDeleted ? DeleteRestoredAsync(host, items[0]) : ModifyAsync();
                await change.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            finally
            {
                release.SetResult(true);
                raw.BeforeRead = null;
            }

            if (isDeleted)
            {
                await SamplingStoppedAsync(raw).ConfigureAwait(false);
                return;
            }
            await ContinuedAsync(items[0]).ConfigureAwait(false);
            Assert.That(items[0].DataChangeItem!.SamplingInterval, Is.GreaterThanOrEqualTo(2000));
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);

            Task ModifyAsync()
            {
                return ModifyRestoredAsync(host, items[0], 2000);
            }
        }

        /// <summary>
        /// The filter of a restored item does not fit the node any more. When the client removes it while
        /// the host finds that out, the item is sampled nevertheless.
        /// </summary>
        [Test]
        public async Task RestoredItemIsKeptWhenItsFilterIsRemovedDuringTheCheckAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            raw.Statuses[LevelRangePath] = StatusCodes.BadNoData;
            raw.BeforeReadOf[LevelRangePath] = async () =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
            };
            var items = new IMonitoredItem[1];
            try
            {
                await host.RestoreMonitoredItemsAsync([StorePercentItem()], items, new UserIdentity())
                    .ConfigureAwait(false);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                await ModifyRestoredAsync(host, items[0], 100).WaitAsync(TimeSpan.FromSeconds(30))
                    .ConfigureAwait(false);
                release.SetResult(true);

                await ContinuedAsync(items[0]).ConfigureAwait(false);
                Assert.That(MonitoredItemBinding.Get(items[0]).IsSourceUnavailable, Is.False);
                await SampledAsync(raw).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(true);
                raw.BeforeReadOf.Clear();
                raw.Statuses.Clear();
            }
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
        }

        /// <summary>
        /// The filter of a restored item does not fit for the owner the subscription was stored with. When a
        /// session has taken the item over by the time the host knows that, the host asks for that session.
        /// </summary>
        [Test]
        public async Task RestoredItemIsKeptWhenItsSubscriberChangesDuringTheCheckAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            var subscription = new Mock<ISubscription>();
            subscription.SetupGet(value => value.Session).Returns(SubscriptionOf(client)!.Session);
            var items = new IMonitoredItem[1];
            var restored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            raw.Statuses[LevelRangePath] = StatusCodes.BadNoData;
            raw.BeforeReadOf[LevelRangePath] = async () =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    await restored.Task.ConfigureAwait(false);
                    items[0].SubscriptionCallback = subscription.Object;
                    return;
                }
                raw.Statuses.Clear();
            };
            try
            {
                await host.RestoreMonitoredItemsAsync([StorePercentItem()], items, new UserIdentity())
                    .ConfigureAwait(false);
                restored.SetResult(true);

                await ContinuedAsync(items[0]).ConfigureAwait(false);
                Assert.That(MonitoredItemBinding.Get(items[0]).IsSourceUnavailable, Is.False);
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(2));
                await SampledAsync(raw).ConfigureAwait(false);
            }
            finally
            {
                raw.BeforeReadOf.Clear();
                raw.Statuses.Clear();
            }
            await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
        }

        /// <summary>
        /// The provider can hang for some nodes. The restored items on the others are sampled nevertheless,
        /// also when many nodes hang.
        /// </summary>
        [Test]
        public async Task RestoredItemDoesNotWaitForTheReadsOfOthersAsync([Values(1, 20, 600)] int stuckItems)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            raw.BeforeReadOf[LevelPath] = async () => await release.Task.ConfigureAwait(false);
            StoredMonitoredItem[] stored =
            [
                .. Enumerable.Range(1, stuckItems).Select(id => StoreItem(raw.Id(LevelPath), (uint)id)),
                StoreItem(raw.Id(SpeedPath), (uint)stuckItems + 1)
            ];
            var items = new IMonitoredItem[stored.Length];
            try
            {
                await host.RestoreMonitoredItemsAsync(stored, items, new UserIdentity()).ConfigureAwait(false);

                await ContinuedAsync(items[^1]).ConfigureAwait(false);
                Assert.That(items[0].DataChangeItem!.MinimumSamplingInterval, Is.Zero);
            }
            finally
            {
                release.SetResult(true);
                raw.BeforeReadOf.Clear();
            }
            foreach (IMonitoredItem item in items)
            {
                await ContinuedAsync(item).ConfigureAwait(false);
                await DeleteRestoredAsync(host, item).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A provider can block the thread that calls it. The items of all stored subscriptions together hold
        /// a limited number of threads, and below that number the other items are sampled.
        /// </summary>
        [Test]
        public async Task BlockingReadsOfRestoredItemsHoldFewThreadsAsync()
        {
            const int allowed = 16;
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = HostOf(ProviderTierTestServer.RawNamespaceUri);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var restored = new List<IMonitoredItem>();
            int blocked = 0;
            raw.BeforeReadOf[LevelPath] = () =>
            {
                Interlocked.Increment(ref blocked);
                release.Task.GetAwaiter().GetResult();
                return default;
            };
            try
            {
                await RestoreAsync(LevelPath, allowed - 4).ConfigureAwait(false);
                await RestoreAsync(SpeedPath, 1).ConfigureAwait(false);
                await ContinuedAsync(restored[^1]).ConfigureAwait(false);

                await RestoreAsync(LevelPath, 2 * allowed).ConfigureAwait(false);
                // longer than it takes until each of them had its turn.
                await Task.Delay(3000).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref blocked), Is.LessThanOrEqualTo(allowed));
            }
            finally
            {
                raw.BeforeReadOf.Clear();
                release.SetResult(true);
            }
            foreach (IMonitoredItem item in restored)
            {
                await ContinuedAsync(item).ConfigureAwait(false);
                await DeleteRestoredAsync(host, item).ConfigureAwait(false);
            }

            // each item belongs to another subscription, which the server restores on its own.
            async Task RestoreAsync(string path, int count)
            {
                for (int ii = 0; ii < count; ii++)
                {
                    var items = new IMonitoredItem[1];
                    await host.RestoreMonitoredItemsAsync(
                        [StoreItem(raw.Id(path), (uint)restored.Count + 1)], items, new UserIdentity())
                        .ConfigureAwait(false);
                    restored.Add(items[0]);
                }
            }
        }

        /// <summary>
        /// Modifies an item as its client does, without a filter.
        /// </summary>
        private static async Task ModifyRestoredAsync(
            IAsyncNodeManager host,
            IMonitoredItem item,
            double samplingInterval)
        {
            using var context = new OperationContext(item);
            (_, ServiceResult[] errors) = await NodeManagerOperations.ModifyMonitoredItemsAsync(
                host,
                context,
                TimestampsToReturn.Both,
                [item],
                [
                    new MonitoredItemModifyRequest
                    {
                        MonitoredItemId = item.Id,
                        RequestedParameters = new MonitoringParameters
                        {
                            SamplingInterval = samplingInterval,
                            QueueSize = 1
                        }
                    }
                ]).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
        }

        /// <summary>
        /// The deadband of a restored item refers to the EURange a client reads, also when another node
        /// manager replaces the property.
        /// </summary>
        [Test]
        public async Task RestoredItemUsesTheReplacementOfTheEuRangeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager host = RawHost();
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new ReplacingFactory(raw.Id(LevelRangePath), CreateRange))
                ],
                timeout.Token).ConfigureAwait(false);
            var items = new IMonitoredItem[1];
            try
            {
                await host.RestoreMonitoredItemsAsync([StorePercentItem()], items, new UserIdentity(), timeout.Token)
                    .ConfigureAwait(false);

                await ContinuedAsync(items[0]).ConfigureAwait(false);
                Assert.That(items[0].DataChangeItem!.ToStorableMonitoredItem().Range, Is.EqualTo(1000));
                await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The node manager that replaces the property can tell its permissions only when it is asked for
        /// them, as for a Read of a client. When it tells none, those in its other metadata count.
        /// </summary>
        [Test]
        public async Task PermissionsOfTheReplacedEuRangeCountAsync([Values] bool denied)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider raw = m_server.RawProvider;
            IAsyncNodeManager host = RawHost();
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new ReplacingFactory(
                        raw.Id(LevelRangePath),
                        CreateRange,
                        permissions: handle => denied
                            ? new NodeMetadata(handle, handle.NodeId)
                            {
                                RolePermissions = DictionaryNodeProvider.SecretPermissions
                            }
                            : null))
                ],
                timeout.Token).ConfigureAwait(false);
            var items = new IMonitoredItem[1];
            try
            {
                await host.RestoreMonitoredItemsAsync([StorePercentItem()], items, new UserIdentity(), timeout.Token)
                    .ConfigureAwait(false);

                // without the range the filter does not fit any more.
                await ContinuedAsync(items[0], isServed: !denied).ConfigureAwait(false);
                if (!denied)
                {
                    Assert.That(items[0].DataChangeItem!.ToStorableMonitoredItem().Range, Is.EqualTo(1000));
                    await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
                }
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        private static PropertyState CreateRange(NodeId nodeId)
        {
            return new PropertyState(null)
            {
                NodeId = nodeId,
                BrowseName = QualifiedName.From(BrowseNames.EURange),
                DisplayName = LocalizedText.From(BrowseNames.EURange),
                TypeDefinitionId = VariableTypeIds.PropertyType,
                DataType = DataTypeIds.Range,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = Variant.FromStructure(new Range { Low = 0, High = 1000 })
            };
        }

        /// <summary>
        /// A restored item reports the denial of the node itself, and the provider is not read for it, although
        /// the metadata for the user grants the access.
        /// </summary>
        [Test]
        public async Task RestoredItemIsNotReadWithoutAccessToTheNodeAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = RawHost();
            raw.UserOverlays[SpeedPath] = AllowEverybody;
            raw.Overlays[SpeedPath] = DenyAccess;
            raw.ForgetReceived();
            var items = new IMonitoredItem[1];
            try
            {
                await host.RestoreMonitoredItemsAsync([StoreItem(raw.Id(SpeedPath), 1)], items, new UserIdentity())
                    .ConfigureAwait(false);
                await ContinuedAsync(items[0]).ConfigureAwait(false);
                var notifications = new Queue<MonitoredItemNotification>();
                using var context = new OperationContext(
                    new RequestHeader(), null, RequestType.Publish, RequestLifetime.None);

                items[0].DataChangeItem!.Publish(
                    context, notifications, new Queue<DiagnosticInfo>(), 1, NullLogger.Instance);

                Assert.That(notifications.Dequeue().Value.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(raw.Received, Has.No.Member("Read " + SpeedPath));
            }
            finally
            {
                raw.ClearOverlays();
                if (items[0] != null)
                {
                    await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// The provider can tell why it has no value for a restored item. The client gets the diagnostics
        /// with the first notification.
        /// </summary>
        [Test]
        public async Task FailedFirstReadOfARestoredItemKeepsItsDiagnosticsAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            IAsyncNodeManager host = RawHost();
            raw.ReadResults[SpeedPath] = new ServiceResult(StatusCodes.BadDeviceFailure);
            StoredMonitoredItem stored = StoreItem(raw.Id(SpeedPath), 1);
            stored.DiagnosticsMasks = DiagnosticsMasks.OperationAll;
            var items = new IMonitoredItem[1];
            try
            {
                await host.RestoreMonitoredItemsAsync([stored], items, new UserIdentity()).ConfigureAwait(false);
                await ContinuedAsync(items[0]).ConfigureAwait(false);
                var notifications = new Queue<MonitoredItemNotification>();
                var diagnostics = new Queue<DiagnosticInfo>();
                using var context = new OperationContext(
                    new RequestHeader { ReturnDiagnostics = (uint)DiagnosticsMasks.OperationAll },
                    null,
                    RequestType.Publish,
                    RequestLifetime.None);

                items[0].DataChangeItem!.Publish(context, notifications, diagnostics, 1, NullLogger.Instance);

                Assert.That(notifications.Dequeue().Value.StatusCode, Is.EqualTo(StatusCodes.BadDeviceFailure));
                Assert.That(diagnostics.Dequeue(), Is.Not.Null);
                Assert.That(context.StringTable.ToArray(), Has.Member(nameof(StatusCodes.BadDeviceFailure)));
            }
            finally
            {
                raw.ReadResults.Clear();
                if (items[0] != null)
                {
                    await DeleteRestoredAsync(host, items[0]).ConfigureAwait(false);
                }
            }
        }
    }
}
