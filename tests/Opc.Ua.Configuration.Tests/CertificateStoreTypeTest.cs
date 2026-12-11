// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2007: tests run without a SynchronizationContext; ConfigureAwait(false)
// adds noise without a behavioural benefit. Disabled file-level for the suite.
#pragma warning disable CA2007
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Configuration.Tests
{
    /// <summary>
    /// Tests for the custom certificate store config extensions.
    /// </summary>
    [TestFixture]
    [Category("CertificateStore")]
    [SetCulture("en-us")]
    public class CertificateStoreTypeTest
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
        public async Task CertificateStoreTypeNoConfigTestAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();

            var application = new ApplicationInstance(telemetry) { ApplicationName = "Application" };
            await using (application.ConfigureAwait(false))
            {
                application.CertificateStoreProviders.Add(new TestStoreProvider());
                string appStorePath = m_tempPath + Path.DirectorySeparatorChar + "own";
                string trustedStorePath = m_tempPath + Path.DirectorySeparatorChar + "trusted";
                string issuerStorePath = m_tempPath + Path.DirectorySeparatorChar + "issuer";
                string trustedUserStorePath = m_tempPath + Path.DirectorySeparatorChar + "trustedUser";
                string issuerUserStorePath = m_tempPath + Path.DirectorySeparatorChar + "userIssuer";

                IApplicationConfigurationBuilderSecurityOptionStores appConfigBuilder = application
                    .Build(
                        applicationUri: "urn:localhost:CertStoreTypeTest",
                        productUri: "uri:opcfoundation.org:Tests:CertStoreTypeTest")
                    .AsClient()
                    .AddSecurityConfigurationStores(
                        subjectName: "CN=CertStoreTypeTest, O=OPC Foundation",
                        appRoot: TestCertStore.StoreTypePrefix + appStorePath,
                        trustedRoot: TestCertStore.StoreTypePrefix + trustedStorePath,
                        issuerRoot: TestCertStore.StoreTypePrefix + issuerStorePath)
                    .AddSecurityConfigurationUserStore(
                        trustedRoot: TestCertStore.StoreTypePrefix + trustedUserStorePath,
                        issuerRoot: TestCertStore.StoreTypePrefix + issuerUserStorePath);

                // patch custom stores before creating the config
                ApplicationConfiguration appConfig = await appConfigBuilder.CreateAsync()
                    .ConfigureAwait(false);

                bool certOK = await application.CheckApplicationInstanceCertificatesAsync(true)
                    .ConfigureAwait(false);
                Assert.That(certOK, Is.True);

                int instancesCreatedWhileLoadingConfig = TestCertStore.InstancesCreated;
                Assert.That(instancesCreatedWhileLoadingConfig, Is.GreaterThan(0));
                Assert.That(
                    appConfig.SecurityConfiguration.TrustedPeerCertificates.StoreType,
                    Is.EqualTo(TestStoreProvider.Name));

                var resolver = appConfig.CertificateManager as ICertificateStoreResolver;
                Assert.That(resolver, Is.Not.Null);
                await OpenCertStoreAsync(
                    appConfig.SecurityConfiguration.TrustedIssuerCertificates, telemetry, resolver)
                    .ConfigureAwait(false);
                await OpenCertStoreAsync(
                    appConfig.SecurityConfiguration.TrustedPeerCertificates, telemetry, resolver)
                    .ConfigureAwait(false);
                await OpenCertStoreAsync(
                    appConfig.SecurityConfiguration.UserIssuerCertificates!, telemetry, resolver)
                    .ConfigureAwait(false);
                await OpenCertStoreAsync(
                    appConfig.SecurityConfiguration.TrustedUserCertificates!, telemetry, resolver)
                    .ConfigureAwait(false);

                int instancesCreatedWhileOpeningAuthRootStore = TestCertStore.InstancesCreated;
                Assert.That(
                    instancesCreatedWhileLoadingConfig,
                    Is.LessThan(instancesCreatedWhileOpeningAuthRootStore));
                var certificateStoreIdentifier = new CertificateStoreIdentifier(
                    TestCertStore.StoreTypePrefix + trustedUserStorePath);
                using ICertificateStore? store = certificateStoreIdentifier.OpenStore(telemetry, resolver);
                Assert.That(store, Is.InstanceOf<TestCertStore>());
                Assert.That(
                    instancesCreatedWhileOpeningAuthRootStore,
                    Is.LessThan(TestCertStore.InstancesCreated));
            }
        }

        [Test]
        public async Task CustomRootKeepsItsAddressWithoutADefaultLeafAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var application = new ApplicationInstance(telemetry) { ApplicationName = "Application" };
            await using (application.ConfigureAwait(false))
            {
                application.CertificateStoreProviders.Add(new DirectoryStoreProvider());
                application.CertificateStoreProviders.Add(new TestStoreProvider());
                string root = TestCertStore.StoreTypePrefix + m_tempPath + Path.DirectorySeparatorChar + "production-ca";

                ApplicationConfigurationBuilder builder = (ApplicationConfigurationBuilder)application
                    .Build(
                        applicationUri: "urn:localhost:CertStoreTypeTest",
                        productUri: "uri:opcfoundation.org:Tests:CertStoreTypeTest");
                builder
                    .AsClient()
                    .AddSecurityConfigurationStores(
                        subjectName: "CN=CertStoreTypeTest, O=OPC Foundation",
                        appRoot: root,
                        trustedRoot: root,
                        issuerRoot: root);

                SecurityConfiguration security = builder.ApplicationConfiguration.SecurityConfiguration;
                Assert.Multiple(() =>
                {
                    Assert.That(security.ApplicationCertificates[0].StorePath, Is.EqualTo(root));
                    Assert.That(security.ApplicationCertificates[0].StoreType, Is.EqualTo(TestStoreProvider.Name));
                    Assert.That(security.TrustedPeerCertificates.StorePath, Is.EqualTo(root));
                    Assert.That(security.TrustedIssuerCertificates.StorePath, Is.EqualTo(root));
                });
            }
        }

        private static async Task OpenCertStoreAsync(
            CertificateTrustList trustList,
            ITelemetryContext telemetry,
            ICertificateStoreResolver? resolver)
        {
            using ICertificateStore trustListStore = trustList.OpenStore(telemetry, resolver)!;
            Assert.That(trustListStore, Is.InstanceOf<TestCertStore>());
            using CertificateCollection certs = await trustListStore.EnumerateAsync()
                .ConfigureAwait(false);
            X509CRLCollection crls = await trustListStore.EnumerateCRLsAsync()
                .ConfigureAwait(false);
            trustListStore.Close();
        }

        private string m_tempPath;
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
        public const string StoreTypePrefix = "testStoreType:";

        public TestCertStore(ITelemetryContext telemetry)
        {
            InstancesCreated++;
            m_innerStore = new DirectoryCertificateStore(true, telemetry);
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
        public Task AddCRL(X509CRL crl)
        {
            return m_innerStore.AddCRLAsync(crl);
        }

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

        public static int InstancesCreated { get; set; }
        private readonly DirectoryCertificateStore m_innerStore;
    }
}
