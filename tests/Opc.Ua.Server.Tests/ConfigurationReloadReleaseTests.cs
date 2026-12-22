// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// The default configuration-file reload of <see cref="StandardServer"/> releases the
    /// certificate manager that loading the file created, and keeps the running server's
    /// manager. The assembly leak detector fails the run if the loaded manager's
    /// certificates stay undisposed.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class ConfigurationReloadReleaseTests
    {
        /// <summary>
        /// Reloading a saved configuration through the default path applies it and disposes
        /// the certificate manager that the load created, without a manual dispose.
        /// </summary>
        [Test]
        public Task DefaultReloadReleasesLoadedCertificateManagerAsync()
        {
            return ReloadAndAssertReleasedAsync(swapInRunningManager: false);
        }

        /// <summary>
        /// An update hook that assigns the running manager to the loaded configuration keeps
        /// the running manager alive, and the reload still releases the manager the load created.
        /// </summary>
        [Test]
        public Task ReloadReleasesLoadedManagerWhenHookSwapsInRunningManagerAsync()
        {
            return ReloadAndAssertReleasedAsync(swapInRunningManager: true);
        }

        /// <summary>
        /// A reloaded file whose trust store names a custom store type loads, validates and
        /// applies through the store providers of the running configuration.
        /// </summary>
        [Test]
        public async Task ReloadAppliesATrustStoreOfACustomStoreTypeAsync()
        {
            const string storeType = "ReloadCustom";
            const string storePath = "custom://reload-peers";
            var fixture = new ServerFixture<ReloadCaptureServer>(telemetry => new ReloadCaptureServer(telemetry))
            {
                SecurityNone = true
            };
            // Registered before the configuration exists, so the running certificate manager,
            // which validates the reloaded stores, can open the custom store type.
            fixture.CertificateStoreProviders.Add(new InMemoryStoreProvider(storeType));
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            ReloadCaptureServer server = fixture.Server;
            var runningManager = fixture.Config.CertificateManager as ICertificateStoreResolver;
            Assert.That(runningManager, Is.Not.Null);
            using (ICertificateStore probe = runningManager!.OpenCertificateStore(storePath, storeType))
            {
                Assert.That(probe, Is.InstanceOf<CertificateIdentifierCollectionStore>(),
                    "The running manager must open the custom store type.");
            }
            string filePath = Path.Combine(Path.GetTempPath(), $"reload-custom-{Guid.NewGuid():N}.xml");
            try
            {
                CertificateTrustList peers = fixture.Config.SecurityConfiguration.TrustedPeerCertificates;
                string? originalType = peers.StoreType;
                string? originalPath = peers.StorePath;
                peers.StoreType = storeType;
                peers.StorePath = storePath;
                fixture.Config.SaveToFile(filePath);
                peers.StoreType = originalType;
                peers.StorePath = originalPath;

                await server.CallDefaultReloadAsync(
                    new ConfigurationWatcherEventArgs(fixture.Config, filePath)).ConfigureAwait(false);

                Assert.That(server.UpdateCalls, Is.EqualTo(1), "The file must load with the custom store type.");
                CertificateTrustList applied = fixture.Config.SecurityConfiguration.TrustedPeerCertificates;
                Assert.That(applied.StoreType, Is.EqualTo(storeType), "The custom trust store must be applied.");
                Assert.That(applied.StorePath, Is.EqualTo(storePath));
            }
            finally
            {
                File.Delete(filePath);
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private static async Task ReloadAndAssertReleasedAsync(bool swapInRunningManager)
        {
            var fixture = new ServerFixture<ReloadCaptureServer>(telemetry => new ReloadCaptureServer(telemetry))
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            await fixture.StartAsync().ConfigureAwait(false);
            ReloadCaptureServer server = fixture.Server;
            server.SwapInRunningManager = swapInRunningManager;
            string filePath = Path.Combine(Path.GetTempPath(), $"reload-release-{Guid.NewGuid():N}.xml");
            try
            {
                fixture.Config.SaveToFile(filePath);

                for (int ii = 0; ii < 2; ii++)
                {
                    await server.CallDefaultReloadAsync(
                        new ConfigurationWatcherEventArgs(fixture.Config, filePath)).ConfigureAwait(false);

                    Assert.That(server.UpdateCalls, Is.EqualTo(ii + 1));
                    CertificateManager? loaded = server.LoadedCertificateManager;
                    Assert.That(loaded, Is.Not.Null, "Loading the configuration must create a certificate manager.");
                    Assert.That(loaded, Is.Not.SameAs(server.CertificateManager));
                    Assert.That(
                        () => loaded!.OpenCertificateStore(
                            fixture.Config.SecurityConfiguration.TrustedPeerCertificates.StorePath!).Dispose(),
                        Throws.InstanceOf<ObjectDisposedException>(),
                        "The reload must release the certificate manager the load created.");
                }

                // The running server's manager stays usable.
                using ICertificateStore store = server.CertificateManager!.OpenCertificateStore(
                    fixture.Config.SecurityConfiguration.TrustedPeerCertificates.StorePath!);
                Assert.That(store, Is.Not.Null);
            }
            finally
            {
                File.Delete(filePath);
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private sealed class ReloadCaptureServer(ITelemetryContext telemetry) : StandardServer(telemetry)
        {
            public int UpdateCalls { get; private set; }

            public CertificateManager? LoadedCertificateManager { get; private set; }

            public bool SwapInRunningManager { get; set; }

            public Task CallDefaultReloadAsync(ConfigurationWatcherEventArgs args)
            {
                return OnConfigurationChangedAsync(args, CancellationToken.None);
            }

            protected override ValueTask OnUpdateConfigurationAsync(
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                UpdateCalls++;
                LoadedCertificateManager = configuration.CertificateManager as CertificateManager;
                if (SwapInRunningManager)
                {
                    configuration.CertificateManager = CertificateManager!;
                }
                return base.OnUpdateConfigurationAsync(configuration, cancellationToken);
            }
        }

        private sealed class InMemoryStoreProvider(string storeTypeName) : ICertificateStoreProvider
        {
            public string StoreTypeName { get; } = storeTypeName;

            public bool SupportsStorePath(string storePath)
            {
                return storePath != null &&
                    storePath.StartsWith("custom://", StringComparison.OrdinalIgnoreCase);
            }

            public ICertificateStore CreateStore(ITelemetryContext telemetry)
            {
                return new CertificateIdentifierCollectionStore(telemetry);
            }
        }
    }
}
