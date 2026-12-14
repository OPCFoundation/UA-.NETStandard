// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// Tests for custom certificate store types supplied by an <see cref="ICertificateStoreProvider"/>.
    /// </summary>
    [TestFixture]
    [Category("CertificateStore")]
    [SetCulture("en-us")]
    public class CertificateStoreTypeTest
    {
        [Test]
        public async Task CertificateStoreTypeConfigTestAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            ApplicationConfiguration appConfig = await ApplicationConfiguration
                .LoadWithStoreProvidersAsync(
                    GetConfigFile(),
                    ApplicationType.Client,
                    systemType: null,
                    telemetry,
                    [new TestStoreProvider()])
                .ConfigureAwait(false);
            int instancesCreatedWhileLoadingConfig = TestCertStore.InstancesCreated;
            Assert.That(instancesCreatedWhileLoadingConfig, Is.GreaterThan(0));
            var resolver = appConfig.CertificateManager as ICertificateStoreResolver;
            Assert.That(resolver, Is.Not.Null);
            CertificateTrustList trustedIssuers = appConfig.SecurityConfiguration
                .TrustedIssuerCertificates;
            using (ICertificateStore? trustedIssuersStore = trustedIssuers.OpenStore(telemetry, resolver))
            {
                Assert.That(trustedIssuersStore, Is.InstanceOf<TestCertStore>());
                trustedIssuersStore!.Close();
            }
            int instancesCreatedWhileOpeningAuthRootStore = TestCertStore.InstancesCreated;
            Assert.That(
                instancesCreatedWhileLoadingConfig,
                Is.LessThan(instancesCreatedWhileOpeningAuthRootStore));

            // The identifier infers Directory for the path; the resolver lets the provider claim it.
            var certificateStoreIdentifier = new CertificateStoreIdentifier(
                TestCertStore.StoreTypePrefix + @"CurrentUser\Disallowed");
            using ICertificateStore? store = certificateStoreIdentifier.OpenStore(telemetry, resolver);
            Assert.That(store, Is.InstanceOf<TestCertStore>());
            Assert.That(
                instancesCreatedWhileOpeningAuthRootStore,
                Is.LessThan(TestCertStore.InstancesCreated));
        }

        [Test]
        public void ConfigNamingCustomStoreTypeFailsWithoutProvider()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Assert.That(
                () => ApplicationConfiguration
                    .LoadAsync(GetConfigFile(), ApplicationType.Client, systemType: null, telemetry),
                Throws.InstanceOf<ServiceResultException>());
        }

        [Test]
        public void CreateStoreRejectsStoreTypeThatIsNotBuiltIn()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            Assert.That(
                () => CertificateStoreIdentifier.CreateStore(TestStoreProvider.Name, telemetry),
                Throws.ArgumentException);
        }

        [Test]
        public void CreateStoreUsesProviderForItsStoreType()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using ICertificateStore store = CertificateStoreIdentifier.CreateStore(
                TestStoreProvider.Name,
                telemetry,
                [new TestStoreProvider()]);
            Assert.That(store, Is.InstanceOf<TestCertStore>());
        }

        [Test]
        public void OpenStoreWithoutResolverOpensOnlyBuiltInStoreTypes()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var identifier = new CertificateStoreIdentifier(
                TestCertStore.StoreTypePrefix + @"CurrentUser\Disallowed",
                TestStoreProvider.Name);
            Assert.That(() => identifier.OpenStore(telemetry, storeResolver: null), Throws.ArgumentException);
        }

        [Test]
        public void CertificateManagerLetsAProviderClaimAPathTypedDirectory()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var manager = new CertificateManager(telemetry, [new TestStoreProvider()]);

            using ICertificateStore store = manager.OpenCertificateStore(
                TestCertStore.StoreTypePrefix + @"CurrentUser\Disallowed",
                CertificateStoreType.Directory,
                noPrivateKeys: false);

            Assert.That(store, Is.InstanceOf<TestCertStore>());
        }

        [Test]
        public void ProviderResolverLetsAProviderClaimAPathTypedDirectory()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var resolver = new CertificateStoreProviderResolver([new TestStoreProvider()], telemetry);

            using ICertificateStore store = resolver.OpenCertificateStore(
                TestCertStore.StoreTypePrefix + @"CurrentUser\Disallowed",
                CertificateStoreType.Directory);

            Assert.That(store, Is.InstanceOf<TestCertStore>());
        }

        [Test]
        public void ProviderResolverSkipsTheDirectoryCatchAllWhenInferringTheType()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var resolver = new CertificateStoreProviderResolver(
                [new DirectoryStoreProvider(), new TestStoreProvider()],
                telemetry);

            using ICertificateStore store = resolver.OpenCertificateStore(
                TestCertStore.StoreTypePrefix + @"CurrentUser\Disallowed");

            Assert.That(store, Is.InstanceOf<TestCertStore>());
        }

        [Test]
        public void ProviderResolverKeepsDirectoryForAPathNoProviderClaims()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var resolver = new CertificateStoreProviderResolver([new TestStoreProvider()], telemetry);
            string path = Path.Combine(Path.GetTempPath(), "CertificateStoreTypeTest", Guid.NewGuid().ToString("N"));

            try
            {
                using ICertificateStore store = resolver.OpenCertificateStore(path, CertificateStoreType.Directory);

                Assert.That(store.StoreType, Is.EqualTo(CertificateStoreType.Directory));
            }
            finally
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
        }

        [Test]
        public async Task ReloadLoadsThroughAnApplicationSuppliedManagerAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var inner = new CertificateStoreProviderResolver([new TestStoreProvider()], telemetry);
            var manager = new Mock<ICertificateManager>();
            Mock<ICertificateStoreResolver> resolver = manager.As<ICertificateStoreResolver>();
            resolver
                .Setup(r => r.OpenCertificateStore(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()))
                .Returns((string path, string? type, bool noPrivateKeys) =>
                    inner.OpenCertificateStore(path, type, noPrivateKeys));
            var running = new ApplicationConfiguration(telemetry) { CertificateManager = manager.Object };

            ICertificateStoreResolver active = running.GetActiveCertificateStoreResolver(telemetry);
            Assert.That(active, Is.SameAs(manager.Object));

            ICertificateManager? supplied = running.GetApplicationSuppliedCertificateManager();
            Assert.That(supplied, Is.SameAs(manager.Object));

            // Neither configuration lists the provider: only the manager's resolver opens the store type.
            ApplicationConfiguration loaded = await ApplicationConfiguration
                .LoadWithStoreProvidersAsync(
                    GetConfigFile(),
                    ApplicationType.Client,
                    systemType: null,
                    telemetry,
                    running.GetActiveCertificateStoreProviders(),
                    certificatePasswordProvider: null,
                    supplied,
                    CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(loaded.CertificateManager, Is.SameAs(manager.Object));
            resolver.Verify(
                r => r.OpenCertificateStore(
                    It.Is<string>(p => p.StartsWith(TestCertStore.StoreTypePrefix, StringComparison.Ordinal)),
                    It.IsAny<string?>(),
                    It.IsAny<bool>()),
                Times.AtLeastOnce());
        }

        [Test]
        public void ActiveProvidersAndResolverPreferTheAssignedManager()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var managerProvider = new RecordingStoreProvider();
            var configurationProvider = new RecordingStoreProvider();
            using var manager = new CertificateManager(telemetry, [managerProvider]);
            var configuration = new ApplicationConfiguration(telemetry) { CertificateManager = manager };
            configuration.CertificateStoreProviders.Add(configurationProvider);

            Assert.That(
                configuration.GetActiveCertificateStoreProviders(),
                Is.EqualTo(new ICertificateStoreProvider[] { managerProvider, configurationProvider }));
            Assert.That(configuration.GetApplicationSuppliedCertificateManager(), Is.Null);

            // Both name the same store type: the resolver opens the manager's backend.
            using ICertificateStore store = configuration
                .GetActiveCertificateStoreResolver(telemetry)
                .OpenCertificateStore(TestCertStore.StoreTypePrefix + @"CurrentUser\Disallowed");
            Assert.That(store, Is.InstanceOf<TestCertStore>());
            Assert.That(managerProvider.StoresCreated, Is.EqualTo(1));
            Assert.That(configurationProvider.StoresCreated, Is.Zero);
        }

        private sealed class RecordingStoreProvider : ICertificateStoreProvider
        {
            public int StoresCreated { get; private set; }

            public string StoreTypeName => TestStoreProvider.Name;

            public ICertificateStore CreateStore(ITelemetryContext telemetry)
            {
                StoresCreated++;
                return new TestCertStore(telemetry);
            }

            public bool SupportsStorePath(string storePath)
            {
                return storePath != null &&
                    storePath.StartsWith(TestCertStore.StoreTypePrefix, StringComparison.Ordinal);
            }
        }

        [Test]
        public void ActiveProvidersDoNotGrowAcrossRepeatedReloads()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var custom = new TestStoreProvider();
            var configuration = new ApplicationConfiguration(telemetry);
            configuration.CertificateStoreProviders.Add(custom);
            var managers = new List<CertificateManager>();
            try
            {
                for (int reload = 0; reload < 5; reload++)
                {
                    IReadOnlyList<ICertificateStoreProvider> active =
                        configuration.GetActiveCertificateStoreProviders();
                    Assert.That(active, Is.EqualTo(new ICertificateStoreProvider[] { custom }), $"Reload {reload}");

                    // A reload hands the providers to the loaded configuration, whose manager
                    // adds its own built-in providers, as the certificate manager factory does.
                    var manager = new CertificateManager(
                        telemetry, [.. active, new DirectoryStoreProvider(), new X509StoreProvider()]);
                    managers.Add(manager);
                    configuration = new ApplicationConfiguration(telemetry) { CertificateManager = manager };
                    foreach (ICertificateStoreProvider provider in active)
                    {
                        configuration.CertificateStoreProviders.Add(provider);
                    }
                }
            }
            finally
            {
                foreach (CertificateManager manager in managers)
                {
                    manager.Dispose();
                }
            }
        }

        [Test]
        public void ActiveResolverWithoutAManagerUsesTheConfiguredProviders()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var configuration = new ApplicationConfiguration(telemetry);
            configuration.CertificateStoreProviders.Add(new TestStoreProvider());

            using ICertificateStore store = configuration
                .GetActiveCertificateStoreResolver(telemetry)
                .OpenCertificateStore(TestCertStore.StoreTypePrefix + @"CurrentUser\Disallowed");

            Assert.That(store, Is.InstanceOf<TestCertStore>());
        }

        private static FileInfo GetConfigFile()
        {
            return new FileInfo(
                Path.Combine(
                    TestContext.CurrentContext.TestDirectory,
                    "Security",
                    "Certificates",
                    "CertificateStoreTypeTestConfig.xml"));
        }
    }

    internal sealed class TestStoreProvider : ICertificateStoreProvider
    {
        public const string Name = "testStoreType";

        public string StoreTypeName => Name;

        public ICertificateStore CreateStore(ITelemetryContext telemetry)
        {
            return new TestCertStore(telemetry);
        }

        public bool SupportsStorePath(string storePath)
        {
            return storePath != null &&
                storePath.StartsWith(TestCertStore.StoreTypePrefix, StringComparison.Ordinal);
        }
    }

    internal sealed class TestCertStore : ICertificateStore
    {
        public TestCertStore(ITelemetryContext telemetry)
        {
            s_instancesCreated++;
            m_innerStore = new X509CertificateStore(telemetry);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            m_innerStore.Dispose();
        }

        /// <inheritdoc/>
        public void Open(string location, bool noPrivateKeys)
        {
            if (location == null)
            {
                throw new ArgumentNullException(nameof(location));
            }
            if (!location.StartsWith(StoreTypePrefix, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Expected argument {nameof(location)} starting with {StoreTypePrefix}");
            }
            m_innerStore.Open(location[StoreTypePrefix.Length..], noPrivateKeys);
        }

        /// <inheritdoc/>
        public void Close()
        {
            m_innerStore.Close();
        }

        /// <inheritdoc/>
        public string StoreType => StoreTypePrefix[..^1];

        /// <inheritdoc/>
        public string StorePath => m_innerStore.StorePath;

        /// <inheritdoc/>
        public bool NoPrivateKeys => m_innerStore.NoPrivateKeys;

        /// <inheritdoc/>
        public Task AddAsync(
            Certificate certificate,
            char[]? password = null,
            CancellationToken ct = default)
        {
            return m_innerStore.AddAsync(certificate, password, ct);
        }

        /// <inheritdoc/>
        public Task<bool> DeleteAsync(string thumbprint, CancellationToken ct = default)
        {
            return m_innerStore.DeleteAsync(thumbprint, ct);
        }

        /// <inheritdoc/>
        public Task<CertificateCollection> EnumerateAsync(CancellationToken ct = default)
        {
            return m_innerStore.EnumerateAsync(ct);
        }

        /// <inheritdoc/>
        public Task<CertificateCollection> FindByThumbprintAsync(
            string thumbprint,
            CancellationToken ct = default)
        {
            return m_innerStore.FindByThumbprintAsync(thumbprint, ct);
        }

        /// <inheritdoc/>
        public bool SupportsCRLs => m_innerStore.SupportsCRLs;

        /// <inheritdoc/>
        public Task AddCRLAsync(X509CRL crl, CancellationToken ct = default)
        {
            return m_innerStore.AddCRLAsync(crl, ct);
        }

        /// <inheritdoc/>
        public Task<bool> DeleteCRLAsync(X509CRL crl, CancellationToken ct = default)
        {
            return m_innerStore.DeleteCRLAsync(crl, ct);
        }

        /// <inheritdoc/>
        public Task<X509CRLCollection> EnumerateCRLsAsync(CancellationToken ct = default)
        {
            return m_innerStore.EnumerateCRLsAsync(ct);
        }

        /// <inheritdoc/>
        public Task<X509CRLCollection> EnumerateCRLsAsync(
            Certificate issuer,
            bool validateUpdateTime = true,
            CancellationToken ct = default)
        {
            return m_innerStore.EnumerateCRLsAsync(issuer, validateUpdateTime, ct);
        }

        /// <inheritdoc/>
        public Task<StatusCode> IsRevokedAsync(
            Certificate issuer,
            Certificate certificate,
            CancellationToken ct = default)
        {
            return m_innerStore.IsRevokedAsync(issuer, certificate, ct);
        }

        /// <inheritdoc/>
        public bool SupportsLoadPrivateKey => m_innerStore.SupportsLoadPrivateKey;

        /// <inheritdoc/>
        public Task<Certificate?> LoadPrivateKeyAsync(
            string thumbprint,
            string? subjectName,
            string? applicationUri,
            NodeId certificateType,
            char[]? password,
            CancellationToken ct = default)
        {
            return m_innerStore.LoadPrivateKeyAsync(
                thumbprint,
                subjectName,
                applicationUri,
                certificateType,
                password,
                ct);
        }

        /// <inheritdoc/>
        public Task AddRejectedAsync(
            CertificateCollection certificates,
            int maxCertificates,
            CancellationToken ct = default)
        {
            return m_innerStore.AddRejectedAsync(certificates, maxCertificates, ct);
        }

        public static int InstancesCreated => s_instancesCreated;

        internal const string StoreTypePrefix = "testStoreType:";
        private readonly X509CertificateStore m_innerStore;
        private static volatile int s_instancesCreated;
    }
}
