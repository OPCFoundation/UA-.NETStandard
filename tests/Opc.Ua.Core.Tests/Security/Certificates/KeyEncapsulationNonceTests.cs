// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// The Nonce construction and shared secret calculation for the
    /// post-quantum SecurityPolicies (OPC 10000-6, Post-Quantum Key
    /// Encapsulation).
    /// </summary>
    [TestFixture]
    [Category("Nonce")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class KeyEncapsulationNonceTests
    {
        private const int kMLKem768EncapsulationKeyLength = 1184;
        private const int kMLKem768CiphertextLength = 1088;
        private const int kMLKemSharedSecretLength = 32;
        private const int kP384PublicKeyLength = 96;
        private const int kP384SharedSecretLength = 48;

        private static SecurityPolicyInfo GetPolicyOrIgnore(string securityPolicyUri)
        {
            SecurityPolicyInfo? policy = SecurityPolicies.Default.GetInfo(securityPolicyUri);
            if (policy == null)
            {
                Assert.Ignore($"{securityPolicyUri} is not supported on this platform.");
            }
            return policy!;
        }

        [Test]
        public void HybridPolicyDeclaresNonceLengths()
        {
            SecurityPolicyInfo policy = SecurityPolicyInfo.ECC_ML_KEM_nistP384_ChaChaPoly;

            Assert.That(policy.UsesKeyEncapsulation, Is.True);
            Assert.That(
                policy.SecureChannelNonceLength,
                Is.EqualTo(kMLKem768EncapsulationKeyLength + kP384PublicKeyLength));
            Assert.That(
                policy.ResponderNonceLength,
                Is.EqualTo(kMLKem768CiphertextLength + kP384PublicKeyLength));
            Assert.That(policy.MeetsMinimumSecurityRequirements, Is.True);
        }

        [Test]
        public void ExistingPoliciesUseTheSameLengthForBothNonces()
        {
            SecurityPolicyInfo policy = SecurityPolicyInfo.ECC_nistP384_ChaChaPoly;

            Assert.That(policy.UsesKeyEncapsulation, Is.False);
            Assert.That(policy.ResponderNonceLength, Is.EqualTo(policy.SecureChannelNonceLength));
        }

        [Test]
        public void HybridNoncesProduceTheSameSecretOnBothSides()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

            // client creates ek + Jc.
            using var clientNonce = Nonce.CreateNonce(policy);
            Assert.That(clientNonce.Data, Has.Length.EqualTo(policy.SecureChannelNonceLength));

            // server parses it and answers with ct + Js.
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            Assert.That(serverNonce.Data, Has.Length.EqualTo(policy.ResponderNonceLength));

            // client parses the answer.
            using var serverNonceAtClient = Nonce.CreateResponderNonce(policy, serverNonce.Data!);

            byte[]? serverSecret = serverNonce.GenerateSecret(clientNonceAtServer, null);
            byte[]? clientSecret = clientNonce.GenerateSecret(serverNonceAtClient, null);

            Assert.That(serverSecret, Is.Not.Null);
            // IKM = IKMmlkem | IKMecc
            Assert.That(serverSecret, Has.Length.EqualTo(kMLKemSharedSecretLength + kP384SharedSecretLength));
            Assert.That(clientSecret, Is.EqualTo(serverSecret));
        }

        [Test]
        public void RoleIsNotInferredFromTheLength()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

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
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

            using var clientNonce = Nonce.CreateNonce(policy);
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            using var serverNonceAtClient = Nonce.CreateResponderNonce(policy, serverNonce.Data!);

            byte[] previous = new byte[kMLKemSharedSecretLength + kP384SharedSecretLength];
            for (int ii = 0; ii < previous.Length; ii++)
            {
                previous[ii] = (byte)(ii + 1);
            }

            byte[] unchained = clientNonce.GenerateSecret(serverNonceAtClient, null)!;
            byte[] chained = clientNonce.GenerateSecret(serverNonceAtClient, previous)!;
            byte[] chainedAtServer = serverNonce.GenerateSecret(clientNonceAtServer, previous)!;

            Assert.That(chained, Is.EqualTo(chainedAtServer));
            for (int ii = 0; ii < chained.Length; ii++)
            {
                Assert.That(chained[ii], Is.EqualTo((byte)(unchained[ii] ^ previous[ii])));
            }
        }

        [Test]
        public void EachHandshakeProducesADifferentSecret()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

            using var clientNonce = Nonce.CreateNonce(policy);
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var first = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            using var second = Nonce.CreateResponderNonce(policy, clientNonceAtServer);

            Assert.That(first.Data, Is.Not.EqualTo(second.Data));
            Assert.That(
                first.GenerateSecret(clientNonceAtServer, null),
                Is.Not.EqualTo(second.GenerateSecret(clientNonceAtServer, null)));
        }

        [TestCase(-1)]
        [TestCase(1)]
        [TestCase(-kP384PublicKeyLength)]
        public void ClientNonceWithTheWrongLengthIsRejected(int delta)
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

            using var clientNonce = Nonce.CreateNonce(policy);
            byte[] data = new byte[clientNonce.Data!.Length + delta];
            Array.Copy(clientNonce.Data, data, Math.Min(data.Length, clientNonce.Data.Length));

            Assert.That(() => Nonce.CreateNonce(policy, data), Throws.ArgumentException);
        }

        [TestCase(-1)]
        [TestCase(1)]
        public void ServerNonceWithTheWrongLengthIsRejected(int delta)
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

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
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

            using var clientNonce = Nonce.CreateNonce(policy);
            byte[] data = (byte[])clientNonce.Data!.Clone();
            for (int ii = 0; ii < kMLKem768EncapsulationKeyLength - 32; ii++)
            {
                data[ii] = 0xFF;
            }

            Assert.That(() => Nonce.CreateNonce(policy, data), Throws.ArgumentException);
        }

        [Test]
        public void EccEphemeralKeyThatIsNotOnTheCurveIsRejected()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

            using var clientNonce = Nonce.CreateNonce(policy);
            byte[] data = (byte[])clientNonce.Data!.Clone();
            data[^1] ^= 0x01;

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
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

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
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);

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

        [Test]
        public void ResponderNonceForOtherPoliciesIsAnOrdinaryNonce()
        {
            SecurityPolicyInfo policy = GetPolicyOrIgnore(SecurityPolicies.ECC_nistP384);

            using var clientNonce = Nonce.CreateNonce(policy);
            using var clientNonceAtServer = Nonce.CreateNonce(policy, clientNonce.Data!);
            using var serverNonce = Nonce.CreateResponderNonce(policy, clientNonceAtServer);
            using var serverNonceAtClient = Nonce.CreateResponderNonce(policy, serverNonce.Data!);

            Assert.That(serverNonce.Data, Has.Length.EqualTo(policy.SecureChannelNonceLength));
            Assert.That(
                clientNonce.GenerateSecret(serverNonceAtClient, null),
                Is.EqualTo(serverNonce.GenerateSecret(clientNonceAtServer, null)));
        }
    }
}
