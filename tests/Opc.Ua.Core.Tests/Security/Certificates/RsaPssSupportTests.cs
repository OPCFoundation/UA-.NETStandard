// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// The probe that decides whether security policies with RSASSA-PSS signatures are offered.
    /// </summary>
    [TestFixture]
    [Category("Security")]
    [Parallelizable]
    public sealed class RsaPssSupportTests
    {
#if !NETFRAMEWORK
        /// <summary>
        /// The probe verifies a stored signature. It must give the same answer as signing and
        /// verifying with a key of the platform. .NET Framework does not use the probe.
        /// </summary>
        [Test]
        public void KnownSignatureProbeAgreesWithSigning()
        {
            Assert.That(RsaUtils.TryVerifyKnownRSAPssSignature(), Is.EqualTo(CanSignAndVerify()));
        }
#endif

        /// <summary>
        /// The policies depend on the probe through the lazy value.
        /// </summary>
        [Test]
        public void SupportedPlatformOffersThePssPolicy()
        {
            Assume.That(CanSignAndVerify(), Is.True);

            Assert.That(RsaUtils.IsSupportingRSAPssSign.Value, Is.True);
            Assert.That(
                SecurityPolicies.Default.GetInfo(SecurityPolicies.Aes256_Sha256_RsaPss),
                Is.Not.Null);
        }

        private static bool CanSignAndVerify()
        {
            byte[] data = [1, 2, 3, 4];
            try
            {
#if NETFRAMEWORK
                using var rsa = new RSACng(2048);
#else
                using var rsa = RSA.Create(2048);
#endif
                byte[] signature = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
                return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            }
            catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
            {
                return false;
            }
        }
    }
}
