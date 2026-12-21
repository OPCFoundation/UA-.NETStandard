// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// Tests for custom certificate store types supplied through
    /// <see cref="ApplicationConfiguration.CertificateStoreProviders"/>, without the
    /// static store-type registry.
    /// </summary>
    /// <remarks>
    /// The store type used here is never registered with the static registry, so it
    /// opens only through the providers.
    /// </remarks>
    [TestFixture]
    [Category("CertificateStore")]
    [SetCulture("en-us")]
    public class CertificateStoreProvidersTests
    {
        [SetUp]
        public void SetUp()
        {
            m_tempPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(m_tempPath);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(m_tempPath, true);
        }

        [Test]
        public async Task LoadWithStoreProvidersValidatesACustomStoreTypeAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var provider = new ProviderOnlyStoreProvider();

            ApplicationConfiguration appConfig = await ApplicationConfiguration
                .LoadWithStoreProvidersAsync(
                    WriteConfigFile(),
                    ApplicationType.Client,
                    systemType: null,
                    telemetry,
                    [provider])
                .ConfigureAwait(false);

            int createdWhileLoading = provider.StoresCreated;
            Assert.That(createdWhileLoading, Is.GreaterThan(0));
            Assert.That(appConfig.CertificateStoreProviders, Does.Contain(provider));

            // The manager the configuration creates on demand receives the providers.
            var resolver = appConfig.CertificateManager as ICertificateStoreResolver;
            Assert.That(resolver, Is.Not.Null);
            CertificateTrustList issuers = appConfig.SecurityConfiguration.TrustedIssuerCertificates;
            using ICertificateStore store = resolver!.OpenCertificateStore(issuers.StorePath!, issuers.StoreType);
            Assert.That(store, Is.InstanceOf<CertificateIdentifierCollectionStore>());
            Assert.That(provider.StoresCreated, Is.GreaterThan(createdWhileLoading));
        }

        [Test]
        public void LoadWithoutStoreProvidersRejectsTheCustomStoreType()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();

            Assert.That(
                () => ApplicationConfiguration.LoadAsync(
                    WriteConfigFile(),
                    ApplicationType.Client,
                    systemType: null,
                    telemetry),
                Throws.TypeOf<ServiceResultException>());
        }

        [Test]
        public async Task ValidateOpensCustomStoresThroughTheConfiguredProvidersAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var provider = new ProviderOnlyStoreProvider();
            var configuration = new ApplicationConfiguration(telemetry)
            {
                ApplicationName = "ProviderTest",
                ApplicationUri = "urn:localhost:ProviderTest",
                ApplicationType = ApplicationType.Client,
                SecurityConfiguration = new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = ProviderOnlyStoreProvider.Name,
                        StorePath = ProviderOnlyStoreProvider.Prefix + "own",
                        SubjectName = "CN=ProviderTest"
                    },
                    TrustedPeerCertificates = new CertificateTrustList
                    {
                        StoreType = ProviderOnlyStoreProvider.Name,
                        StorePath = ProviderOnlyStoreProvider.Prefix + "trusted"
                    },
                    TrustedIssuerCertificates = new CertificateTrustList
                    {
                        StoreType = ProviderOnlyStoreProvider.Name,
                        StorePath = ProviderOnlyStoreProvider.Prefix + "issuer"
                    },
                    RejectedCertificateStore = new CertificateStoreIdentifier(
                        Path.Combine(m_tempPath, "rejected"))
                },
                ClientConfiguration = new ClientConfiguration()
            };
            configuration.CertificateStoreProviders.Add(provider);

            await configuration.ValidateAsync(ApplicationType.Client).ConfigureAwait(false);

            Assert.That(provider.StoresCreated, Is.GreaterThan(0));
        }

        [Test]
        public void ConfigurationCreatedFromATemplateSharesItsProviders()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var provider = new ProviderOnlyStoreProvider();
            var template = new ApplicationConfiguration(telemetry);
            template.CertificateStoreProviders.Add(provider);

            var copy = new ApplicationConfiguration(template);

            Assert.That(copy.CertificateStoreProviders, Is.SameAs(template.CertificateStoreProviders));
        }

        [Test]
        public void CertificateManagerLetsAProviderClaimAPathTypedDirectory()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var manager = new CertificateManager(telemetry, [new ProviderOnlyStoreProvider()]);

            using ICertificateStore store = manager.OpenCertificateStore(
                ProviderOnlyStoreProvider.Prefix + "peers",
                CertificateStoreType.Directory,
                noPrivateKeys: false);

            Assert.That(store, Is.InstanceOf<CertificateIdentifierCollectionStore>());
        }

        [Test]
        public void ProviderResolverLetsAProviderClaimAPathTypedDirectory()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var resolver = new CertificateStoreProviderResolver([new ProviderOnlyStoreProvider()], telemetry);

            using ICertificateStore store = resolver.OpenCertificateStore(
                ProviderOnlyStoreProvider.Prefix + "peers",
                CertificateStoreType.Directory);

            Assert.That(store, Is.InstanceOf<CertificateIdentifierCollectionStore>());
        }

        [Test]
        public void ProviderResolverSkipsTheDirectoryCatchAllWhenInferringTheType()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var resolver = new CertificateStoreProviderResolver(
                [new DirectoryStoreProvider(), new ProviderOnlyStoreProvider()],
                telemetry);

            using ICertificateStore store = resolver.OpenCertificateStore(ProviderOnlyStoreProvider.Prefix + "peers");

            Assert.That(store, Is.InstanceOf<CertificateIdentifierCollectionStore>());
        }

        [Test]
        public void ProviderResolverKeepsDirectoryForAPathNoProviderClaims()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var resolver = new CertificateStoreProviderResolver([new ProviderOnlyStoreProvider()], telemetry);
            string path = Path.Combine(m_tempPath, "directory");

            using ICertificateStore store = resolver.OpenCertificateStore(path, CertificateStoreType.Directory);

            Assert.That(store.StoreType, Is.EqualTo(CertificateStoreType.Directory));
        }

        [Test]
        public async Task ReloadLoadsThroughAnApplicationSuppliedManagerAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var inner = new CertificateStoreProviderResolver([new ProviderOnlyStoreProvider()], telemetry);
            var manager = new Mock<ICertificateManager>();
            Mock<ICertificateStoreResolver> resolver = manager.As<ICertificateStoreResolver>();
            resolver
                .Setup(r => r.OpenCertificateStore(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()))
                .Returns((string path, string? type, bool noPrivateKeys) =>
                    inner.OpenCertificateStore(path, type, noPrivateKeys));
            var running = new ApplicationConfiguration(telemetry) { CertificateManager = manager.Object };

            Assert.That(running.GetActiveCertificateStoreResolver(telemetry), Is.SameAs(manager.Object));
            ICertificateManager? supplied = running.GetApplicationSuppliedCertificateManager();
            Assert.That(supplied, Is.SameAs(manager.Object));

            // Neither configuration lists the provider: only the manager's resolver opens the store type.
            ApplicationConfiguration loaded = await ApplicationConfiguration
                .LoadWithStoreProvidersAsync(
                    WriteConfigFile(),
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
                    It.Is<string>(p => p.StartsWith(ProviderOnlyStoreProvider.Prefix, StringComparison.Ordinal)),
                    It.IsAny<string?>(),
                    It.IsAny<bool>()),
                Times.AtLeastOnce());
        }

        [Test]
        public void ActiveProvidersAndResolverPreferTheAssignedManager()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var managerProvider = new ProviderOnlyStoreProvider();
            var configurationProvider = new ProviderOnlyStoreProvider();
            using var manager = new CertificateManager(telemetry, [managerProvider]);
            var configuration = new ApplicationConfiguration(telemetry) { CertificateManager = manager };
            configuration.CertificateStoreProviders.Add(configurationProvider);

            // Both name the same store type: only the manager's provider is kept.
            Assert.That(
                configuration.GetActiveCertificateStoreProviders(),
                Is.EqualTo(new ICertificateStoreProvider[] { managerProvider }));
            Assert.That(configuration.GetApplicationSuppliedCertificateManager(), Is.Null);

            // The running manager validates reloaded stores itself.
            ICertificateStoreResolver resolver = configuration.GetActiveCertificateStoreResolver(telemetry);
            Assert.That(resolver, Is.SameAs(manager));
            using ICertificateStore store = resolver.OpenCertificateStore(ProviderOnlyStoreProvider.Prefix + "peers");
            Assert.That(store, Is.InstanceOf<CertificateIdentifierCollectionStore>());
            Assert.That(managerProvider.StoresCreated, Is.EqualTo(1));
            Assert.That(configurationProvider.StoresCreated, Is.Zero);
        }

        [Test]
        public void ActiveResolverRejectsAStoreTypeTheRunningManagerCannotOpen()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using var manager = new CertificateManager(telemetry);
            var configuration = new ApplicationConfiguration(telemetry) { CertificateManager = manager };

            // Added after the manager was created: the manager never received it.
            configuration.CertificateStoreProviders.Add(new ProviderOnlyStoreProvider());

            Assert.That(
                () => configuration.GetActiveCertificateStoreResolver(telemetry).OpenCertificateStore(
                    ProviderOnlyStoreProvider.Prefix + "peers",
                    ProviderOnlyStoreProvider.Name),
                Throws.ArgumentException);
        }

        [Test]
        public void ActiveProvidersKeepAConfiguredBuiltInProvider()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var directory = new DirectoryStoreProvider(restrictPrivateKeyAccess: false);
            using var manager = new CertificateManager(
                telemetry,
                [directory, new DirectoryStoreProvider(), new X509StoreProvider()]);
            var configuration = new ApplicationConfiguration(telemetry) { CertificateManager = manager };

            IReadOnlyList<ICertificateStoreProvider> active = configuration.GetActiveCertificateStoreProviders();

            Assert.That(active, Does.Contain(directory));
            Assert.That(active.Count(p => p.StoreTypeName == CertificateStoreType.Directory), Is.EqualTo(1));
            Assert.That(active.Count(p => p.StoreTypeName == CertificateStoreType.X509Store), Is.EqualTo(1));
        }

        [Test]
        public void CertificateManagerKeepsAnExplicitDirectoryNoProviderClaims()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            // The default manager providers include the built-in X509 provider.
            using var manager = new CertificateManager(telemetry);
            // The built-in inference maps this path to the OS store when no type is given.
            const string x509LikePath = @"CurrentUser\My";

            Assert.That(manager.ResolveStoreType(x509LikePath, storeType: null), Is.EqualTo(CertificateStoreType.X509Store));
            Assert.That(
                manager.ResolveStoreType(x509LikePath, CertificateStoreType.Directory),
                Is.EqualTo(CertificateStoreType.Directory));
            Assert.That(
                manager.ResolveStoreType(ProviderOnlyStoreProvider.Prefix + "peers", CertificateStoreType.Directory),
                Is.EqualTo(CertificateStoreType.Directory),
                "Without a provider that claims it, the path stays Directory.");
        }

        [Test]
        public void ProviderResolverKeepsAnExplicitDirectoryForAnX509LikePath()
        {
            Assert.That(
                CertificateStoreProviderResolver.FindClaimingStoreType(
                    @"CurrentUser\My",
                    [new DirectoryStoreProvider(), new X509StoreProvider(), new ProviderOnlyStoreProvider()]),
                Is.Null);
            Assert.That(
                CertificateStoreProviderResolver.FindClaimingStoreType(
                    ProviderOnlyStoreProvider.Prefix + "peers",
                    [new DirectoryStoreProvider(), new X509StoreProvider(), new ProviderOnlyStoreProvider()]),
                Is.EqualTo(ProviderOnlyStoreProvider.Name));
        }

        [Test]
        public void ActiveProvidersDoNotGrowAcrossRepeatedReloads()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var custom = new ProviderOnlyStoreProvider();
            var configuration = new ApplicationConfiguration(telemetry);
            configuration.CertificateStoreProviders.Add(custom);
            var managers = new List<CertificateManager>();
            try
            {
                for (int reload = 0; reload < 5; reload++)
                {
                    IReadOnlyList<ICertificateStoreProvider> active =
                        configuration.GetActiveCertificateStoreProviders();
                    Assert.That(active[0], Is.SameAs(custom), $"Reload {reload}");
                    // One provider per store type: the custom one, then Directory and X509Store
                    // once a manager exists.
                    Assert.That(active, Has.Count.EqualTo(reload == 0 ? 1 : 3), $"Reload {reload}");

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
            configuration.CertificateStoreProviders.Add(new ProviderOnlyStoreProvider());

            using ICertificateStore store = configuration
                .GetActiveCertificateStoreResolver(telemetry)
                .OpenCertificateStore(ProviderOnlyStoreProvider.Prefix + "peers");

            Assert.That(store, Is.InstanceOf<CertificateIdentifierCollectionStore>());
        }

        /// <summary>
        /// Writes a copy of the store-type test configuration that names the provider-only
        /// store type instead of the registered one.
        /// </summary>
        private FileInfo WriteConfigFile()
        {
            string source = Path.Combine(
                TestContext.CurrentContext.TestDirectory,
                "Security",
                "Certificates",
                "CertificateStoreTypeTestConfig.xml");
            string target = Path.Combine(m_tempPath, "ProviderOnlyStoreTypeConfig.xml");
            File.WriteAllText(
                target,
                string.Join(
                    ProviderOnlyStoreProvider.Name,
                    File.ReadAllText(source).Split(["testStoreType"], StringSplitOptions.None)));
            return new FileInfo(target);
        }

        private string m_tempPath = null!;

        /// <summary>
        /// A provider whose store type is never registered with the static registry.
        /// </summary>
        private sealed class ProviderOnlyStoreProvider : ICertificateStoreProvider
        {
            public const string Name = "providerOnlyStoreType";

            public const string Prefix = Name + ":";

            public int StoresCreated { get; private set; }

            public string StoreTypeName => Name;

            public ICertificateStore CreateStore(ITelemetryContext telemetry)
            {
                StoresCreated++;
                return new CertificateIdentifierCollectionStore(telemetry);
            }

            public bool SupportsStorePath(string storePath)
            {
                return storePath != null && storePath.StartsWith(Prefix, StringComparison.Ordinal);
            }
        }
    }
}
