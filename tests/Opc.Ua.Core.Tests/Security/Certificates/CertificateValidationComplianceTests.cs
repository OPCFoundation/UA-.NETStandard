// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
        /// trusted. The issuer has the KeyUsage of a CA and a CRL, so that only
        /// BasicConstraints differs from the accepted cA=TRUE issuer.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Certificate Validation | 032")]
        public async Task CertificateIssuedByANonCaIsRejectedAsync()
        {
            CertificateValidationResult result = await ValidateIssuedByAsync(isCa: true).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());

            result = await ValidateIssuedByAsync(isCa: false).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            // a certificate without cA=TRUE is never used as an issuer, so the chain ends
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));

            async Task<CertificateValidationResult> ValidateIssuedByAsync(bool isCa)
            {
                using Certificate issuer = s_factory
                    .CreateCertificate("CN=Compliance Basic Constraints Issuer, O=OPC Foundation")
                    .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                    .SetLifeTime(24)
                    .AddExtension(new X509BasicConstraintsExtension(isCa, false, 0, true))
                    .AddExtension(new X509KeyUsageExtension(
                        X509KeyUsageFlags.DigitalSignature |
                        X509KeyUsageFlags.KeyCertSign |
                        X509KeyUsageFlags.CrlSign,
                        true))
                    .SetIssuer(m_root)
                    .SetRSAKeySize(2048)
                    .CreateForRSA();
                using Certificate client = CreateClient(
                    "CN=Compliance Basic Constraints Client, O=OPC Foundation", issuer);
                using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
                await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
                await AddAsync(
                    manager.TrustedStore,
                    issuer,
                    s_issuer.RevokeCertificates(issuer, null!, null!)).ConfigureAwait(false);
                CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);
                return await ValidateAsync(validator, client).ConfigureAwait(false);
            }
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
        public async Task CaLoopIsRejectedWithoutHangingAsync(CancellationToken ct)
        {
#if NET5_0_OR_GREATER
            using Certificate a0 = CreateCa("CN=Compliance Loop A, O=OPC Foundation", null, -1);
            using Certificate b = CreateCa("CN=Compliance Loop B, O=OPC Foundation", a0, -1);
            byte[] aPublicKey;
            using (X509Certificate2 x509 = X509CertificateLoader.LoadCertificate(a0.RawData))
            {
                using RSA rsa = RSACertificateExtensions.GetRSAPublicKey(x509)!;
                aPublicKey = rsa.ExportSubjectPublicKeyInfo();
            }
            // A again, with the same key and serial number (both are in the
            // AuthorityKeyIdentifier of what A issued), but issued by B: A -> B -> A
            using Certificate a1 = s_factory
                .CreateCertificate(a0.Subject)
                .SetSerialNumber(a0.GetSerialNumber())
                .SetCAConstraint(-1)
                .SetIssuer(b)
                .SetRSAPublicKey(aPublicKey)
                .CreateForRSA();
            using Certificate client = CreateClient("CN=Compliance Loop Client, O=OPC Foundation", a0);

            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.IssuerStore, a1, s_issuer.RevokeCertificates(a0, null!, null!)).ConfigureAwait(false);
            await AddAsync(manager.IssuerStore, b, s_issuer.RevokeCertificates(b, null!, null!)).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            // the issuer walk goes round the loop once and stops
            var issuers = new List<CertificateIssuerReference>();
            try
            {
                await validator.GetIssuersAsync(client, issuers, ct).ConfigureAwait(false);
                Assert.That(
                    issuers.Select(i => i.Certificate.Thumbprint),
                    Is.EqualTo(new[] { a1.Thumbprint, b.Thumbprint }));
            }
            finally
            {
                issuers.ForEach(i => i.Certificate.Dispose());
            }

            CertificateValidationResult result = await ValidateAsync(validator, client, ct).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            TestContext.Out.WriteLine("CA loop: " + result.StatusCode);
#else
            ct.ThrowIfCancellationRequested();
            await Task.CompletedTask.ConfigureAwait(false);
            Assert.Ignore("Building the loop needs SubjectPublicKeyInfo export (.NET 5+).");
#endif
        }

        /// <summary>
        /// A trusted SHA-1 signed client certificate is rejected by default and
        /// accepted only after the administrator allowed SHA-1 (and, for the
        /// 1024 bit key, the short key).
        /// </summary>
        [TestCase(1024)]
        [TestCase(2048)]
        [Property("Compliance", "Security Certificate Validation | 049")]
        [Property("Compliance", "Security Certificate Validation | 050")]
        public async Task Sha1CertificateIsRejectedUnlessTheAdministratorAllowsItAsync(int keySize)
        {
            using Certificate certificate = CreateSha1Certificate(keySize);
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, certificate, null).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);
            using var chain = new CertificateCollection { certificate };

            CertificateValidationResult result = await validator.ValidateAsync(
                chain, options: CreateOptions(rejectSha1: true), ct: CancellationToken.None).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificatePolicyCheckFailed));

            result = await validator.ValidateAsync(
                chain, options: CreateOptions(rejectSha1: false), ct: CancellationToken.None).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());

            Opc.Ua.Security.Certificates.CertificateValidationOptions CreateOptions(bool rejectSha1)
            {
                return new()
                {
                    MinimumCertificateKeySize = (ushort)keySize,
                    RejectSHA1SignedCertificates = rejectSha1
                };
            }
        }

        private static async Task<CertificateValidationResult> ValidateAsync(
            CertificateManager validator,
            Certificate certificate,
            CancellationToken ct = default)
        {
            using Certificate publicOnly = Certificate.FromRawData(certificate.RawData);
            return await validator.ValidateAsync(publicOnly, ct: ct).ConfigureAwait(false);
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

        /// <summary>
        /// Creates a self-signed application certificate with a SHA-1 signature.
        /// The .NET signature generators refuse SHA-1, so the test brings its own.
        /// </summary>
        private static Certificate CreateSha1Certificate(int keySize)
        {
            using var rsa = RSA.Create(keySize);
            var request = new CertificateRequest(
                "CN=Compliance SHA-1 Client, O=OPC Foundation",
                rsa,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature |
                X509KeyUsageFlags.NonRepudiation |
                X509KeyUsageFlags.KeyEncipherment |
                X509KeyUsageFlags.DataEncipherment |
                X509KeyUsageFlags.KeyCertSign,
                true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            using X509Certificate2 x509 = request.Create(
                request.SubjectName,
                new Sha1RsaSignatureGenerator(rsa),
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddYears(1),
                [1, 2, 3, 4, 5, 6, 7, 8]);
            return Certificate.FromRawData(x509.RawData);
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

        private sealed class Sha1RsaSignatureGenerator : X509SignatureGenerator
        {
            public Sha1RsaSignatureGenerator(RSA rsa)
            {
                m_rsa = rsa;
            }

            public override byte[] GetSignatureAlgorithmIdentifier(HashAlgorithmName hashAlgorithm)
            {
                // AlgorithmIdentifier { sha1WithRSAEncryption (1.2.840.113549.1.1.5), NULL }
                return [0x30, 0x0D, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x05, 0x05, 0x00];
            }

            public override byte[] SignData(byte[] data, HashAlgorithmName hashAlgorithm)
            {
                return m_rsa.SignData(data, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
            }

            protected override PublicKey BuildPublicKey()
            {
                return CreateForRSA(m_rsa, RSASignaturePadding.Pkcs1).PublicKey;
            }

            private readonly RSA m_rsa;
        }
    }
}
