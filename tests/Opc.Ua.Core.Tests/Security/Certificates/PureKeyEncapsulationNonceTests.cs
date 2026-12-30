// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// The Nonce construction and shared secret calculation for a
    /// SecurityPolicy that uses ML-KEM on its own, without an ECC EphemeralKey
    /// (OPC 10000-6, Post-Quantum Key Encapsulation): the ClientNonce is the
    /// encapsulation key, the ServerNonce is the ciphertext and the input key
    /// material is the ML-KEM shared secret.
    /// </summary>
    [TestFixture]
    [Category("Nonce")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class PureKeyEncapsulationNonceTests
    {
        private const int kMLKem768EncapsulationKeyLength = 1184;
        private const int kMLKem768CiphertextLength = 1088;
        private const int kMLKemSharedSecretLength = 32;
        private const int kP384PublicKeyLength = 96;

        private static SecurityPolicyInfo GetPolicyOrIgnore()
        {
            SecurityPolicyInfo? policy = SecurityPolicies.Default.GetInfo(SecurityPolicies.ML_DSA_ML_KEM_AesGcm);
            if (policy == null)
            {
                Assert.Ignore($"{SecurityPolicies.ML_DSA_ML_KEM_AesGcm} is not supported on this platform.");
            }
            return policy!;
        }

        [Test]
        public void PurePolicyDeclaresNonceLengths()
        {
            SecurityPolicyInfo policy = SecurityPolicyInfo.ML_DSA_ML_KEM_AesGcm;

            Assert.That(policy.UsesKeyEncapsulation, Is.True);
            Assert.That(policy.EphemeralKeyAlgorithm, Is.EqualTo(CertificateKeyAlgorithm.MLKem));
            Assert.That(
                policy.EphemeralKeyEncapsulationAlgorithm,
                Is.EqualTo(KeyEncapsulationAlgorithm.MLKem768));
            Assert.That(policy.SecureChannelNonceLength, Is.EqualTo(kMLKem768EncapsulationKeyLength));
            Assert.That(policy.ServerNonceLength, Is.EqualTo(kMLKem768CiphertextLength));
            Assert.That(policy.ResponderNonceLength, Is.EqualTo(kMLKem768CiphertextLength));
        }

        [Test]
        public void PostQuantumPoliciesDeclareThePart6Parameters()
        {
            SecurityPolicyInfo pure = SecurityPolicyInfo.ML_DSA_ML_KEM_AesGcm;
            Assert.That(pure.IsPqc, Is.True);
            Assert.That(pure.IsPqcAuthenticated, Is.True);
            Assert.That(pure.CreateSessionNonceLength, Is.EqualTo(32));
            Assert.That(pure.MinimumChunkSize, Is.EqualTo(15360));

            SecurityPolicyInfo hybrid = SecurityPolicyInfo.ECC_ML_KEM_nistP384_ChaChaPoly;
            Assert.That(hybrid.IsPqc, Is.True);
            Assert.That(hybrid.IsPqcAuthenticated, Is.False);
            Assert.That(hybrid.CreateSessionNonceLength, Is.EqualTo(32));
            Assert.That(hybrid.MinimumChunkSize, Is.EqualTo(8192));
            Assert.That(hybrid.ServerNonceLength, Is.EqualTo(kMLKem768CiphertextLength + kP384PublicKeyLength));
        }

        [Test]
        public void ClassicPoliciesUseTheDefaultsOfThePart6Parameters()
        {
            // not specified: the same as the SecureChannelNonceLength, and the
            // minimum chunk size of OPC UA Secure Conversation.
            SecurityPolicyInfo rsa = SecurityPolicyInfo.Basic256Sha256;
            Assert.That(rsa.IsPqc, Is.False);
            Assert.That(rsa.CreateSessionNonceLength, Is.EqualTo(rsa.SecureChannelNonceLength));
            Assert.That(rsa.MinimumChunkSize, Is.EqualTo(8192));
            Assert.That(rsa.ServerNonceLength, Is.Zero);

            SecurityPolicyInfo ecc = SecurityPolicyInfo.ECC_nistP384_ChaChaPoly;
            Assert.That(ecc.IsPqc, Is.False);
            Assert.That(ecc.IsPqcAuthenticated, Is.False);
            Assert.That(ecc.CreateSessionNonceLength, Is.EqualTo(32));
            Assert.That(ecc.MinimumChunkSize, Is.EqualTo(1024));

            // the copy keeps the values and whether they were specified.
            var copy = new SecurityPolicyInfo(SecurityPolicyInfo.ML_DSA_ML_KEM_AesGcm);
            Assert.That(copy.CreateSessionNonceLength, Is.EqualTo(32));
            Assert.That(copy.MinimumChunkSize, Is.EqualTo(15360));
            Assert.That(new SecurityPolicyInfo(rsa).MinimumChunkSize, Is.EqualTo(8192));
        }

        [Test]
        public void EverySessionNonceLengthIsWithinTheRangeOfCreateSession()
        {
            foreach (SecurityPolicyInfo policy in SecurityPolicies.Default.Policies)
            {
                if (policy.Uri == SecurityPolicies.None || policy.IsDeprecated)
                {
                    continue;
                }

                // OPC 10000-4 5.7.2.2: 32 to 128 bytes.
                Assert.That(policy.CreateSessionNonceLength, Is.InRange(32, 128), policy.Name);
                Assert.That(policy.MinimumChunkSize, Is.GreaterThanOrEqualTo(1024), policy.Name);
            }
        }

        [Test]
        public void NoncesProduceTheSameSecretOnBothSides()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore();

            // client creates ek.
            using var clientNonce = Nonce.CreateNonce(policy);
            Assert.That(clientNonce.Data, Has.Length.EqualTo(kMLKem768EncapsulationKeyLength));

            // server parses it and answers with ct.
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            Assert.That(serverNonce.Data, Has.Length.EqualTo(kMLKem768CiphertextLength));

            // client parses the answer.
            using var serverNonceAtClient = Nonce.CreateResponderNonce(policy, serverNonce.Data!);

            byte[]? serverSecret = serverNonce.GenerateSecret(clientNonceAtServer, null);
            byte[]? clientSecret = clientNonce.GenerateSecret(serverNonceAtClient, null);

            Assert.That(serverSecret, Is.Not.Null);
            // IKM = IKMmlkem, nothing else.
            Assert.That(serverSecret, Has.Length.EqualTo(kMLKemSharedSecretLength));
            Assert.That(clientSecret, Is.EqualTo(serverSecret));
        }

        [Test]
        public void RoleIsNotInferredFromTheLength()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore();

            using var clientNonce = Nonce.CreateNonce(policy);
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);

            // the nonce of the responder is only accepted by CreateResponderNonce.
            Assert.That(() => Nonce.CreateNonce(policy, serverNonce.Data!), Throws.ArgumentException);

            using var serverNonceAtClient = Nonce.CreateResponderNonce(policy, serverNonce.Data!);
            Assert.That(
                clientNonce.GenerateSecret(serverNonceAtClient, null),
                Is.EqualTo(serverNonce.GenerateSecret(clientNonceAtServer, null)));
        }

        [Test]
        public void RenewalChainsThePreviousSecret()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore();

            using var clientNonce = Nonce.CreateNonce(policy);
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            using var serverNonceAtClient = Nonce.CreateResponderNonce(policy, serverNonce.Data!);

            byte[] previous = new byte[kMLKemSharedSecretLength];
            for (int ii = 0; ii < previous.Length; ii++)
            {
                previous[ii] = (byte)(ii + 1);
            }

            byte[] unchained = clientNonce.GenerateSecret(serverNonceAtClient, null)!;
            byte[] chained = clientNonce.GenerateSecret(serverNonceAtClient, previous)!;
            byte[] chainedAtServer = serverNonce.GenerateSecret(clientNonceAtServer, previous)!;

            Assert.That(chained, Has.Length.EqualTo(kMLKemSharedSecretLength));
            Assert.That(chained, Is.EqualTo(chainedAtServer));
            for (int ii = 0; ii < chained.Length; ii++)
            {
                Assert.That(chained[ii], Is.EqualTo((byte)(unchained[ii] ^ previous[ii])));
            }
        }

        [Test]
        public void EachHandshakeProducesADifferentSecret()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore();

            using var clientNonce = Nonce.CreateNonce(policy);
            using var otherClientNonce = Nonce.CreateNonce(policy);
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var first = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            using var second = Nonce.CreateResponderNonce(policy, clientNonceAtServer);

            Assert.That(otherClientNonce.Data, Is.Not.EqualTo(clientNonce.Data));
            Assert.That(first.Data, Is.Not.EqualTo(second.Data));
            Assert.That(
                first.GenerateSecret(clientNonceAtServer, null),
                Is.Not.EqualTo(second.GenerateSecret(clientNonceAtServer, null)));
        }

        /// <summary>
        /// The Nonce of the hybrid policies carries an ECC EphemeralKey after
        /// the ML-KEM part. A Nonce of that form is not a Nonce of this policy.
        /// </summary>
        [TestCase(-1)]
        [TestCase(1)]
        [TestCase(kP384PublicKeyLength)]
        public void ClientNonceWithTheWrongLengthIsRejected(int delta)
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore();

            using var clientNonce = Nonce.CreateNonce(policy);
            byte[] data = new byte[clientNonce.Data!.Length + delta];
            Array.Copy(clientNonce.Data, data, Math.Min(data.Length, clientNonce.Data.Length));

            Assert.That(() => Nonce.CreateNonce(policy, data), Throws.ArgumentException);
        }

        [TestCase(-1)]
        [TestCase(1)]
        [TestCase(kP384PublicKeyLength)]
        public void ServerNonceWithTheWrongLengthIsRejected(int delta)
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore();

            using var clientNonce = Nonce.CreateNonce(policy);
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            byte[] data = new byte[serverNonce.Data!.Length + delta];
            Array.Copy(serverNonce.Data, data, Math.Min(data.Length, serverNonce.Data.Length));

            Assert.That(() => Nonce.CreateResponderNonce(policy, data), Throws.ArgumentException);
        }

        /// <summary>
        /// FIPS 203 7.2: an encapsulation key whose coefficients are not
        /// reduced modulo q fails the encapsulation key check.
        /// </summary>
        [Test]
        public void EncapsulationKeyThatFailsTheModulusCheckIsRejected()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore();

            using var clientNonce = Nonce.CreateNonce(policy);
            byte[] data = (byte[])clientNonce.Data!.Clone();
            for (int ii = 0; ii < kMLKem768EncapsulationKeyLength - 32; ii++)
            {
                data[ii] = 0xFF;
            }

            Assert.That(() => Nonce.CreateNonce(policy, data), Throws.ArgumentException);
        }

        /// <summary>
        /// ML-KEM decapsulation never fails for a ciphertext of the right
        /// length (implicit rejection): a modified ciphertext yields a
        /// different secret, so the channel keys do not match and the first
        /// symmetric message fails verification.
        /// </summary>
        [Test]
        public void TamperedCiphertextProducesADifferentSecret()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore();

            using var clientNonce = Nonce.CreateNonce(policy);
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);

            byte[] data = (byte[])serverNonce.Data!.Clone();
            data[0] ^= 0x01;
            using var tampered = Nonce.CreateResponderNonce(policy, data);

            Assert.That(
                clientNonce.GenerateSecret(tampered, null),
                Is.Not.EqualTo(serverNonce.GenerateSecret(clientNonceAtServer, null)));
        }

        [Test]
        public void ResponderNonceRequiresAnInitiatorNonce()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore();

            Assert.That(
                () => Nonce.CreateResponderNonce(policy, (Nonce?)null),
                Throws.ArgumentException);

            using var clientNonce = Nonce.CreateNonce(policy);
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            using var serverNonceAtClient = Nonce.CreateResponderNonce(policy, serverNonce.Data!);

            // a ciphertext is not an EphemeralKey.
            Assert.That(
                () => Nonce.CreateResponderNonce(policy, serverNonceAtClient),
                Throws.ArgumentException);
        }
    }
}
