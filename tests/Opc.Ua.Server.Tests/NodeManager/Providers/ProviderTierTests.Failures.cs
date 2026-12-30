// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// What monitored items report when a raw provider fails for their first value, or answers after the
    /// item has changed.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        /// <summary>
        /// When a provider throws while the first values of new items are read.
        /// </summary>
        public enum FirstValueFailure
        {
            /// <summary>When it is asked for the access before the read.</summary>
            BeforeTheRead,

            /// <summary>After it has read some of the nodes.</summary>
            DuringTheRead,

            /// <summary>When it is asked for the access after the read.</summary>
            AfterTheRead
        }

        /// <summary>
        /// A provider that throws for the first value of one of several new items does not fail the request. The
        /// item reports the failure, the others their values, and all of them are sampled from then on.
        /// </summary>
        [Test]
        public async Task FailedFirstValueAffectsItsItemOnlyAsync([Values] FirstValueFailure failure)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                switch (failure)
                {
                    case FirstValueFailure.BeforeTheRead:
                        // the interval of the variables is the last thing the host asks for before that.
                        raw.BeforeRead = Fail;
                        break;
                    case FirstValueFailure.DuringTheRead:
                        raw.AfterRead = _ =>
                        {
                            raw.OnlyReadable = SpeedPath;
                            return default;
                        };
                        break;
                    default:
                        raw.AfterRead = operations =>
                            operations.Span[0].Request.AttributeId == Attributes.Value ? Fail() : default;
                        break;
                }

                ArrayOf<MonitoredItemCreateResult> created = await client
                    .MonitorNodesAsync(raw.Id(SpeedPath), raw.Id(LevelPath)).ConfigureAwait(false);

                Assert.That(
                    created.ToList().ConvertAll(result => result.StatusCode),
                    Is.All.EqualTo(StatusCodes.Good));
                List<DataValue> first =
                [
                    await client.NextAsync().ConfigureAwait(false),
                    await client.NextAsync().ConfigureAwait(false)
                ];
                Assert.That(
                    first.ConvertAll(value => value.StatusCode),
                    Is.EquivalentTo(new[] { StatusCodes.Good, StatusCodes.BadUnexpectedError }));
                Assert.That(
                    first.Single(value => StatusCode.IsGood(value.StatusCode)).WrappedValue,
                    Is.EqualTo(Variant.From(42.0)));
            }
            finally
            {
                raw.BeforeRead = null;
                raw.AfterRead = null;
                raw.OnlyReadable = null;
                raw.Overlays.Clear();
            }
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));

            ValueTask Fail()
            {
                raw.Overlays[LevelPath] = _ => throw new InvalidOperationException("The device is gone.");
                return default;
            }
        }

        /// <summary>
        /// A provider can answer the read of a sample late, after a client has changed the interval of the item
        /// and the group of the new interval has sampled it. The late value does not follow the newer one, also
        /// when the item is back in its first group by then, which goes on for another item.
        /// </summary>
        [Test]
        public async Task LateSampleDoesNotFollowANewerOneAsync([Values] bool returns)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            await SamplingStoppedAsync(raw).ConfigureAwait(false);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int state = 0;
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            try
            {
                MonitoredItemCreateResult item = await client.MonitorAsync(raw.Id(SpeedPath)).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
                await client.MonitorAsync(raw.Id(LevelPath)).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(100.0));
                raw.AfterRead = async operations =>
                {
                    // a pass of the loop reads both variables.
                    if (operations.Length == 2 && Interlocked.CompareExchange(ref state, 1, 0) == 0)
                    {
                        entered.SetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                };
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

                raw.SetValue(SpeedPath, Variant.From(43.0));
                await ModifyAsync(200).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(43.0));
                if (returns)
                {
                    raw.SetValue(SpeedPath, Variant.From(44.0));
                    await ModifyAsync(50).ConfigureAwait(false);
                    Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(44.0));
                }
                raw.ForgetReceived();
                release.SetResult(true);
                await ReadAgainAsync().ConfigureAwait(false);
                raw.SetValue(SpeedPath, Variant.From(45.0));

                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(45.0));

                async Task ModifyAsync(double samplingInterval)
                {
                    MonitoredItemModifyResult modified = await client
                        .ModifyItemAsync(item.MonitoredItemId, null, samplingInterval)
                        .WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    Assert.That(modified.StatusCode, Is.EqualTo(StatusCodes.Good));
                }
            }
            finally
            {
                release.TrySetResult(true);
                raw.AfterRead = null;
                raw.SetValue(SpeedPath, Variant.From(42.0));
            }

            // the pass that was held has ended once its group has read the other variable again.
            async Task ReadAgainAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (!raw.Received.Contains("Read " + LevelPath))
                {
                    await Task.Delay(20, timeout.Token).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// A provider can hold the modification of an item until a replacement has taken the item over. The
        /// interval that the replaced provider tells does not count for the item then.
        /// </summary>
        [Test]
        public async Task ModificationHeldByTheReplacedProviderDoesNotChangeTheIntervalAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            DictionaryNodeProvider first = Create(10);
            NodeManagerSlot slot = await AddProviderAsync(() => first, timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            MonitoredItemCreateResult item = await client.MonitorAsync(first.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            Task<MonitoredItemModifyResult> modification;
            Task retired;
            try
            {
                first.AfterRead = async operations =>
                {
                    if (operations.Span[0].Request.AttributeId == Attributes.MinimumSamplingInterval)
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                };
                modification = client.ModifyItemAsync(item.MonitoredItemId, null);
                await entered.Task.WaitAsync(timeout.Token).ConfigureAwait(false);

                LifecycleResult replaced = await m_server.NodeManagerLifecycle
                    .ApplyAsync(
                        [
                            LifecycleChange.Replace(
                                slot, NodeProviders.CreateFactory((_, _) => Create(500), ReloadNamespaceUri))
                        ],
                        timeout.Token)
                    .ConfigureAwait(false);
                retired = replaced.Retired;
                Assert.That(DeclaredInterval(), Is.EqualTo(500));
            }
            finally
            {
                release.TrySetResult(true);
            }
            await modification.WaitAsync(timeout.Token).ConfigureAwait(false);

            Assert.That(DeclaredInterval(), Is.EqualTo(500));
            await retired.WaitAsync(timeout.Token).ConfigureAwait(false);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);

            static DictionaryNodeProvider Create(double interval)
            {
                var provider = new DictionaryNodeProvider(ReloadNamespaceUri);
                provider.MinimumSamplingIntervals[SpeedPath] = interval;
                return provider;
            }

            double DeclaredInterval()
            {
                IMonitoredItem monitoredItem = NodeManagerGenerationRegistry.Of(m_server.CurrentInstance)
                    .GetRegistered(HostOf(ReloadNamespaceUri))
                    .MonitoredItems.Keys.Single();
                return ((DataChangeMonitoredItem)monitoredItem.DataChangeItem!).DeclaredMinimumInterval;
            }
        }
    }
}
