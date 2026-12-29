// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Security
{
    /// <summary>
    /// Covers the complete set of post-quantum security policies: one hybrid
    /// ECC-ML-KEM policy for every ECC policy with authenticated encryption and
    /// the two pure ML-DSA policies.
    /// </summary>
    [TestFixture]
    [Category("Security")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable(ParallelScope.All)]
    public class PqcPolicySetTests
    {
        private const int kMLKemSharedSecretLength = 32;

        /// <summary>
        /// The hybrid policy, the ECC policy it replaces, the lengths of the
        /// ML-KEM encapsulation key and ciphertext, and the lengths of the ECC
        /// EphemeralKey and of the ECDH shared secret.
        /// </summary>
        public static IEnumerable<TestCaseData> HybridPolicies()
        {
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_nistP256_AesGcm, SecurityPolicies.ECC_nistP256_AesGcm, 1184, 1088, 64, 32);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_nistP256_ChaChaPoly,
                SecurityPolicies.ECC_nistP256_ChaChaPoly, 1184, 1088, 64, 32);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_nistP384_AesGcm, SecurityPolicies.ECC_nistP384_AesGcm, 1184, 1088, 96, 48);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly,
                SecurityPolicies.ECC_nistP384_ChaChaPoly, 1184, 1088, 96, 48);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_AesGcm,
                SecurityPolicies.ECC_brainpoolP256r1_AesGcm, 1184, 1088, 64, 32);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_ChaChaPoly,
                SecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly, 1184, 1088, 64, 32);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_AesGcm,
                SecurityPolicies.ECC_brainpoolP384r1_AesGcm, 1184, 1088, 96, 48);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_ChaChaPoly,
                SecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly, 1184, 1088, 96, 48);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_curve25519_AesGcm,
                SecurityPolicies.ECC_curve25519_AesGcm, 1184, 1088, 32, 32);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_curve25519_ChaChaPoly,
                SecurityPolicies.ECC_curve25519_ChaChaPoly, 1184, 1088, 32, 32);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_curve448_AesGcm, SecurityPolicies.ECC_curve448_AesGcm, 1568, 1568, 56, 56);
            yield return Hybrid(
                SecurityPolicies.ECC_ML_KEM_curve448_ChaChaPoly,
                SecurityPolicies.ECC_curve448_ChaChaPoly, 1568, 1568, 56, 56);
        }

        private static TestCaseData Hybrid(
            string hybridUri,
            string eccUri,
            int encapsulationKeyLength,
            int ciphertextLength,
            int eccKeyLength,
            int eccSecretLength)
        {
            return new TestCaseData(
                hybridUri, eccUri, encapsulationKeyLength, ciphertextLength, eccKeyLength, eccSecretLength)
                .SetArgDisplayNames(SecurityPolicies.GetNameFromUri(hybridUri));
        }

        private static SecurityPolicyInfo GetBuiltIn(string uri)
        {
            using var registry = new SecurityPolicies();
            foreach (SecurityPolicyInfo policy in registry.Policies)
            {
                if (policy.Uri == uri)
                {
                    return policy;
                }
            }

            Assert.Fail($"{uri} is not a built-in security policy.");
            return null!;
        }

        [TestCaseSource(nameof(HybridPolicies))]
        public void AHybridPolicyKeepsTheCertificatesAndSignaturesOfItsEccPolicy(
            string hybridUri,
            string eccUri,
            int encapsulationKeyLength,
            int ciphertextLength,
            int eccKeyLength,
            int eccSecretLength)
        {
            SecurityPolicyInfo hybrid = GetBuiltIn(hybridUri);
            SecurityPolicyInfo ecc = GetBuiltIn(eccUri);

            Assert.Multiple(() =>
            {
                Assert.That(hybrid.Name, Is.EqualTo(SecurityPolicies.GetNameFromUri(hybridUri)));
                Assert.That(hybrid.IsPqc, Is.True);
                Assert.That(hybrid.IsPqcAuthenticated, Is.False);
                Assert.That(hybrid.CertificateKeyFamily, Is.EqualTo(CertificateKeyFamily.ECC));
                Assert.That(hybrid.CertificateKeyAlgorithm, Is.EqualTo(ecc.CertificateKeyAlgorithm));
                Assert.That(hybrid.EphemeralKeyAlgorithm, Is.EqualTo(ecc.EphemeralKeyAlgorithm));
                Assert.That(hybrid.AsymmetricSignatureAlgorithm, Is.EqualTo(ecc.AsymmetricSignatureAlgorithm));
                Assert.That(hybrid.CertificateSignatureAlgorithm, Is.EqualTo(ecc.CertificateSignatureAlgorithm));
                Assert.That(hybrid.KeyDerivationAlgorithm, Is.EqualTo(ecc.KeyDerivationAlgorithm));
                Assert.That(hybrid.SupportedCertificateTypes, Is.EqualTo(ecc.SupportedCertificateTypes));
                Assert.That(hybrid.SecureChannelEnhancements, Is.True);
                Assert.That(hybrid.CreateSessionNonceLength, Is.EqualTo(32));
                Assert.That(ecc.SecureChannelNonceLength, Is.EqualTo(eccKeyLength));
                Assert.That(eccSecretLength, Is.GreaterThan(0));
            });
        }

        [TestCaseSource(nameof(HybridPolicies))]
        public void AHybridPolicyDeclaresTheNonceLengthsOfItsKeyEncapsulation(
            string hybridUri,
            string eccUri,
            int encapsulationKeyLength,
            int ciphertextLength,
            int eccKeyLength,
            int eccSecretLength)
        {
            SecurityPolicyInfo hybrid = GetBuiltIn(hybridUri);

            Assert.Multiple(() =>
            {
                Assert.That(eccUri, Is.Not.Empty);
                Assert.That(eccSecretLength, Is.GreaterThan(0));
                Assert.That(
                    hybrid.EphemeralKeyEncapsulationAlgorithm,
                    Is.EqualTo(encapsulationKeyLength == 1568
                        ? KeyEncapsulationAlgorithm.MLKem1024
                        : KeyEncapsulationAlgorithm.MLKem768));
                Assert.That(hybrid.SecureChannelNonceLength, Is.EqualTo(encapsulationKeyLength + eccKeyLength));
                Assert.That(hybrid.ResponderNonceLength, Is.EqualTo(ciphertextLength + eccKeyLength));

                // an OpenSecureChannel message carries a Nonce and a certificate.
                Assert.That(hybrid.MinimumChunkSize, Is.GreaterThan(hybrid.SecureChannelNonceLength * 2));
            });
        }

        [TestCaseSource(nameof(HybridPolicies))]
        public void AHybridPolicyEncryptsWith256BitKeys(
            string hybridUri,
            string eccUri,
            int encapsulationKeyLength,
            int ciphertextLength,
            int eccKeyLength,
            int eccSecretLength)
        {
            SecurityPolicyInfo hybrid = GetBuiltIn(hybridUri);
            bool aesGcm = hybridUri.EndsWith("_AesGcm", System.StringComparison.Ordinal);

            Assert.Multiple(() =>
            {
                Assert.That(eccUri, Is.Not.Empty);
                Assert.That(encapsulationKeyLength + ciphertextLength + eccKeyLength + eccSecretLength, Is.Positive);
                Assert.That(hybrid.SymmetricEncryptionKeyLength, Is.EqualTo(32));
                Assert.That(hybrid.InitializationVectorLength, Is.EqualTo(12));
                Assert.That(hybrid.SymmetricSignatureLength, Is.EqualTo(16));
                Assert.That(hybrid.DerivedSignatureKeyLength, Is.Zero);
                Assert.That(
                    hybrid.SymmetricEncryptionAlgorithm,
                    Is.EqualTo(aesGcm
                        ? SymmetricEncryptionAlgorithm.Aes256Gcm
                        : SymmetricEncryptionAlgorithm.ChaCha20Poly1305));
                Assert.That(
                    hybrid.SymmetricSignatureAlgorithm,
                    Is.EqualTo(aesGcm
                        ? SymmetricSignatureAlgorithm.Aes256Gcm
                        : SymmetricSignatureAlgorithm.ChaCha20Poly1305));
                Assert.That(hybrid.MeetsMinimumSecurityRequirements, Is.True);
            });
        }

        [TestCaseSource(nameof(HybridPolicies))]
        public void BothSidesOfAHybridPolicyAgreeOnTheSecret(
            string hybridUri,
            string eccUri,
            int encapsulationKeyLength,
            int ciphertextLength,
            int eccKeyLength,
            int eccSecretLength)
        {
            SecurityPolicyInfo? policy = SecurityPolicies.Default.GetInfo(hybridUri);
            if (policy == null)
            {
                Assert.Ignore($"{hybridUri} is not supported on this platform.");
                return;
            }

            Assert.That(eccUri, Is.Not.Empty);

            // client creates ek + Jc.
            using var clientNonce = Nonce.CreateNonce(policy);
            Assert.That(clientNonce.Data, Has.Length.EqualTo(encapsulationKeyLength + eccKeyLength));

            // server parses it and answers with ct + Js.
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            Assert.That(serverNonce.Data, Has.Length.EqualTo(ciphertextLength + eccKeyLength));

            // client parses the answer.
            using var serverNonceAtClient = Nonce.CreateResponderNonce(policy, serverNonce.Data!);

            byte[]? serverSecret = serverNonce.GenerateSecret(clientNonceAtServer, null);
            byte[]? clientSecret = clientNonce.GenerateSecret(serverNonceAtClient, null);

            // IKM = IKMmlkem | IKMecc
            Assert.That(serverSecret, Has.Length.EqualTo(kMLKemSharedSecretLength + eccSecretLength));
            Assert.That(clientSecret, Is.EqualTo(serverSecret));
        }

        [Test]
        public void TheFactoryProducesTheSameHybridAsTheHandWrittenOne()
        {
            SecurityPolicyInfo written = SecurityPolicyInfo.ECC_ML_KEM_nistP384_ChaChaPoly;
            SecurityPolicyInfo created = SecurityPolicyInfo.ECC_ML_KEM_nistP384_AesGcm;

            Assert.Multiple(() =>
            {
                Assert.That(created.SecureChannelNonceLength, Is.EqualTo(written.SecureChannelNonceLength));
                Assert.That(created.ServerNonceLength, Is.EqualTo(written.ServerNonceLength));
                Assert.That(created.CreateSessionNonceLength, Is.EqualTo(written.CreateSessionNonceLength));
                Assert.That(created.MinimumChunkSize, Is.EqualTo(written.MinimumChunkSize));
                Assert.That(created.MinAsymmetricKeyLength, Is.EqualTo(written.MinAsymmetricKeyLength));
                Assert.That(created.MaxAsymmetricKeyLength, Is.EqualTo(written.MaxAsymmetricKeyLength));
                Assert.That(created.KeyDerivationAlgorithm, Is.EqualTo(written.KeyDerivationAlgorithm));
                Assert.That(
                    created.EphemeralKeyEncapsulationAlgorithm,
                    Is.EqualTo(written.EphemeralKeyEncapsulationAlgorithm));
                Assert.That(
                    created.CertificateThumbprintAlgorithm,
                    Is.EqualTo(written.CertificateThumbprintAlgorithm));
                Assert.That(created.SupportedCertificateTypes, Is.EqualTo(written.SupportedCertificateTypes));
                Assert.That(created.LegacySequenceNumbers, Is.EqualTo(written.LegacySequenceNumbers));
                Assert.That(created.SecureChannelEnhancements, Is.EqualTo(written.SecureChannelEnhancements));
                Assert.That(created.ClientKeyDataLength, Is.EqualTo(written.ClientKeyDataLength));
                Assert.That(created.ServerKeyDataLength, Is.EqualTo(written.ServerKeyDataLength));
            });
        }

        [Test]
        public void ThePureChaChaPolicyDiffersFromTheAesGcmPolicyOnlyInTheCipher()
        {
            SecurityPolicyInfo aesGcm = SecurityPolicyInfo.ML_DSA_ML_KEM_AesGcm;
            SecurityPolicyInfo chaCha = SecurityPolicyInfo.ML_DSA_ML_KEM_ChaChaPoly;

            Assert.Multiple(() =>
            {
                Assert.That(chaCha.Uri, Is.EqualTo(SecurityPolicies.ML_DSA_ML_KEM_ChaChaPoly));
                Assert.That(chaCha.Name, Is.EqualTo(nameof(SecurityPolicies.ML_DSA_ML_KEM_ChaChaPoly)));
                Assert.That(chaCha.IsPqcAuthenticated, Is.True);
                Assert.That(
                    chaCha.SymmetricEncryptionAlgorithm,
                    Is.EqualTo(SymmetricEncryptionAlgorithm.ChaCha20Poly1305));
                Assert.That(
                    chaCha.SymmetricSignatureAlgorithm,
                    Is.EqualTo(SymmetricSignatureAlgorithm.ChaCha20Poly1305));
                Assert.That(chaCha.IsFipsApproved, Is.False);
                Assert.That(chaCha.SecureChannelNonceLength, Is.EqualTo(aesGcm.SecureChannelNonceLength));
                Assert.That(chaCha.ServerNonceLength, Is.EqualTo(aesGcm.ServerNonceLength));
                Assert.That(chaCha.MinimumChunkSize, Is.EqualTo(aesGcm.MinimumChunkSize));
                Assert.That(chaCha.CertificateKeyAlgorithm, Is.EqualTo(aesGcm.CertificateKeyAlgorithm));
                Assert.That(chaCha.AsymmetricSignatureAlgorithm, Is.EqualTo(aesGcm.AsymmetricSignatureAlgorithm));
                Assert.That(chaCha.SupportedCertificateTypes, Is.EqualTo(aesGcm.SupportedCertificateTypes));
                Assert.That(chaCha.SymmetricEncryptionKeyLength, Is.EqualTo(aesGcm.SymmetricEncryptionKeyLength));
                Assert.That(chaCha.MeetsMinimumSecurityRequirements, Is.True);
            });
        }

        [Test]
        public void EveryPolicyOfTheProfileMappingIsBuiltIn()
        {
            string[] uris =
            [
                SecurityPolicies.ML_DSA_ML_KEM_AesGcm,
                SecurityPolicies.ML_DSA_ML_KEM_ChaChaPoly,
                SecurityPolicies.ECC_ML_KEM_nistP256_AesGcm,
                SecurityPolicies.ECC_ML_KEM_nistP256_ChaChaPoly,
                SecurityPolicies.ECC_ML_KEM_nistP384_AesGcm,
                SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly,
                SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_AesGcm,
                SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_ChaChaPoly,
                SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_AesGcm,
                SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_ChaChaPoly,
                SecurityPolicies.ECC_ML_KEM_curve25519_AesGcm,
                SecurityPolicies.ECC_ML_KEM_curve25519_ChaChaPoly,
                SecurityPolicies.ECC_ML_KEM_curve448_AesGcm,
                SecurityPolicies.ECC_ML_KEM_curve448_ChaChaPoly
            ];

            foreach (string uri in uris)
            {
                Assert.That(GetBuiltIn(uri).IsPqc, Is.True, uri);
            }
        }
    }
}
