// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Core.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// Certificate validation cases of the "Security Certificate Validation"
    /// and "Security Certificate Administration" conformance units that the
    /// CTT has no script for. They run the certificate manager the server uses
    /// to validate client application certificates (OPC 10000-4 §6.1.3) with
    /// a root CA, an intermediate CA and a client certificate.
    /// </summary>
    [TestFixture]
    [Category("Certificate")]
    [Category("CertificateValidator")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class CertificateValidationComplianceTests
    {
        private const string ApplicationUri = "urn:localhost:opcfoundation.org:ComplianceClient";
        private static readonly ICertificateFactory s_factory = DefaultCertificateFactory.Instance;
        private static readonly ICertificateIssuer s_issuer = DefaultCertificateIssuer.Instance;

        private static readonly Opc.Ua.Security.Certificates.CertificateValidationOptions s_acceptRevocationUnknown = new()
        {
            AcceptError = static (_, result) =>
                result.StatusCode == StatusCodes.BadCertificateRevocationUnknown ||
                result.StatusCode == StatusCodes.BadCertificateIssuerRevocationUnknown
        };

        private ITelemetryContext m_telemetry;
        private Certificate m_root;
        private Certificate m_intermediate;
        private Certificate m_leaf;
        private X509CRL m_rootCrl;
        private X509CRL m_intermediateCrl;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_root = CreateCa("CN=Compliance Root CA, O=OPC Foundation", null, 1);
            m_intermediate = CreateCa("CN=Compliance Intermediate CA, O=OPC Foundation", m_root, 0);
            m_leaf = CreateClient("CN=Compliance Client, O=OPC Foundation", m_intermediate);
            m_rootCrl = s_issuer.RevokeCertificates(m_root, null!, null!);
            m_intermediateCrl = s_issuer.RevokeCertificates(m_intermediate, null!, null!);
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            m_leaf?.Dispose();
            m_intermediate?.Dispose();
            m_root?.Dispose();
        }

        /// <summary>
        /// A client certificate issued by a CA chain whose certificates are
        /// known (issuer store) but not trusted, and which is not trusted
        /// itself, is rejected as untrusted. This is also the state after an
        /// administrator removed the CA from the trust list.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Certificate Administration | 007")]
        [Property("Compliance", "Security Administration | 007")]
        public async Task ClientOfAnUntrustedCaIsRejectedAsync()
        {
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.IssuerStore, m_root, m_rootCrl).ConfigureAwait(false);
            await AddAsync(manager.IssuerStore, m_intermediate, m_intermediateCrl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));

            // once the CA is trusted again, the same client is accepted
            await AddAsync(manager.TrustedStore, m_root, null).ConfigureAwait(false);
            validator = await manager.UpdateAsync().ConfigureAwait(false);
            result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());
        }

        /// <summary>
        /// A certificate issued by a certificate that is not a CA (no
        /// BasicConstraints cA=TRUE) is rejected even when that issuer is
        /// trusted.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Certificate Validation | 032")]
        public async Task CertificateIssuedByANonCaIsRejectedAsync()
        {
            using Certificate notCa = CreateClient("CN=Compliance Not A CA, O=OPC Foundation", m_root);
            using Certificate issuedByNotCa = CreateClient("CN=Compliance Issued By Not A CA, O=OPC Foundation", notCa);
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            await AddAsync(manager.TrustedStore, notCa, null).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, issuedByNotCa).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            TestContext.Out.WriteLine("issued by a non-CA: " + result.StatusCode);
        }

        /// <summary>
        /// The client sends its certificate with the intermediate CA (the
        /// chain of the SecureChannel and CreateSession). With the root CA
        /// trusted, the chain is complete and valid; without the intermediate
        /// in the sent chain or a store the chain is incomplete.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Certificate Validation | 055")]
        [Property("Compliance", "Security Certificate Validation | 056")]
        public async Task ChainSentByTheClientCompletesTheTrustedRootAsync()
        {
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            // the intermediate only arrives with the client chain, so its CRL
            // cannot be in the stores: accept only the (suppressible)
            // revocation-unknown status of the certificates it issued
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);
            using (var complete = new CertificateCollection { m_leaf, m_intermediate })
            {
                CertificateValidationResult result = await validator.ValidateAsync(
                    complete, options: s_acceptRevocationUnknown, ct: CancellationToken.None).ConfigureAwait(false);
                Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());
            }

            using (var incomplete = new CertificateCollection { m_leaf })
            {
                CertificateValidationResult result = await validator.ValidateAsync(
                    incomplete, options: s_acceptRevocationUnknown, ct: CancellationToken.None).ConfigureAwait(false);
                Assert.That(result.IsValid, Is.False);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
            }
        }

        /// <summary>
        /// When the client sends the CA chain, the server still checks the
        /// revocation lists it holds: an intermediate revoked by the root's CRL
        /// fails with Bad_CertificateIssuerRevoked.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Certificate Validation | 057")]
        public async Task RevocationIsCheckedForACaChainSentByTheClientAsync()
        {
            using var revoked = new CertificateCollection { m_intermediate };
            X509CRL rootCrlRevokingIntermediate = s_issuer.RevokeCertificates(m_root, [m_rootCrl], revoked);
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, rootCrlRevokingIntermediate).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            using var chain = new CertificateCollection { m_leaf, m_intermediate };
            CertificateValidationResult result = await validator.ValidateAsync(
                chain, options: s_acceptRevocationUnknown, ct: CancellationToken.None).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateIssuerRevoked));
        }

        /// <summary>
        /// The issuer is found by its key (Authority Key Identifier), not only
        /// by its name: a second CA with the same subject name but another key
        /// does not validate a certificate issued by the first one.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Certificate Validation | 058")]
        public async Task IssuerIsMatchedByAuthorityKeyIdentifierAsync()
        {
            using Certificate impostor = CreateCa(m_intermediate.Subject, m_root, 0);
            X509CRL impostorCrl = s_issuer.RevokeCertificates(impostor, null!, null!);
            Assert.That(impostor.Subject, Is.EqualTo(m_intermediate.Subject));

            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            await AddAsync(manager.IssuerStore, impostor, impostorCrl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);
            CertificateValidationResult result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False, "a same-name CA with another key must not complete the chain");

            await AddAsync(manager.IssuerStore, m_intermediate, m_intermediateCrl).ConfigureAwait(false);
            validator = await manager.UpdateAsync().ConfigureAwait(false);
            result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());
        }

        /// <summary>
        /// Two CAs that issued each other (a loop) do not hang the validation;
        /// a client issued by one of them is rejected.
        /// </summary>
        [Test]
        [CancelAfter(60000)]
        [Property("Compliance", "Security Certificate Validation | 059")]
        public async Task CaLoopIsRejectedWithoutHangingAsync()
        {
#if NET5_0_OR_GREATER
            using Certificate a0 = CreateCa("CN=Compliance Loop A, O=OPC Foundation", null, -1);
            using Certificate b = CreateCa("CN=Compliance Loop B, O=OPC Foundation", a0, -1);
            byte[] aPublicKey;
            using (var x509 = System.Security.Cryptography.X509Certificates.X509CertificateLoader
                .LoadCertificate(a0.RawData))
            {
                using System.Security.Cryptography.RSA rsa =
                    System.Security.Cryptography.X509Certificates.RSACertificateExtensions.GetRSAPublicKey(x509)!;
                aPublicKey = rsa.ExportSubjectPublicKeyInfo();
            }
            // A again, with the same key, but issued by B: A -> B -> A
            using Certificate a1 = s_factory
                .CreateCertificate(a0.Subject)
                .SetCAConstraint(-1)
                .SetIssuer(b)
                .SetRSAPublicKey(aPublicKey)
                .CreateForRSA();
            using Certificate client = CreateClient("CN=Compliance Loop Client, O=OPC Foundation", a0);

            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.IssuerStore, a1, s_issuer.RevokeCertificates(a0, null!, null!)).ConfigureAwait(false);
            await AddAsync(manager.IssuerStore, b, s_issuer.RevokeCertificates(b, null!, null!)).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, client).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            TestContext.Out.WriteLine("CA loop: " + result.StatusCode);
#else
            await Task.CompletedTask.ConfigureAwait(false);
            Assert.Ignore("Building the loop needs SubjectPublicKeyInfo export (.NET 5+).");
#endif
        }

        private static async Task<CertificateValidationResult> ValidateAsync(CertificateManager validator, Certificate certificate)
        {
            using Certificate publicOnly = Certificate.FromRawData(certificate.RawData);
            return await validator.ValidateAsync(publicOnly, ct: CancellationToken.None).ConfigureAwait(false);
        }

        private static async Task AddAsync(ICertificateStore store, Certificate certificate, X509CRL? crl)
        {
            using (Certificate publicOnly = Certificate.FromRawData(certificate.RawData))
            {
                await store.AddAsync(publicOnly).ConfigureAwait(false);
            }
            if (crl != null)
            {
                await store.AddCRLAsync(crl).ConfigureAwait(false);
            }
        }

        private static Certificate CreateCa(string subject, Certificate? issuer, int pathLength)
        {
            if (issuer == null)
            {
                return s_factory
                    .CreateCertificate(subject)
                    .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                    .SetLifeTime(24)
                    .SetCAConstraint(pathLength)
                    .SetRSAKeySize(2048)
                    .CreateForRSA();
            }
            return s_factory
                .CreateCertificate(subject)
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(24)
                .SetCAConstraint(pathLength)
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static Certificate CreateClient(string subject, Certificate issuer)
        {
            return s_factory
                .CreateApplicationCertificate(ApplicationUri, "ComplianceClient", subject, ["localhost"])
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(12)
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }
    }
}
