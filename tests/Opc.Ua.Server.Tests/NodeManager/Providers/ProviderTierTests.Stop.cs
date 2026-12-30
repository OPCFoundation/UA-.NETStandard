// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// How the server ends a raw provider that does not return from a read.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        /// <summary>
        /// The server removes or replaces a provider also when a sample never returns. The provider is
        /// stopped and disposed once that has happened, and the late sample does not follow the values of
        /// the replacement.
        /// </summary>
        [Test]
        public async Task HeldSampleDoesNotHoldUpTheRetirementAsync([Values] bool replaces)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var inner = new DictionaryNodeProvider(ReloadNamespaceUri);
            var provider = new ReadOnlyNodeProvider(inner);
            NodeManagerSlot slot = await AddProviderAsync(() => provider, timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            ((SampledNodeProviderNodeManager)HostOf(ReloadNamespaceUri)).DrainLimit = s_shortLimit;
            await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            DictionaryNodeProvider next = null!;
            using (var read = new HeldRead(inner))
            {
                await read.Entered.WaitAsync(timeout.Token).ConfigureAwait(false);
                LifecycleChange change = replaces
                    ? LifecycleChange.Replace(slot, NodeProviders.CreateFactory(
                        (_, _) => next = new DictionaryNodeProvider(ReloadNamespaceUri) { InitialSpeed = 7.0 },
                        ReloadNamespaceUri))
                    : LifecycleChange.Remove(slot);
                LifecycleResult result = await m_server.NodeManagerLifecycle
                    .ApplyAsync([change], timeout.Token).ConfigureAwait(false);
                await result.Retired.WaitAsync(timeout.Token).ConfigureAwait(false);

                Assert.That((inner.Stopped, provider.IsDisposed), Is.EqualTo((false, false)));
                if (replaces)
                {
                    Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(7.0));
                }
                inner.SetValue(SpeedPath, Variant.From(13.0));
            }
            await provider.Disposed.WaitAsync(timeout.Token).ConfigureAwait(false);

            Assert.That((provider.IsStoppedAtDispose, inner.ReadsAtStop), Is.EqualTo((true, 0)));
            if (replaces)
            {
                next.SetValue(SpeedPath, Variant.From(9.0));
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(9.0));
                await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The server stops also when a sample never returns.
        /// </summary>
        [Test]
        public async Task HeldSampleDoesNotHoldUpTheServerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            string pkiRoot = Path.Combine(Path.GetTempPath(), "ua-provider-stop-" + Guid.NewGuid().ToString("N"));
            var fixture = new ServerFixture<ProviderTierTestServer>(
                telemetry => new ProviderTierTestServer(telemetry))
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                AutoAccept = true
            };
            try
            {
                ProviderTierTestServer server = await fixture.StartAsync(pkiRoot).ConfigureAwait(false);
                ReadOnlyNodeProvider provider = server.ReadOnlyProvider;
                ((MasterNodeManager)server.CurrentInstance.NodeManager).AsyncNodeManagers
                    .OfType<SampledNodeProviderNodeManager>()
                    .First(manager => manager.NamespaceUris.Contains(ProviderTierTestServer.ReadOnlyNamespaceUri))
                    .DrainLimit = s_shortLimit;
                // the session ends with the server.
#pragma warning disable CA2000 // Dispose objects before losing scope
                Subscriber client = await Subscriber.CreateAsync(server).ConfigureAwait(false);
#pragma warning restore CA2000 // Dispose objects before losing scope
                await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
                Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
                using (var read = new HeldRead(provider.Inner))
                {
                    await read.Entered.WaitAsync(timeout.Token).ConfigureAwait(false);
                    await server.StopAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);

                    Assert.That((provider.Inner.Stopped, provider.IsDisposed), Is.EqualTo((false, false)));
                }
                await provider.Disposed.WaitAsync(timeout.Token).ConfigureAwait(false);

                Assert.That((provider.IsStoppedAtDispose, provider.Inner.ReadsAtStop), Is.EqualTo((true, 0)));
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
                if (Directory.Exists(pkiRoot))
                {
                    Directory.Delete(pkiRoot, recursive: true);
                }
            }
        }

        /// <summary>
        /// The host stops the sampling at once, also when a request ignores the cancellation. The provider
        /// stops after that request.
        /// </summary>
        [Test]
        public async Task HeldRequestDoesNotKeepTheSamplingGoingAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider provider = null!;
            NodeManagerSlot slot = await AddProviderAsync(
                () => provider = new DictionaryNodeProvider(ReloadNamespaceUri), timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            Task request;
            Task deletion;
            using (var read = new HeldRead(provider, LevelPath))
            {
                request = client.MonitorAsync(provider.Id(LevelPath));
                await read.Entered.WaitAsync(timeout.Token).ConfigureAwait(false);
                deletion = HostOf(ReloadNamespaceUri).DeleteAddressSpaceAsync(timeout.Token).AsTask();
                await SamplingStoppedAsync(provider).ConfigureAwait(false);

                Assert.That(provider.Stopped, Is.False);
            }
            await deletion.ConfigureAwait(false);

            Assert.That((provider.Stopped, provider.ReadsAtStop), Is.EqualTo((true, 0)));
            await request.ConfigureAwait(false);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// The host disposes its provider once, however often and by whom it is disposed.
        /// </summary>
        [Test]
        public async Task DisposalsOfAHostShareOneDisposalOfTheProviderAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var provider = new ReadOnlyNodeProvider(new DictionaryNodeProvider(ReloadNamespaceUri));
            NodeManagerSlot slot = await AddProviderAsync(() => provider, timeout.Token).ConfigureAwait(false);
            var host = (SampledNodeProviderNodeManager)HostOf(ReloadNamespaceUri);
            await host.DeleteAddressSpaceAsync(timeout.Token).ConfigureAwait(false);

            await Task.WhenAll(host.DisposeAsync().AsTask(), host.DisposeAsync().AsTask()).ConfigureAwait(false);
            await host.DisposeAsync().ConfigureAwait(false);

            Assert.That(provider.Disposals, Is.EqualTo(1));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
            Assert.That(provider.Disposals, Is.EqualTo(1));
        }

        /// <summary>
        /// A deletion that gave up waiting for the reads is made up for by the disposal, also when the
        /// reads have ended before that.
        /// </summary>
        [Test]
        public async Task DisposalStopsAProviderWhoseDeletionGaveUpAsync([Values] bool isCancelled)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var inner = new DictionaryNodeProvider(ReloadNamespaceUri);
            var provider = new ReadOnlyNodeProvider(inner);
            NodeManagerSlot slot = await AddProviderAsync(() => provider, timeout.Token).ConfigureAwait(false);
            await using Subscriber client = await Subscriber.CreateAsync(m_server).ConfigureAwait(false);
            var host = (SampledNodeProviderNodeManager)HostOf(ReloadNamespaceUri);
            await client.MonitorAsync(provider.Id(SpeedPath)).ConfigureAwait(false);
            Assert.That(await client.NextAsync<double>().ConfigureAwait(false), Is.EqualTo(42.0));
            using (var read = new HeldRead(inner))
            {
                await read.Entered.WaitAsync(timeout.Token).ConfigureAwait(false);
                if (isCancelled)
                {
                    using var impatient = new CancellationTokenSource(100);
                    await Assert.CatchAsync<OperationCanceledException>(
                        async () => await host.DeleteAddressSpaceAsync(impatient.Token).ConfigureAwait(false))
                        .ConfigureAwait(false);
                }
                else
                {
                    host.DrainLimit = s_shortLimit;
                    await host.DeleteAddressSpaceAsync(timeout.Token).ConfigureAwait(false);
                }
                Assert.That(inner.Stopped, Is.False);
            }
            // the reads end before the disposal.
            await Task.Delay(300, timeout.Token).ConfigureAwait(false);

            await host.DisposeAsync().ConfigureAwait(false);

            Assert.That((provider.IsDisposed, provider.IsStoppedAtDispose), Is.EqualTo((true, true)));
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// Holds the reads of a provider, or those of one node, until it is disposed.
        /// </summary>
        private sealed class HeldRead : IDisposable
        {
            public HeldRead(DictionaryNodeProvider provider, string? path = null)
            {
                if (path == null)
                {
                    provider.BeforeRead = HoldAsync;
                }
                else
                {
                    provider.BeforeReadOf[path] = HoldAsync;
                }
            }

            /// <summary>Completes when the first read is held.</summary>
            public Task Entered => m_entered.Task;

            /// <inheritdoc/>
            public void Dispose()
            {
                m_release.TrySetResult(true);
            }

            private async ValueTask HoldAsync()
            {
                m_entered.TrySetResult(true);
                await m_release.Task.ConfigureAwait(false);
            }

            private readonly TaskCompletionSource<bool> m_entered =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> m_release =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static readonly TimeSpan s_shortLimit = TimeSpan.FromMilliseconds(300);
    }
}
