// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Core.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;
using ValidationOptions = Opc.Ua.Security.Certificates.CertificateValidationOptions;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// Certificate validation is offline: it does not open a connection to a URL
    /// named in a certificate unless
    /// <see cref="ValidationOptions.AllowCertificateDownload"/> is set.
    /// Every certificate names its own URLs, because Windows remembers a URL.
    /// </summary>
    [TestFixture]
    [Category("CertificateValidationCore")]
    [NonParallelizable]
    public sealed class CertificateChainNetworkTests
    {
        /// <summary>
        /// The connection of a download may arrive after the validation returned.
        /// </summary>
        private static readonly TimeSpan s_quietPeriod = TimeSpan.FromSeconds(3);

        private ITelemetryContext m_telemetry = null!;
        private TemporaryCertificateManager m_pki = null!;
        private LoopbackConnectionCounter m_listener = null!;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_pki = TemporaryCertificateManager.Create(m_telemetry);
            m_listener = new LoopbackConnectionCounter();
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            await m_listener.DisposeAsync().ConfigureAwait(false);
            m_pki.Dispose();
            (m_telemetry as IDisposable)?.Dispose();
        }

        [TestCase("http")]
        [TestCase("ldap")]
        public async Task LeafOfUnknownIssuerIsValidatedOfflineAsync(string scheme)
        {
            using Certificate ca = CreateCa("Unknown CA");
            using Certificate leaf = CreateLeaf(ca, scheme);

            await AssertOfflineAsync([leaf], StatusCodes.BadCertificateChainIncomplete).ConfigureAwait(false);
        }

        [Test]
        public async Task TrustedLeafOfUnknownIssuerIsValidatedOfflineAsync()
        {
            using Certificate ca = CreateCa("Unknown CA");
            using Certificate leaf = CreateLeaf(ca);
            await AddAsync(m_pki.TrustedStore, leaf).ConfigureAwait(false);

            await AssertOfflineAsync([leaf], StatusCodes.BadCertificateChainIncomplete).ConfigureAwait(false);
        }

        [Test]
        public async Task PresentedChainWithoutRootIsValidatedOfflineAsync()
        {
            using Certificate root = CreateCa("Unknown Root");
            using Certificate ca = CreateCa("Presented CA", root);
            using Certificate leaf = CreateLeaf(ca);

            await AssertOfflineAsync([leaf, ca], StatusCodes.BadCertificateChainIncomplete)
                .ConfigureAwait(false);
        }

        [Test]
        public async Task PresentedCompleteChainIsValidatedOfflineAsync()
        {
            using Certificate root = CreateCa("Presented Root");
            using Certificate ca = CreateCa("Presented CA", root);
            using Certificate leaf = CreateLeaf(ca);

            await AssertOfflineAsync([leaf, ca, root], StatusCodes.BadCertificateUntrusted)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The presented CA has the name and key identifier of the issuer but
        /// another key, so the issuer walk is complete and the chain engine
        /// still misses the issuer.
        /// </summary>
        [Test]
        public async Task PresentedChainWithOtherIssuerKeyIsValidatedOfflineAsync()
        {
            using Certificate ca = CreateCa("Presented CA");
            using Certificate otherCa = CertificateBuilder.Create(ca.SubjectName)
                .SetCAConstraint()
                .AddExtension(ca.FindExtension<X509SubjectKeyIdentifierExtension>()!)
                .SetSerialNumber(ca.GetSerialNumber())
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate leaf = CreateLeaf(ca);

            await AssertOfflineAsync([leaf, otherCa], expected: null).ConfigureAwait(false);
        }

        [Test]
        public async Task SelfSignedLeafIsValidatedOfflineAsync()
        {
            using Certificate leaf = AddUrls(
                CertificateBuilder.Create("CN=Self Signed Leaf"), "http").SetRSAKeySize(2048).CreateForRSA();

            await AssertOfflineAsync([leaf], StatusCodes.BadCertificateUntrusted).ConfigureAwait(false);
        }

        [Test]
        public async Task TrustedChainIsValidatedOfflineAsync()
        {
            using Certificate root = CreateCa("Trusted Root");
            using Certificate ca = CreateCa("Trusted CA", root);
            using Certificate leaf = CreateLeaf(ca);
            await AddAsync(m_pki.IssuerStore, root).ConfigureAwait(false);
            await AddAsync(m_pki.TrustedStore, ca).ConfigureAwait(false);

            await AssertOfflineAsync([leaf], StatusCodes.Good).ConfigureAwait(false);
        }

        /// <summary>
        /// Shows that the listener sees a download, and that the option enables it.
        /// </summary>
        [Test]
        public async Task AllowCertificateDownloadContactsTheIssuerUrlAsync()
        {
            if (Utils.IsRunningOnMono())
            {
                Assert.Ignore("The chain engine of Mono does not download certificates.");
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                Assert.Ignore("The chain engine of macOS does not connect to the listener of this test.");
            }
            using Certificate ca = CreateCa("Unknown CA");
            using Certificate leaf = CreateLeaf(ca);
            var options = new ValidationOptions
            {
                AllowCertificateDownload = true,
                UrlRetrievalTimeout = TimeSpan.FromSeconds(10)
            };

            CertificateValidationResult result = await ValidateAsync([leaf], options).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadCertificateChainIncomplete));
            Assert.That(
                await m_listener.WaitForConnectionAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false),
                Is.True);
        }

        private async Task AssertOfflineAsync(Certificate[] chain, StatusCode? expected)
        {
            CertificateValidationResult result = await ValidateAsync(chain, null).ConfigureAwait(false);

            TestContext.Out.WriteLine(result.StatusCode);
            bool connected = await m_listener.WaitForConnectionAsync(s_quietPeriod).ConfigureAwait(false);
            Assert.That(connected, Is.False, "The validation opened a connection.");
            if (expected is { } status)
            {
                Assert.That(result.StatusCode, Is.EqualTo(status));
            }
            else
            {
                Assert.That(result.IsValid, Is.False);
            }
        }

        private async Task<CertificateValidationResult> ValidateAsync(
            Certificate[] chain,
            ValidationOptions? options)
        {
            CertificateManager manager = m_pki.Update();
            using var certificates = new CertificateCollection();
            foreach (Certificate certificate in chain)
            {
                using var publicKey = Certificate.FromRawData(certificate.RawData);
                certificates.Add(publicKey);
            }
            return await manager.ValidateAsync(certificates, options: options, ct: CancellationToken.None)
                .ConfigureAwait(false);
        }

        private static async Task AddAsync(ICertificateStore store, Certificate certificate)
        {
            using var publicKey = Certificate.FromRawData(certificate.RawData);
            await store.AddAsync(publicKey).ConfigureAwait(false);
        }

        private Certificate CreateCa(string name, Certificate? issuer = null)
        {
            ICertificateBuilder builder = AddUrls(
                CertificateBuilder.Create($"CN={name}, O={Guid.NewGuid():N}").SetCAConstraint(), "http");
            return issuer == null
                ? builder.SetRSAKeySize(2048).CreateForRSA()
                : builder.SetIssuer(issuer).SetRSAKeySize(2048).CreateForRSA();
        }

        private Certificate CreateLeaf(Certificate issuer, string scheme = "http")
        {
            return AddUrls(CertificateBuilder.Create($"CN=Leaf, O={Guid.NewGuid():N}"), scheme)
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private ICertificateBuilder AddUrls(ICertificateBuilder builder, string scheme)
        {
            string url = scheme == "ldap"
                ? $"ldap://{m_listener.Authority}/CN={Guid.NewGuid():N}?cACertificate?base"
                : $"http://{m_listener.Authority}/{Guid.NewGuid():N}";
            return builder
                .AddExtension(new[] { url }.BuildX509AuthorityInformationAccess(
                    $"http://{m_listener.Authority}/ocsp-{Guid.NewGuid():N}"))
                .AddExtension($"http://{m_listener.Authority}/{Guid.NewGuid():N}.crl"
                    .BuildX509CRLDistributionPoints());
        }
    }
}
