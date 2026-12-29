// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Core.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;
using X509AuthorityKeyIdentifierExtension = Opc.Ua.Security.Certificates.X509AuthorityKeyIdentifierExtension;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// Creation of certificates and CRLs with ML-DSA (FIPS 204) keys and
    /// their validation by the certificate manager: self-signed certificates,
    /// certificates issued by a root CA and by an intermediate CA, and
    /// revocation with CRLs signed with ML-DSA.
    /// </summary>
    [TestFixture]
    [Category("Certificate")]
    [Category("CertificateValidator")]
    [Category("MLDsa")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class MLDsaCertificateValidationTests
    {
        private const string ApplicationUri = "urn:localhost:opcfoundation.org:MLDsaClient";
        private static readonly ICertificateFactory s_factory = DefaultCertificateFactory.Instance;
        private static readonly ICertificateIssuer s_issuer = DefaultCertificateIssuer.Instance;

        private ITelemetryContext m_telemetry = null!;
        private Certificate m_root = null!;
        private Certificate m_intermediate = null!;
        private Certificate m_leaf = null!;
        private Certificate m_rootIssuedLeaf = null!;
        private Certificate m_selfSigned = null!;
        private X509CRL m_rootCrl = null!;
        private X509CRL m_intermediateCrl = null!;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            if (!MLDsaUtils.IsSupported)
            {
                return;
            }

            m_root = CreateCa("CN=ML-DSA Root CA, O=OPC Foundation", null, 1);
            m_intermediate = CreateCa("CN=ML-DSA Intermediate CA, O=OPC Foundation", m_root, 0);
            m_leaf = CreateApplication("CN=ML-DSA Client, O=OPC Foundation", m_intermediate);
            m_rootIssuedLeaf = CreateApplication("CN=ML-DSA Root Issued Client, O=OPC Foundation", m_root);
            m_selfSigned = CreateApplication("CN=ML-DSA Self Signed Client, O=OPC Foundation", null);
            m_rootCrl = s_issuer.RevokeCertificates(m_root, null!, null!);
            m_intermediateCrl = s_issuer.RevokeCertificates(m_intermediate, null!, null!);
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            m_selfSigned?.Dispose();
            m_rootIssuedLeaf?.Dispose();
            m_leaf?.Dispose();
            m_intermediate?.Dispose();
            m_root?.Dispose();
        }

        [SetUp]
        public void SetUp()
        {
            if (!MLDsaUtils.IsSupported)
            {
                Assert.Ignore("ML-DSA is not supported on this platform.");
            }
        }

        [Test]
        public void SelfSignedCertificateHasTheExpectedContent()
        {
            Assert.That(m_selfSigned.HasPrivateKey, Is.True);
            Assert.That(m_selfSigned.GetKeyAlgorithm(), Is.EqualTo(Oids.MLDsa65));
            Assert.That(m_selfSigned.SignatureAlgorithm.Value, Is.EqualTo(Oids.MLDsa65));
            Assert.That(X509Utils.IsSelfSigned(m_selfSigned), Is.True);
            Assert.That(X509Utils.VerifySelfSigned(m_selfSigned), Is.True);
            Assert.That(X509Utils.IsCertificateAuthority(m_selfSigned), Is.False);
            Assert.That(
                X509Utils.GetApplicationUrisFromCertificate(m_selfSigned),
                Is.EqualTo(new[] { ApplicationUri }));

            // a ML-DSA key signs; it is never used for key agreement or encipherment.
            Assert.That(
                X509Utils.GetKeyUsage(m_selfSigned),
                Is.EqualTo(
                    X509KeyUsageFlags.DigitalSignature |
                    X509KeyUsageFlags.NonRepudiation |
                    X509KeyUsageFlags.KeyCertSign));
            Assert.That(m_selfSigned.Extensions.OfType<X509EnhancedKeyUsageExtension>(), Is.Empty);
            Assert.That(m_selfSigned.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Count(), Is.EqualTo(1));
            Assert.That(m_selfSigned.FindExtension<X509AuthorityKeyIdentifierExtension>(), Is.Not.Null);
        }

        [Test]
        public void IssuedCertificatesHaveTheExpectedContent()
        {
            Assert.That(X509Utils.IsCertificateAuthority(m_root), Is.True);
            Assert.That(X509Utils.IsCertificateAuthority(m_intermediate), Is.True);
            Assert.That(
                X509Utils.GetKeyUsage(m_intermediate),
                Is.EqualTo(
                    X509KeyUsageFlags.DigitalSignature |
                    X509KeyUsageFlags.KeyCertSign |
                    X509KeyUsageFlags.CrlSign));
            X509BasicConstraintsExtension constraints =
                m_root.Extensions.OfType<X509BasicConstraintsExtension>().Single();
            Assert.That(constraints.HasPathLengthConstraint, Is.True);
            Assert.That(constraints.PathLengthConstraint, Is.EqualTo(1));

            Assert.That(m_leaf.HasPrivateKey, Is.True);
            Assert.That(m_leaf.GetKeyAlgorithm(), Is.EqualTo(Oids.MLDsa65));
            Assert.That(m_leaf.SignatureAlgorithm.Value, Is.EqualTo(Oids.MLDsa65));
            Assert.That(m_leaf.Issuer, Is.EqualTo(m_intermediate.Subject));
            Assert.That(m_intermediate.Issuer, Is.EqualTo(m_root.Subject));
            Assert.That(X509Utils.IsSelfSigned(m_leaf), Is.False);
            Assert.That(
                X509Utils.GetKeyUsage(m_leaf),
                Is.EqualTo(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation));
            Assert.That(
                m_leaf.FindExtension<X509AuthorityKeyIdentifierExtension>()!.KeyIdentifier,
                Is.EqualTo(m_intermediate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Single()
                    .SubjectKeyIdentifier));

            // the key of the issued certificate is its own, not the one of the issuer.
            Assert.That(X509Utils.VerifyKeyPair(m_leaf, m_leaf), Is.True);
            Assert.That(X509Utils.VerifyKeyPair(m_leaf, m_intermediate), Is.False);
        }

        [Test]
        public void BuilderRejectsIncompleteSettings()
        {
            Assert.That(
                () => ((ICertificateBuilderCreateForMLDsa)CertificateBuilder.Create("CN=No Parameter Set"))
                    .CreateForMLDsa(),
                Throws.InstanceOf<NotSupportedException>());
            Assert.That(
                () => CertificateBuilder.Create("CN=Bad Key").SetMLDsaPublicKey([1, 2, 3]),
                Throws.ArgumentException);
            Assert.That(
                () => CertificateBuilder.Create("CN=Null Key").SetMLDsaPublicKey(null!),
                Throws.ArgumentNullException);

            // an issuer without a ML-DSA key cannot sign with ML-DSA.
            using Certificate rsaIssuer = CertificateBuilder
                .Create("CN=RSA CA")
                .SetCAConstraint()
                .SetRSAKeySize(2048)
                .CreateForRSA();
            Assert.That(
                () => CertificateBuilder
                    .Create("CN=Issued By RSA")
                    .SetIssuer(rsaIssuer)
                    .SetMLDsaParameterSet(MLDsaParameterSet.MLDsa65)
                    .CreateForMLDsa(),
                Throws.InstanceOf<CryptographicException>());
        }

        /// <summary>
        /// There is one certificate type for all ML-DSA parameter sets.
        /// </summary>
        [TestCase(MLDsaParameterSet.MLDsa44, Oids.MLDsa44, CertificateKeyAlgorithm.MLDsa44)]
        [TestCase(MLDsaParameterSet.MLDsa65, Oids.MLDsa65, CertificateKeyAlgorithm.MLDsa65)]
        [TestCase(MLDsaParameterSet.MLDsa87, Oids.MLDsa87, CertificateKeyAlgorithm.MLDsa87)]
        public void EveryParameterSetCreatesCertificatesOfTheMLDsaCertificateType(
            MLDsaParameterSet parameterSet,
            string oid,
            CertificateKeyAlgorithm keyAlgorithm)
        {
            using Certificate certificate = CertificateBuilder
                .Create("CN=Other Parameter Set")
                .SetMLDsaParameterSet(parameterSet)
                .CreateForMLDsa();

            Assert.That(certificate.GetKeyAlgorithm(), Is.EqualTo(oid));
            Assert.That(certificate.SignatureAlgorithm.Value, Is.EqualTo(oid));
            Assert.That(X509Utils.VerifySelfSigned(certificate), Is.True);
            Assert.That(
                CryptoUtils.GetSignatureLength(certificate),
                Is.EqualTo(MLDsaUtils.GetSignatureLength(parameterSet)));
            Assert.That(
                X509Utils.GetPublicKeySize(certificate),
                Is.EqualTo(MLDsaUtils.GetPublicKeyLength(parameterSet) * 8));
            // the certificate type does not tell the parameter set, the key algorithm does.
            Assert.That(
                CertificateIdentifier.GetCertificateType(certificate),
                Is.EqualTo(ObjectTypeIds.PqcMlDsaApplicationCertificateType));
            Assert.That(CryptoUtils.GetCertificateKeyAlgorithm(certificate), Is.EqualTo(keyAlgorithm));
            Assert.That(
                CertificateIdentifier.ValidateCertificateType(
                    certificate,
                    ObjectTypeIds.PqcMlDsaApplicationCertificateType),
                Is.True);
            Assert.That(
                CertificateIdentifier.ValidateCertificateType(
                    certificate,
                    ObjectTypeIds.EccNistP384ApplicationCertificateType),
                Is.False);
        }

#if NET10_0_OR_GREATER
        // SYSLIB5006: the SubjectPublicKeyInfo and CertificateRequest members
        // for ML-DSA are marked as experimental in .NET 10.
#pragma warning disable SYSLIB5006
        [Test]
        public void CertificateIsIssuedForAPublicKey()
        {
            using MLDsa key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
            byte[] publicKey = key.ExportSubjectPublicKeyInfo();

            Assert.That(
                () => CertificateBuilder.Create("CN=No Issuer").SetMLDsaPublicKey(publicKey).CreateForMLDsa(),
                Throws.InstanceOf<NotSupportedException>());

            using Certificate certificate = CertificateBuilder
                .Create("CN=Issued For Public Key, O=OPC Foundation")
                .SetIssuer(m_root)
                .SetMLDsaPublicKey(publicKey)
                .CreateForMLDsa();

            Assert.That(certificate.HasPrivateKey, Is.False);
            Assert.That(certificate.Issuer, Is.EqualTo(m_root.Subject));
            using MLDsa certificateKey = certificate.GetMLDsaPublicKey()!;
            Assert.That(certificateKey.ExportSubjectPublicKeyInfo(), Is.EqualTo(publicKey));

            using Certificate withKey = certificate.CopyWithPrivateKey(key);
            Assert.That(X509Utils.VerifyKeyPair(certificate, withKey), Is.True);
        }

        [Test]
        public void SigningRequestCarriesTheMLDsaKey()
        {
            byte[] request = s_factory.CreateSigningRequest(m_selfSigned, ["localhost"]);

            // the platform verifies the signature of the request when it loads it.
            CertificateRequest loaded = CertificateRequest.LoadSigningRequest(
                request,
                HashAlgorithmName.SHA512,
                CertificateRequestLoadOptions.Default);
            Assert.That(loaded.PublicKey.Oid.Value, Is.EqualTo(Oids.MLDsa65));
            Assert.That(loaded.SubjectName.Name, Is.EqualTo(m_selfSigned.SubjectName.Name));
            Assert.That(
                loaded.PublicKey.EncodedKeyValue.RawData,
                Is.EqualTo(m_selfSigned.PublicKey.EncodedKeyValue.RawData));
        }
#pragma warning restore SYSLIB5006
#endif

        [Test]
        public void CrlIsSignedAndVerifiedWithMLDsa()
        {
            using var revoked = new CertificateCollection { m_leaf };
            X509CRL crl = s_issuer.RevokeCertificates(m_intermediate, [m_intermediateCrl], revoked);

            Assert.That(crl.Issuer, Is.EqualTo(m_intermediate.Subject));
            Assert.That(crl.VerifySignature(m_intermediate, false), Is.True);
            Assert.That(crl.IsRevoked(m_leaf), Is.True);
            Assert.That(m_intermediateCrl.IsRevoked(m_leaf), Is.False);

            // the CRL round trips through its encoding.
            var decoded = new X509CRL(crl.RawData);
            Assert.That(decoded.VerifySignature(m_intermediate, false), Is.True);
            Assert.That(decoded.IsRevoked(m_leaf), Is.True);

            // another ML-DSA key and a key of another algorithm do not verify it.
            Assert.That(crl.VerifySignature(m_root, false), Is.False);
            using Certificate rsa = CertificateBuilder.Create("CN=RSA").SetRSAKeySize(2048).CreateForRSA();
            Assert.That(crl.VerifySignature(rsa, false), Is.False);
            Assert.That(() => crl.VerifySignature(m_root, true), Throws.InstanceOf<CryptographicException>());

            // a modified CRL does not verify.
            byte[] modified = (byte[])crl.RawData.Clone();
            modified[^1] ^= 0x01;
            Assert.That(new X509CRL(modified).VerifySignature(m_intermediate, false), Is.False);
        }

        [Test]
        public async Task SelfSignedCertificateIsValidOnlyWhenTrustedAsync()
        {
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_selfSigned).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));

            await AddAsync(manager.TrustedStore, m_selfSigned, null).ConfigureAwait(false);
            validator = await manager.UpdateAsync().ConfigureAwait(false);
            result = await ValidateAsync(validator, m_selfSigned).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());
        }

        [Test]
        public async Task CertificateIssuedByATrustedRootIsValidAsync()
        {
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_rootIssuedLeaf)
                .ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());
        }

        [Test]
        public async Task CertificateIssuedByAnIntermediateCaIsValidAsync()
        {
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            await AddAsync(manager.IssuerStore, m_intermediate, m_intermediateCrl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());

            // a certificate trusted itself is valid with its CAs in the issuer store only.
            using TemporaryCertificateManager peerTrust = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(peerTrust.TrustedStore, m_leaf, null).ConfigureAwait(false);
            await AddAsync(peerTrust.IssuerStore, m_root, m_rootCrl).ConfigureAwait(false);
            await AddAsync(peerTrust.IssuerStore, m_intermediate, m_intermediateCrl).ConfigureAwait(false);
            validator = await peerTrust.UpdateAsync().ConfigureAwait(false);
            result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());
        }

        [Test]
        public async Task ChainOfAnUntrustedCaIsRejectedAsync()
        {
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.IssuerStore, m_root, m_rootCrl).ConfigureAwait(false);
            await AddAsync(manager.IssuerStore, m_intermediate, m_intermediateCrl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
        }

        [Test]
        public async Task IncompleteChainIsRejectedAsync()
        {
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        [Test]
        public async Task CertificateRevokedByItsIssuerIsRejectedAsync()
        {
            using var revoked = new CertificateCollection { m_leaf };
            X509CRL crl = s_issuer.RevokeCertificates(m_intermediate, [m_intermediateCrl], revoked);
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            await AddAsync(manager.IssuerStore, m_intermediate, crl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateRevoked));
        }

        [Test]
        public async Task CertificateOfARevokedIntermediateCaIsRejectedAsync()
        {
            using var revoked = new CertificateCollection { m_intermediate };
            X509CRL crl = s_issuer.RevokeCertificates(m_root, [m_rootCrl], revoked);
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, crl).ConfigureAwait(false);
            await AddAsync(manager.IssuerStore, m_intermediate, m_intermediateCrl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateIssuerRevoked));
        }

        /// <summary>
        /// A CRL that revokes the certificate but is signed by another CA with
        /// the same name does not have a valid ML-DSA signature of the issuer.
        /// The store does not take it and it does not revoke the certificate.
        /// </summary>
        [Test]
        public async Task CrlSignedByAnotherKeyIsNotUsedAsync()
        {
            using Certificate impostor = CreateCa(m_intermediate.Subject, m_root, 0);
            using var revoked = new CertificateCollection { m_leaf };
            X509CRL impostorCrl = s_issuer.RevokeCertificates(impostor, null!, revoked);
            Assert.That(impostorCrl.IsRevoked(m_leaf), Is.True);
            Assert.That(impostorCrl.VerifySignature(m_intermediate, false), Is.False);

            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            await AddAsync(manager.IssuerStore, m_intermediate, null).ConfigureAwait(false);
            ServiceResultException sre = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await manager.IssuerStore.AddCRLAsync(impostorCrl).ConfigureAwait(false))
                .ConfigureAwait(false))!;
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());

            // the CRL the issuer signed is taken and does revoke the certificate.
            X509CRL crl = s_issuer.RevokeCertificates(m_intermediate, [m_intermediateCrl], revoked);
            await manager.IssuerStore.AddCRLAsync(crl).ConfigureAwait(false);
            validator = await manager.UpdateAsync().ConfigureAwait(false);
            result = await ValidateAsync(validator, m_leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateRevoked));
        }

        /// <summary>
        /// The signature of the issuer on the certificate is verified: a
        /// certificate with a modified signature is rejected although its
        /// issuer is trusted.
        /// </summary>
        [Test]
        public async Task CertificateWithAModifiedSignatureIsRejectedAsync()
        {
            byte[] rawData = (byte[])m_rootIssuedLeaf.RawData.Clone();
            // the signature is the last field of the certificate.
            rawData[^10] ^= 0x55;
            using Certificate modified = Certificate.FromRawData(rawData);
            Assert.That(modified.Subject, Is.EqualTo(m_rootIssuedLeaf.Subject));

            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, m_rootIssuedLeaf)
                .ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());

            result = await ValidateAsync(validator, modified).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
        }

        /// <summary>
        /// A self-signed certificate whose signature does not verify is
        /// rejected even if exactly these bytes are in the trusted store.
        /// </summary>
        [Test]
        public async Task SelfSignedCertificateWithAModifiedSignatureIsRejectedAsync()
        {
            byte[] rawData = (byte[])m_selfSigned.RawData.Clone();
            rawData[^10] ^= 0x55;
            using Certificate modified = Certificate.FromRawData(rawData);
            Assert.That(X509Utils.VerifySelfSigned(modified), Is.False);

            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, modified, null).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, modified).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
        }

        /// <summary>
        /// A certificate that does not permit digital signatures cannot be
        /// used with a signature key.
        /// </summary>
        [Test]
        public async Task CertificateWithoutDigitalSignatureKeyUsageIsRejectedAsync()
        {
            using Certificate certificate = s_factory
                .CreateApplicationCertificate(ApplicationUri, "MLDsaClient", "CN=ML-DSA No Signature", ["localhost"])
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(12)
                .AddExtension(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true))
                .SetMLDsaParameterSet(MLDsaParameterSet.MLDsa65)
                .CreateForMLDsa();

            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, certificate, null).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, certificate).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUseNotAllowed));
        }

        [Test]
        public async Task ChainSentByThePeerCompletesTheTrustedRootAsync()
        {
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, m_root, m_rootCrl).ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);
            var acceptRevocationUnknown = new Opc.Ua.Security.Certificates.CertificateValidationOptions
            {
                AcceptError = static (_, result) =>
                    result.StatusCode == StatusCodes.BadCertificateRevocationUnknown ||
                    result.StatusCode == StatusCodes.BadCertificateIssuerRevocationUnknown
            };

            using Certificate leaf = Certificate.FromRawData(m_leaf.RawData);
            using Certificate intermediate = Certificate.FromRawData(m_intermediate.RawData);
            using var chain = new CertificateCollection { leaf, intermediate };
            CertificateValidationResult result = await validator.ValidateAsync(
                chain, options: acceptRevocationUnknown, ct: CancellationToken.None).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());
        }

        /// <summary>
        /// A CA with a stronger parameter set may issue the certificate; a CA
        /// with a weaker one may not, although its signature verifies.
        /// </summary>
        [TestCase(MLDsaParameterSet.MLDsa87, true)]
        [TestCase(MLDsaParameterSet.MLDsa44, false)]
        public async Task IssuerHasToHaveAtLeastTheParameterSetOfTheCertificateAsync(
            MLDsaParameterSet issuerParameterSet,
            bool expected)
        {
            using Certificate root = s_factory
                .CreateCertificate("CN=ML-DSA Other Root CA, O=OPC Foundation")
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(24)
                .SetCAConstraint(0)
                .SetMLDsaParameterSet(issuerParameterSet)
                .CreateForMLDsa();
            using Certificate leaf = CreateApplication("CN=ML-DSA Client Of Other Root, O=OPC Foundation", root);
            Assert.That(CryptoUtils.GetCertificateKeyAlgorithm(leaf), Is.EqualTo(CertificateKeyAlgorithm.MLDsa65));

            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, root, s_issuer.RevokeCertificates(root, null!, null!))
                .ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.EqualTo(expected), result.StatusCode.ToString());
            if (!expected)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificatePolicyCheckFailed));
            }
        }

#if NET10_0_OR_GREATER
#pragma warning disable SYSLIB5006
        /// <summary>
        /// A ML-DSA certificate issued by a trusted ECDSA CA is not authenticated
        /// with a quantum-resistant algorithm: whoever can forge the signature of
        /// the CA can create it. The certificate builder of the stack refuses to
        /// issue such a certificate, a CA outside the stack does not.
        /// </summary>
        [Test]
        public async Task CertificateIssuedByATrustedEcdsaCaIsRejectedAsync()
        {
            using Certificate ca = s_factory
                .CreateCertificate("CN=ECDSA Root CA, O=OPC Foundation")
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(24)
                .SetCAConstraint(0)
                .SetECCurve(ECCurve.NamedCurves.nistP384)
                .CreateForECDsa();

            using MLDsa key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
            var request = new CertificateRequest(
                new X500DistinguishedName("CN=ML-DSA Client Of ECDSA CA, O=OPC Foundation"),
                PublicKey.CreateFromSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo(), out _),
                HashAlgorithmName.SHA384);
            using Certificate leaf = IssuerKeyAlgorithmTests.IssueWithPlatform(request, ca);
            Assert.That(CryptoUtils.GetCertificateKeyAlgorithm(leaf), Is.EqualTo(CertificateKeyAlgorithm.MLDsa65));

            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(m_telemetry);
            await AddAsync(manager.TrustedStore, ca, s_issuer.RevokeCertificates(ca, null!, null!))
                .ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            CertificateValidationResult result = await ValidateAsync(validator, leaf).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificatePolicyCheckFailed));
        }
#pragma warning restore SYSLIB5006
#endif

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
            ICertificateBuilder builder = s_factory
                .CreateCertificate(subject)
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(24)
                .SetCAConstraint(pathLength);
            return issuer == null
                ? builder.SetMLDsaParameterSet(MLDsaParameterSet.MLDsa65).CreateForMLDsa()
                : builder.SetIssuer(issuer).SetMLDsaParameterSet(MLDsaParameterSet.MLDsa65).CreateForMLDsa();
        }

        private static Certificate CreateApplication(string subject, Certificate? issuer)
        {
            ICertificateBuilder builder = s_factory
                .CreateApplicationCertificate(ApplicationUri, "MLDsaClient", subject, ["localhost"])
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetLifeTime(12);
            return issuer == null
                ? builder.SetMLDsaParameterSet(MLDsaParameterSet.MLDsa65).CreateForMLDsa()
                : builder.SetIssuer(issuer).SetMLDsaParameterSet(MLDsaParameterSet.MLDsa65).CreateForMLDsa();
        }
    }
}
