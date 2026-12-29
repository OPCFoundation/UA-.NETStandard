// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Opc.Ua.Security;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// ML-DSA (FIPS 204) signatures through <see cref="CryptoUtils"/>, the
    /// detection of ML-DSA certificates and the metadata of the pure
    /// post-quantum SecurityPolicy that uses them.
    /// </summary>
    [TestFixture]
    [Category("Certificate")]
    [Category("MLDsa")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class MLDsaCryptoUtilsTests
    {
        private const int kMLDsa65SignatureLength = 3309;
        private const int kMLDsa87SignatureLength = 4627;
        private const int kMLDsa65PublicKeyLength = 1952;
        private const int kMLDsa87PublicKeyLength = 2592;

        private Certificate? m_certificate;
        private Certificate? m_otherCertificate;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            if (MLDsaUtils.IsSupported)
            {
                m_certificate = CreateMLDsa65("CN=ML-DSA Signer, O=OPC Foundation");
                m_otherCertificate = CreateMLDsa65("CN=Other ML-DSA Signer, O=OPC Foundation");
            }
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            m_certificate?.Dispose();
            m_otherCertificate?.Dispose();
        }

        private static Certificate CreateMLDsa65(string subject)
        {
            return CreateMLDsa(subject, MLDsaParameterSet.MLDsa65);
        }

        private static Certificate CreateMLDsa(string subject, MLDsaParameterSet parameterSet)
        {
            return CertificateBuilder
                .Create(subject)
                .SetMLDsaParameterSet(parameterSet)
                .CreateForMLDsa();
        }

        private Certificate GetCertificateOrIgnore()
        {
            if (m_certificate == null)
            {
                Assert.Ignore("ML-DSA is not supported on this platform.");
            }
            return m_certificate!;
        }

        private static byte[] CreateData(int length = 257)
        {
            byte[] data = new byte[length];
            for (int ii = 0; ii < data.Length; ii++)
            {
                data[ii] = (byte)(ii * 7);
            }
            return data;
        }

        [Test]
        public void PolicyMetadataDescribesThePurePostQuantumPolicy()
        {
            SecurityPolicyInfo policy = SecurityPolicyInfo.ML_DSA_ML_KEM_AesGcm;
            SecurityPolicyInfo reference = SecurityPolicyInfo.ECC_nistP384_AesGcm;

            Assert.That(
                policy.Uri,
                Is.EqualTo("http://opcfoundation.org/UA/SecurityPolicy#ML_DSA_ML_KEM_AesGcm"));
            Assert.That(policy.Uri, Is.EqualTo(SecurityPolicies.ML_DSA_ML_KEM_AesGcm));
            Assert.That(policy.Name, Is.EqualTo(nameof(SecurityPolicies.ML_DSA_ML_KEM_AesGcm)));
            Assert.That(policy.CertificateKeyFamily, Is.EqualTo(CertificateKeyFamily.MLDSA));
            Assert.That(policy.CertificateKeyAlgorithm, Is.EqualTo(CertificateKeyAlgorithm.MLDsa65));
            Assert.That(policy.AsymmetricSignatureAlgorithm, Is.EqualTo(AsymmetricSignatureAlgorithm.MLDsa65));
            Assert.That(policy.CertificateSignatureAlgorithm, Is.EqualTo(AsymmetricSignatureAlgorithm.MLDsa65));
            Assert.That(policy.AsymmetricEncryptionAlgorithm, Is.EqualTo(AsymmetricEncryptionAlgorithm.None));
            Assert.That(policy.EphemeralKeyAlgorithm, Is.EqualTo(CertificateKeyAlgorithm.MLKem));
            Assert.That(
                policy.EphemeralKeyEncapsulationAlgorithm,
                Is.EqualTo(KeyEncapsulationAlgorithm.MLKem768));
            Assert.That(policy.KeyDerivationAlgorithm, Is.EqualTo(KeyDerivationAlgorithm.HKDFSha384));
            Assert.That(
                policy.CertificateThumbprintAlgorithm,
                Is.EqualTo(CertificateThumbprintAlgorithm.SHA384));
            Assert.That(policy.SecureChannelEnhancements, Is.True);
            Assert.That(policy.LegacySequenceNumbers, Is.False);
            Assert.That(policy.IsDeprecated, Is.False);
            Assert.That(policy.IsFipsApproved, Is.True);
            Assert.That(policy.MeetsMinimumSecurityRequirements, Is.True);
            // a ML-DSA-65 key is the minimum, a ML-DSA-87 key the maximum.
            Assert.That(policy.MinAsymmetricKeyLength, Is.EqualTo(kMLDsa65PublicKeyLength * 8));
            Assert.That(policy.MaxAsymmetricKeyLength, Is.EqualTo(kMLDsa87PublicKeyLength * 8));

            // the symmetric algorithms are the ones of ECC_nistP384_AesGcm.
            Assert.That(policy.SymmetricEncryptionAlgorithm, Is.EqualTo(SymmetricEncryptionAlgorithm.Aes256Gcm));
            Assert.That(policy.SymmetricSignatureAlgorithm, Is.EqualTo(SymmetricSignatureAlgorithm.Aes256Gcm));
            Assert.That(policy.SymmetricEncryptionKeyLength, Is.EqualTo(reference.SymmetricEncryptionKeyLength));
            Assert.That(policy.InitializationVectorLength, Is.EqualTo(reference.InitializationVectorLength));
            Assert.That(policy.SymmetricSignatureLength, Is.EqualTo(reference.SymmetricSignatureLength));
            Assert.That(policy.DerivedSignatureKeyLength, Is.EqualTo(reference.DerivedSignatureKeyLength));

            Assert.That(
                policy.SupportedCertificateTypes.ToArray(),
                Is.EqualTo(new[] { ObjectTypeIds.PqcMlDsaApplicationCertificateType }));
        }

        [Test]
        public void PolicyIsOfferedOnlyWhereThePlatformHasMLDsa()
        {
            SecurityPolicyInfo? policy = SecurityPolicies.Default.GetInfo(SecurityPolicies.ML_DSA_ML_KEM_AesGcm);

            Assert.That(policy != null, Is.EqualTo(MLDsaUtils.IsSupported));
            Assert.That(
                Utils.IsSupportedCertificateType(ObjectTypeIds.PqcMlDsaApplicationCertificateType),
                Is.EqualTo(MLDsaUtils.IsSupported));
            // the classification of the algorithms does not depend on the platform.
            Assert.That(
                SecurityPolicies.Default.GetInfoIgnoringPlatformSupport(SecurityPolicies.ML_DSA_ML_KEM_AesGcm),
                Is.SameAs(SecurityPolicyInfo.ML_DSA_ML_KEM_AesGcm));

            string[] policiesOfTheCertificateType = SecurityPolicies.Default
                .GetSupportedUrisForCertificateType(ObjectTypeIds.PqcMlDsaApplicationCertificateType)
                .ToArray()!;
            Assert.That(
                policiesOfTheCertificateType,
                Is.EqualTo(MLDsaUtils.IsSupported
                    ? new[] { SecurityPolicies.ML_DSA_ML_KEM_AesGcm, SecurityPolicies.ML_DSA_ML_KEM_ChaChaPoly }
                    : []));
        }

        [Test]
        public void SecurityLevelIsAboveTheHybridPolicy()
        {
            byte pure = SecuredApplication.CalculateSecurityLevel(
                MessageSecurityMode.SignAndEncrypt,
                SecurityPolicies.ML_DSA_ML_KEM_AesGcm,
                NullLogger.Instance);
            byte hybrid = SecuredApplication.CalculateSecurityLevel(
                MessageSecurityMode.SignAndEncrypt,
                SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly,
                NullLogger.Instance);
            byte pureSign = SecuredApplication.CalculateSecurityLevel(
                MessageSecurityMode.Sign,
                SecurityPolicies.ML_DSA_ML_KEM_AesGcm,
                NullLogger.Instance);

            Assert.That(pure, Is.GreaterThan(hybrid));
            Assert.That(pureSign, Is.EqualTo(18));
            Assert.That(pure, Is.EqualTo(118));
        }

        /// <summary>
        /// The certificate types come from the OPC UA NodeSet: the abstract
        /// PqcApplicationCertificateType and its subtype for ML-DSA keys of
        /// any parameter set.
        /// </summary>
        [Test]
        public void CertificateTypesHaveTheNodeIdsOfTheNodeSet()
        {
            Assert.That(ObjectTypes.PqcApplicationCertificateType, Is.EqualTo(26254u));
            Assert.That(ObjectTypes.PqcMlDsaApplicationCertificateType, Is.EqualTo(26255u));
            Assert.That(ObjectTypeIds.PqcApplicationCertificateType, Is.EqualTo(new NodeId(26254u)));
            Assert.That(ObjectTypeIds.PqcMlDsaApplicationCertificateType, Is.EqualTo(new NodeId(26255u)));
            Assert.That(
                Utils.IsSupportedCertificateType(ObjectTypeIds.PqcApplicationCertificateType),
                Is.EqualTo(MLDsaUtils.IsSupported));
        }

        [Test]
        public void CertificateTypeStringRoundTrips()
        {
            var identifier = new CertificateIdentifier
            {
                CertificateTypeString = "MlDsa"
            };

            Assert.That(
                identifier.CertificateType,
                Is.EqualTo(ObjectTypeIds.PqcMlDsaApplicationCertificateType));
            Assert.That(identifier.CertificateTypeString, Is.EqualTo("MlDsa"));
            // the abstract parent is not a certificate type of a certificate identifier.
            Assert.That(
                new CertificateIdentifier
                {
                    CertificateType = ObjectTypeIds.PqcApplicationCertificateType
                }.CertificateTypeString,
                Is.Null);
            Assert.That(
                CertificateIdentifier.MapSecurityPolicyToCertificateTypes(SecurityPolicies.ML_DSA_ML_KEM_AesGcm),
                Is.EqualTo(new[] { ObjectTypeIds.PqcMlDsaApplicationCertificateType }));
        }

        [Test]
        public void CertificateIsRecognizedAsMLDsa65()
        {
            Certificate certificate = GetCertificateOrIgnore();

            Assert.That(certificate.GetKeyAlgorithm(), Is.EqualTo(Oids.MLDsa65));
            Assert.That(certificate.SignatureAlgorithm.Value, Is.EqualTo(Oids.MLDsa65));
            Assert.That(MLDsaUtils.IsMLDsaPublicKey(certificate), Is.True);
            Assert.That(MLDsaUtils.IsMLDsaSignature(certificate), Is.True);
            Assert.That(
                CryptoUtils.GetCertificateKeyAlgorithm(certificate),
                Is.EqualTo(CertificateKeyAlgorithm.MLDsa65));
            Assert.That(
                CertificateIdentifier.GetCertificateType(certificate),
                Is.EqualTo(ObjectTypeIds.PqcMlDsaApplicationCertificateType));
            Assert.That(X509Utils.GetPublicKeySize(certificate), Is.EqualTo(kMLDsa65PublicKeyLength * 8));
            Assert.That(CryptoUtils.GetSignatureLength(certificate), Is.EqualTo(kMLDsa65SignatureLength));
            Assert.That(X509Utils.VerifyKeyPair(certificate, certificate), Is.True);
            Assert.That(X509Utils.VerifyKeyPair(certificate, m_otherCertificate!), Is.False);
        }

        [Test]
        public void CertificateOnlyMatchesItsOwnCertificateType()
        {
            Certificate certificate = GetCertificateOrIgnore();
            using Certificate rsa = CertificateBuilder.Create("CN=RSA").SetRSAKeySize(2048).CreateForRSA();
            using Certificate ecc = CertificateBuilder
                .Create("CN=ECC")
                .SetECCurve(ECCurve.NamedCurves.nistP384)
                .CreateForECDsa();
            NodeId mldsaType = ObjectTypeIds.PqcMlDsaApplicationCertificateType;

            Assert.That(CertificateIdentifier.ValidateCertificateType(certificate, mldsaType), Is.True);
            Assert.That(CertificateIdentifier.ValidateCertificateType(certificate, NodeId.Null), Is.True);
            Assert.That(
                CertificateIdentifier.ValidateCertificateType(
                    certificate, ObjectTypeIds.RsaSha256ApplicationCertificateType),
                Is.False);
            Assert.That(
                CertificateIdentifier.ValidateCertificateType(
                    certificate, ObjectTypeIds.ApplicationCertificateType),
                Is.False);
            Assert.That(
                CertificateIdentifier.ValidateCertificateType(
                    certificate, ObjectTypeIds.EccNistP384ApplicationCertificateType),
                Is.False);
            Assert.That(CertificateIdentifier.ValidateCertificateType(rsa, mldsaType), Is.False);
            Assert.That(CertificateIdentifier.ValidateCertificateType(ecc, mldsaType), Is.False);
            Assert.That(
                CryptoUtils.GetCertificateKeyAlgorithm(ecc),
                Is.EqualTo(CertificateKeyAlgorithm.NistP384));
        }

        [Test]
        public void SignAndVerifyRoundTrip()
        {
            Certificate certificate = GetCertificateOrIgnore();
            using Certificate publicOnly = Certificate.FromRawData(certificate.RawData);
            byte[] data = CreateData();

            byte[]? signature = CryptoUtils.Sign(
                new ArraySegment<byte>(data),
                certificate,
                AsymmetricSignatureAlgorithm.MLDsa65);

            Assert.That(signature, Is.Not.Null);
            Assert.That(signature, Has.Length.EqualTo(kMLDsa65SignatureLength));
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    signature!,
                    publicOnly,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.True);
        }

        [Test]
        public void SignAndVerifyUseTheSegmentOfTheBuffer()
        {
            Certificate certificate = GetCertificateOrIgnore();
            byte[] buffer = CreateData(300);
            var segment = new ArraySegment<byte>(buffer, 17, 200);

            byte[] signature = CryptoUtils.Sign(segment, certificate, AsymmetricSignatureAlgorithm.MLDsa65)!;

            Assert.That(
                CryptoUtils.Verify(segment, signature, certificate, AsymmetricSignatureAlgorithm.MLDsa65),
                Is.True);
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(buffer, 16, 200),
                    signature,
                    certificate,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.False);
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(buffer, 17, 201),
                    signature,
                    certificate,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.False);
        }

        [Test]
        public void SignAndVerifyBySecurityPolicyUri()
        {
            Certificate certificate = GetCertificateOrIgnore();
            byte[] data = CreateData();

            byte[]? signature = CryptoUtils.Sign(
                new ArraySegment<byte>(data),
                certificate,
                SecurityPolicies.ML_DSA_ML_KEM_AesGcm);

            Assert.That(signature, Has.Length.EqualTo(kMLDsa65SignatureLength));
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    signature!,
                    certificate,
                    SecurityPolicies.ML_DSA_ML_KEM_AesGcm),
                Is.True);
        }

        [Test]
        public async Task SignAsyncCreatesAVerifiableSignatureAsync()
        {
            Certificate certificate = GetCertificateOrIgnore();
            byte[] data = CreateData();

            byte[]? signature = await CryptoUtils
                .SignAsync(new ArraySegment<byte>(data), certificate, AsymmetricSignatureAlgorithm.MLDsa65)
                .ConfigureAwait(false);

            Assert.That(signature, Has.Length.EqualTo(kMLDsa65SignatureLength));
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    signature!,
                    certificate,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.True);
        }

        [Test]
        public void VerifyRejectsModifiedDataAndSignatures()
        {
            Certificate certificate = GetCertificateOrIgnore();
            byte[] data = CreateData();
            byte[] signature = CryptoUtils.Sign(
                new ArraySegment<byte>(data),
                certificate,
                AsymmetricSignatureAlgorithm.MLDsa65)!;

            byte[] modifiedData = (byte[])data.Clone();
            modifiedData[^1] ^= 0x01;
            Assert.That(Verify(modifiedData, signature, certificate), Is.False, "modified data");

            foreach (int index in new[] { 0, signature.Length / 2, signature.Length - 1 })
            {
                byte[] modifiedSignature = (byte[])signature.Clone();
                modifiedSignature[index] ^= 0x01;
                Assert.That(Verify(data, modifiedSignature, certificate), Is.False, $"modified signature at {index}");
            }

            Assert.That(Verify(data, signature.AsSpan(0, signature.Length - 1).ToArray(), certificate), Is.False);
            Assert.That(Verify(data, [.. signature, 0], certificate), Is.False);
            Assert.That(Verify(data, [], certificate), Is.False);

            // the signature of another key.
            Assert.That(Verify(data, signature, m_otherCertificate!), Is.False, "other key");

            static bool Verify(byte[] data, byte[] signature, Certificate certificate)
            {
                return CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    signature,
                    certificate,
                    AsymmetricSignatureAlgorithm.MLDsa65);
            }
        }

        /// <summary>
        /// ML-DSA-65 is the minimum of the policy: a certificate with a
        /// ML-DSA-87 key is used with its own parameter set, so the signature
        /// has the length of that parameter set.
        /// </summary>
        [Test]
        public void StrongerParameterSetSignsWithItsOwnSignatureLength()
        {
            _ = GetCertificateOrIgnore();
            using Certificate certificate = CreateMLDsa("CN=ML-DSA-87 Signer", MLDsaParameterSet.MLDsa87);
            using Certificate publicOnly = Certificate.FromRawData(certificate.RawData);
            byte[] data = CreateData();

            Assert.That(
                CryptoUtils.GetCertificateKeyAlgorithm(certificate),
                Is.EqualTo(CertificateKeyAlgorithm.MLDsa87));
            Assert.That(CryptoUtils.GetSignatureLength(publicOnly), Is.EqualTo(kMLDsa87SignatureLength));

            byte[] signature = CryptoUtils.Sign(
                new ArraySegment<byte>(data),
                certificate,
                AsymmetricSignatureAlgorithm.MLDsa65)!;
            Assert.That(signature, Has.Length.EqualTo(kMLDsa87SignatureLength));
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    signature,
                    publicOnly,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.True);

            // a ML-DSA-65 signature is not a signature of the ML-DSA-87 key.
            byte[] otherSignature = CryptoUtils.Sign(
                new ArraySegment<byte>(data),
                m_otherCertificate!,
                AsymmetricSignatureAlgorithm.MLDsa65)!;
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    otherSignature,
                    publicOnly,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.False);

            const string policyUri = SecurityPolicies.ML_DSA_ML_KEM_AesGcm;
            SignatureData signatureData = SecurityPolicies.Default.CreateSignatureData(policyUri, certificate, data);
            Assert.That(signatureData.Signature.Length, Is.EqualTo(kMLDsa87SignatureLength));
            Assert.That(
                SecurityPolicies.Default.VerifySignatureData(signatureData, policyUri, publicOnly, data),
                Is.True);
        }

        /// <summary>
        /// A certificate with a ML-DSA-44 key has the same certificate type but
        /// is below the minimum of the policy: it neither signs nor verifies.
        /// </summary>
        [Test]
        public void WeakerParameterSetIsRejected()
        {
            _ = GetCertificateOrIgnore();
            using Certificate certificate = CreateMLDsa("CN=ML-DSA-44 Signer", MLDsaParameterSet.MLDsa44);
            byte[] data = CreateData();

            Assert.That(
                CryptoUtils.GetCertificateKeyAlgorithm(certificate),
                Is.EqualTo(CertificateKeyAlgorithm.MLDsa44));
            Assert.That(
                CertificateIdentifier.GetCertificateType(certificate),
                Is.EqualTo(ObjectTypeIds.PqcMlDsaApplicationCertificateType));

            ServiceResultException sre = Assert.Throws<ServiceResultException>(
                () => CryptoUtils.Sign(
                    new ArraySegment<byte>(data), certificate, AsymmetricSignatureAlgorithm.MLDsa65))!;
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));

            // a valid ML-DSA-44 signature of the key is not accepted either.
            byte[] signature = MLDsaUtils.SignData(certificate, data);
            Assert.That(MLDsaUtils.VerifyData(certificate, data, signature), Is.True);
            sre = Assert.Throws<ServiceResultException>(
                () => CryptoUtils.Verify(
                    new ArraySegment<byte>(data), signature, certificate, AsymmetricSignatureAlgorithm.MLDsa65))!;
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
        }

        [Test]
        public void SignRequiresAnMLDsa65PrivateKey()
        {
            Certificate certificate = GetCertificateOrIgnore();
            using Certificate publicOnly = Certificate.FromRawData(certificate.RawData);
            using Certificate ecc = CertificateBuilder
                .Create("CN=ECC")
                .SetECCurve(ECCurve.NamedCurves.nistP384)
                .CreateForECDsa();
            byte[] data = CreateData();

            ServiceResultException sre = Assert.Throws<ServiceResultException>(
                () => CryptoUtils.Sign(
                    new ArraySegment<byte>(data), publicOnly, AsymmetricSignatureAlgorithm.MLDsa65))!;
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));

            sre = Assert.Throws<ServiceResultException>(
                () => CryptoUtils.Sign(new ArraySegment<byte>(data), ecc, AsymmetricSignatureAlgorithm.MLDsa65))!;
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));

            // an ECC signature algorithm cannot use the ML-DSA key either.
            Assert.That(
                () => CryptoUtils.Sign(
                    new ArraySegment<byte>(data), certificate, AsymmetricSignatureAlgorithm.EcdsaSha384),
                Throws.InstanceOf<ServiceResultException>());
        }

        [Test]
        public void VerifyRequiresAnMLDsa65PublicKey()
        {
            Certificate certificate = GetCertificateOrIgnore();
            using Certificate ecc = CertificateBuilder
                .Create("CN=ECC")
                .SetECCurve(ECCurve.NamedCurves.nistP384)
                .CreateForECDsa();
            byte[] data = CreateData();
            byte[] signature = CryptoUtils.Sign(
                new ArraySegment<byte>(data),
                certificate,
                AsymmetricSignatureAlgorithm.MLDsa65)!;

            ServiceResultException sre = Assert.Throws<ServiceResultException>(
                () => CryptoUtils.Verify(
                    new ArraySegment<byte>(data), signature, ecc, AsymmetricSignatureAlgorithm.MLDsa65))!;
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
        }

#if NET10_0_OR_GREATER
        /// <summary>
        /// The signatures are pure ML-DSA signatures with an empty context
        /// (FIPS 204, RFC 9881): they interoperate with the platform
        /// implementation used without a context and do not verify with one.
        /// </summary>
        [Test]
        public void SignatureIsPureMLDsaWithAnEmptyContext()
        {
            Certificate certificate = GetCertificateOrIgnore();
            byte[] data = CreateData();
            byte[] signature = CryptoUtils.Sign(
                new ArraySegment<byte>(data),
                certificate,
                AsymmetricSignatureAlgorithm.MLDsa65)!;

            using MLDsa publicKey = certificate.GetMLDsaPublicKey()!;
            using MLDsa privateKey = certificate.GetMLDsaPrivateKey()!;
            Assert.That(publicKey.Algorithm, Is.EqualTo(MLDsaAlgorithm.MLDsa65));
            Assert.That(publicKey.VerifyData(data, signature), Is.True);
            Assert.That(publicKey.VerifyData(data, signature, new byte[] { 1 }), Is.False);
            // a signature with a context is not a signature with the empty context.
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    privateKey.SignData(data, new byte[] { 1 }),
                    certificate,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.False);
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    privateKey.SignData(data),
                    certificate,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.True);
        }
#endif

        [Test]
        public void SignatureDataRoundTripsForThePolicy()
        {
            Certificate certificate = GetCertificateOrIgnore();
            const string policyUri = SecurityPolicies.ML_DSA_ML_KEM_AesGcm;
            byte[] data = [1, 3, 5, 7, 9];

            SignatureData signature = SecurityPolicies.Default.CreateSignatureData(policyUri, certificate, data);

            Assert.That(signature.Algorithm, Is.Null);
            Assert.That(signature.Signature.Length, Is.EqualTo(kMLDsa65SignatureLength));
            Assert.That(
                SecurityPolicies.Default.VerifySignatureData(signature, policyUri, certificate, data),
                Is.True);
            Assert.That(
                SecurityPolicies.Default.VerifySignatureData(signature, policyUri, certificate, [1, 3, 5, 7, 8]),
                Is.False);
            Assert.That(
                SecurityPolicies.Default.VerifySignatureData(signature, policyUri, m_otherCertificate!, data),
                Is.False);
            Assert.That(
                SecurityPolicies.Default.VerifySignatureData(new SignatureData(), policyUri, certificate, data),
                Is.False);

            ServiceResultException sre = Assert.Throws<ServiceResultException>(
                () => SecurityPolicies.Default.VerifySignatureData(
                    new SignatureData { Algorithm = "unexpected", Signature = signature.Signature },
                    policyUri,
                    certificate,
                    data))!;
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        [Test]
        public async Task SignatureDataIsCreatedAsynchronouslyAsync()
        {
            Certificate certificate = GetCertificateOrIgnore();
            SecurityPolicyInfo policy = SecurityPolicies.Default.GetInfo(SecurityPolicies.ML_DSA_ML_KEM_AesGcm)!;
            byte[] data = [2, 4, 6, 8];

            SignatureData signature = await SecurityPolicies.Default
                .CreateSignatureDataAsync(policy, certificate, data)
                .ConfigureAwait(false);

            Assert.That(
                SecurityPolicies.Default.VerifySignatureData(signature, policy, certificate, data),
                Is.True);
        }

        [Test]
        public void PrivateKeyRoundTripsThroughPkcs12()
        {
            Certificate certificate = GetCertificateOrIgnore();
            byte[] data = CreateData();

            byte[] pfx = certificate.Export(X509ContentType.Pfx, "secret");
            using Certificate loaded = X509Utils.CreateCertificateFromPKCS12(pfx, "secret");

            Assert.That(loaded.HasPrivateKey, Is.True);
            Assert.That(loaded.Thumbprint, Is.EqualTo(certificate.Thumbprint));
            byte[] signature = CryptoUtils.Sign(
                new ArraySegment<byte>(data),
                loaded,
                AsymmetricSignatureAlgorithm.MLDsa65)!;
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    signature,
                    certificate,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.True);
        }

#if NET10_0_OR_GREATER
        [TestCase("")]
        [TestCase("secret")]
        public void PrivateKeyRoundTripsThroughPem(string password)
        {
            Certificate certificate = GetCertificateOrIgnore();
            using Certificate publicOnly = Certificate.FromRawData(certificate.RawData);
            byte[] data = CreateData();

            byte[] pem = PEMWriter.ExportPrivateKeyAsPEM(certificate, password);
            Assert.That(PEMReader.ContainsPrivateKey(pem), Is.True);
            using Certificate loaded = DefaultCertificateFactory.Instance
                .CreateWithPEMPrivateKey(publicOnly, pem, password);

            Assert.That(loaded.HasPrivateKey, Is.True);
            byte[] signature = CryptoUtils.Sign(
                new ArraySegment<byte>(data),
                loaded,
                AsymmetricSignatureAlgorithm.MLDsa65)!;
            Assert.That(
                CryptoUtils.Verify(
                    new ArraySegment<byte>(data),
                    signature,
                    certificate,
                    AsymmetricSignatureAlgorithm.MLDsa65),
                Is.True);
        }
#endif

        [Test]
        public void PrivateKeyOfAnotherCertificateIsNotAccepted()
        {
            Certificate certificate = GetCertificateOrIgnore();
            using Certificate publicOnly = Certificate.FromRawData(certificate.RawData);

            Assert.That(
                () => DefaultCertificateFactory.Instance.CreateWithPrivateKey(publicOnly, m_otherCertificate!),
                Throws.InstanceOf<NotSupportedException>());

            using Certificate combined = DefaultCertificateFactory.Instance
                .CreateWithPrivateKey(publicOnly, certificate);
            Assert.That(combined.HasPrivateKey, Is.True);
            Assert.That(X509Utils.VerifyKeyPair(certificate, combined), Is.True);
        }
    }
}
