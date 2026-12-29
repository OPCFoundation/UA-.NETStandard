// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: certificates are disposed by using declarations in each test.
#pragma warning disable CA2000
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Security
{
    [TestFixture]
    [Category("Security")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class SecurityPoliciesTests
    {
        /// <summary>
        /// Verifies provider-facing algorithm identifiers match the policy's specified key strength.
        /// </summary>
        [TestCase(SecurityPolicies.Aes128_Sha256_RsaOaep, SymmetricEncryptionAlgorithm.Aes128Cbc,
            SymmetricSignatureAlgorithm.HmacSha256, 16)]
        [TestCase(SecurityPolicies.ECC_nistP384_AesGcm, SymmetricEncryptionAlgorithm.Aes256Gcm,
            SymmetricSignatureAlgorithm.Aes256Gcm, 32)]
        [TestCase(SecurityPolicies.ECC_curve448_AesGcm, SymmetricEncryptionAlgorithm.Aes256Gcm,
            SymmetricSignatureAlgorithm.Aes256Gcm, 32)]
        public void SecurityPolicySymmetricAlgorithmsMatchKeyLengths(
            string uri,
            SymmetricEncryptionAlgorithm encryption,
            SymmetricSignatureAlgorithm signature,
            int keyLength)
        {
            SecurityPolicyInfo policy = uri switch
            {
                SecurityPolicies.Aes128_Sha256_RsaOaep => SecurityPolicyInfo.Aes128_Sha256_RsaOaep,
                SecurityPolicies.ECC_nistP384_AesGcm => SecurityPolicyInfo.ECC_nistP384_AesGcm,
                _ => SecurityPolicyInfo.ECC_curve448_AesGcm
            };
            using (Assert.EnterMultipleScope())
            {
                Assert.That(policy.SymmetricEncryptionAlgorithm, Is.EqualTo(encryption));
                Assert.That(policy.SymmetricSignatureAlgorithm, Is.EqualTo(signature));
                Assert.That(policy.SymmetricEncryptionKeyLength, Is.EqualTo(keyLength));
            }
        }

        /// <summary>
        /// Verifies an unknown URI cannot borrow support from a recognized policy name.
        /// </summary>
        [TestCase(SecurityPolicies.Basic256Sha256 + "Foo")]
        [TestCase(SecurityPolicies.None + "Unknown")]
        [TestCase("urn:unsupported:Basic256Sha256")]
        [TestCase(nameof(SecurityPolicies.Basic256Sha256))]
        public void ValidateSecurityPoliciesRejectsUnknownUriSubstrings(string uri)
        {
            var configuration = new ServerConfiguration
            {
                SecurityPolicies =
                [
                    new ServerSecurityPolicy
                    {
                        SecurityMode = MessageSecurityMode.SignAndEncrypt,
                        SecurityPolicyUri = uri
                    },
                    new ServerSecurityPolicy
                    {
                        SecurityMode = MessageSecurityMode.SignAndEncrypt,
                        SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                    }
                ]
            };
            configuration.ValidateSecurityPolicies();
            Assert.That(configuration.SecurityPolicies, Has.Count.EqualTo(1));
            Assert.That(configuration.SecurityPolicies[0].SecurityPolicyUri,
                Is.EqualTo(SecurityPolicies.Basic256Sha256));
        }

        /// <summary>
        /// Verifies a registered but platform-disabled variant is not advertised through its supported base name.
        /// </summary>
        [Test]
        public void ValidateSecurityPoliciesRejectsPlatformDisabledVariant()
        {
            const string uri = SecurityPolicies.Basic256Sha256 + "_AuditUnsupported";
            using IDisposable registration = SecurityPolicies.Default.Register(new SecurityPolicyInfo(uri)
            {
                PlatformSupport = () => false
            });
            var configuration = new ServerConfiguration
            {
                SecurityPolicies =
                [
                    new ServerSecurityPolicy
                    {
                        SecurityMode = MessageSecurityMode.SignAndEncrypt,
                        SecurityPolicyUri = uri
                    }
                ]
            };
            configuration.ValidateSecurityPolicies();
            Assert.That(configuration.SecurityPolicies, Is.Empty);
        }

        [Test]
        public void LookupHelpersHandleKnownShortFullAndUnknownPolicies()
        {
            SecurityPolicyInfo none = SecurityPolicies.Default.GetInfo(null!)!;
            Assert.That(none, Is.SameAs(SecurityPolicyInfo.None));
            Assert.That(SecurityPolicies.Default.GetInfo(string.Empty), Is.SameAs(SecurityPolicyInfo.None));

            SecurityPolicyInfo basicByUri = SecurityPolicies.Default.GetInfo(SecurityPolicies.Basic256Sha256)!;
            SecurityPolicyInfo basicByName = SecurityPolicies.Default.GetInfo(nameof(SecurityPolicies.Basic256Sha256))!;
            Assert.That(basicByUri, Is.Not.Null);
            Assert.That(basicByName, Is.SameAs(basicByUri));
            Assert.That(SecurityPolicies.Default.GetUri(nameof(SecurityPolicies.Basic256Sha256)), Is.EqualTo(SecurityPolicies.Basic256Sha256));
            Assert.That(SecurityPolicies.Default.GetDisplayName(SecurityPolicies.Basic256Sha256), Is.EqualTo(nameof(SecurityPolicies.Basic256Sha256)));
            Assert.That(SecurityPolicies.Default.IsValidSecurityPolicyUri(SecurityPolicies.Basic256Sha256), Is.True);

            Assert.That(SecurityPolicies.Default.GetInfo("UnknownPolicy"), Is.Null);
            Assert.That(SecurityPolicies.Default.GetUri("UnknownPolicy"), Is.Null);
            Assert.That(SecurityPolicies.Default.GetDisplayName("urn:unknown"), Is.Null);
            Assert.That(SecurityPolicies.Default.IsValidSecurityPolicyUri("urn:unknown"), Is.False);
            Assert.That(SecurityPolicies.Default.GetDisplayNames(), Does.Contain(nameof(SecurityPolicies.Basic256Sha256)));
            Assert.That(SecurityPolicies.Default.GetDefaultDeprecatedUris(), Does.Contain(SecurityPolicies.Basic256));
            Assert.That(SecurityPolicies.Default.GetDefaultUris(), Does.Contain(SecurityPolicies.Basic256Sha256));
        }

        [Test]
        public void RegisterRejectsNullAndDuplicatePolicies()
        {
            Assert.That(
                () => SecurityPolicies.Default.Register(null!),
                Throws.TypeOf<ArgumentNullException>().With.Property("ParamName").EqualTo("securityPolicy"));

            var policy = new SecurityPolicyInfo(SecurityPolicies.BaseUri + "TestDuplicatePolicy")
            {
                PlatformSupport = () => true
            };

            using IDisposable registration = SecurityPolicies.Default.Register(policy);

            Assert.That(
                () => SecurityPolicies.Default.Register(new SecurityPolicyInfo(policy.Uri, "OtherName")),
                Throws.TypeOf<InvalidOperationException>());
            Assert.That(
                () => SecurityPolicies.Default.Register(new SecurityPolicyInfo(SecurityPolicies.BaseUri + "OtherPolicy", policy.Name)),
                Throws.TypeOf<InvalidOperationException>());
            Assert.That(
                () => SecurityPolicies.Default.Register(new SecurityPolicyInfo(SecurityPolicyInfo.Basic256Sha256)),
                Throws.TypeOf<InvalidOperationException>());
        }

        [Test]
        public void RegisterLightsUpCurvePoliciesFromOutsideCore()
        {
            using IDisposable curve25519 = SecurityPolicies.Default.Register(
                WithPlatformSupport(SecurityPolicyInfo.ECC_curve25519, isDefaultEcc: true),
                replaceExisting: true);
            using IDisposable curve25519AesGcm = SecurityPolicies.Default.Register(
                WithPlatformSupport(SecurityPolicyInfo.ECC_curve25519_AesGcm, isDefaultEcc: false),
                replaceExisting: true);
            using IDisposable curve25519ChaChaPoly = SecurityPolicies.Default.Register(
                WithPlatformSupport(SecurityPolicyInfo.ECC_curve25519_ChaChaPoly, isDefaultEcc: false),
                replaceExisting: true);
            using IDisposable curve448 = SecurityPolicies.Default.Register(
                WithPlatformSupport(SecurityPolicyInfo.ECC_curve448, isDefaultEcc: true),
                replaceExisting: true);
            using IDisposable curve448AesGcm = SecurityPolicies.Default.Register(
                WithPlatformSupport(SecurityPolicyInfo.ECC_curve448_AesGcm, isDefaultEcc: false),
                replaceExisting: true);
            using IDisposable curve448ChaChaPoly = SecurityPolicies.Default.Register(
                WithPlatformSupport(SecurityPolicyInfo.ECC_curve448_ChaChaPoly, isDefaultEcc: false),
                replaceExisting: true);

            string[] policyUris =
            [
                SecurityPolicies.ECC_curve25519,
                SecurityPolicies.ECC_curve25519_AesGcm,
                SecurityPolicies.ECC_curve25519_ChaChaPoly,
                SecurityPolicies.ECC_curve448,
                SecurityPolicies.ECC_curve448_AesGcm,
                SecurityPolicies.ECC_curve448_ChaChaPoly
            ];

            Assert.Multiple(() =>
            {
                foreach (string policyUri in policyUris)
                {
                    SecurityPolicyInfo info = SecurityPolicies.Default.GetInfo(policyUri)!;
                    Assert.That(info, Is.Not.Null, policyUri);
                    Assert.That(SecurityPolicies.Default.GetUri(info!.Name), Is.EqualTo(policyUri), policyUri);
                    Assert.That(SecurityPolicies.Default.GetDisplayName(policyUri), Is.EqualTo(info.Name), policyUri);
                    Assert.That(SecurityPolicies.Default.GetDisplayNames(), Does.Contain(info.Name), policyUri);
                }

                Assert.That(SecurityPolicies.Default.GetDefaultEccUris(), Does.Contain(SecurityPolicies.ECC_curve25519));
                Assert.That(SecurityPolicies.Default.GetDefaultEccUris(), Does.Contain(SecurityPolicies.ECC_curve448));
                Assert.That(
                    CertificateIdentifier.MapSecurityPolicyToCertificateTypes(SecurityPolicies.ECC_curve25519),
                    Does.Contain(ObjectTypeIds.EccCurve25519ApplicationCertificateType));
                Assert.That(
                    CertificateIdentifier.MapSecurityPolicyToCertificateTypes(SecurityPolicies.ECC_curve448),
                    Does.Contain(ObjectTypeIds.EccCurve448ApplicationCertificateType));
                Assert.That(
                    CryptoUtils.GetCurveFromCertificateTypeId(ObjectTypeIds.EccCurve25519ApplicationCertificateType),
                    Is.Not.Null);
                Assert.That(
                    CryptoUtils.GetCurveFromCertificateTypeId(ObjectTypeIds.EccCurve448ApplicationCertificateType),
                    Is.Not.Null);
            });
        }

        /// <summary>
        /// A policy contributed through the container reaches the registry that
        /// container owns, and deliberately does not reach anyone else's.
        /// </summary>
        /// <remarks>
        /// Before the policy set became an object this registered into
        /// process-wide state, so one application's policy was visible to every
        /// other application in the process.
        /// </remarks>
        [Test]
        public void AddSecurityPolicyRegistersPoliciesThroughDependencyInjection()
        {
            var policy = new SecurityPolicyInfo(SecurityPolicies.BaseUri + "DependencyInjectionPolicy")
            {
                PlatformSupport = () => true,
                IsDefault = true,
                SupportedCertificateTypes = [ObjectTypeIds.RsaSha256ApplicationCertificateType]
            };

            var services = new ServiceCollection();
            services.AddOpcUa().AddSecurityPolicy(policy);

            using (ServiceProvider provider = services.BuildServiceProvider())
            {
                ISecurityPolicyRegistry registry = provider.GetRequiredService<ISecurityPolicyRegistry>();

                Assert.That(registry, Is.Not.Null);
                Assert.That(registry.GetInfo(policy.Uri), Is.SameAs(policy));
                Assert.That(registry.GetDefaultUris(), Does.Contain(policy.Uri));

                // The container's registry owns the policy; the fallback does not.
                Assert.That(SecurityPolicies.Default.GetInfo(policy.Uri), Is.Null);
            }

            Assert.That(SecurityPolicies.Default.GetInfo(policy.Uri), Is.Null);
        }

        [TestCaseSource(nameof(SecurityConfigurationSupportedPolicyCases))]
        public void SecurityConfigurationBuildsExpectedSupportedPolicySet(
            bool hasCertificateType,
            NodeId certificateType,
            string[] expectedPolicyUris)
        {
            SecurityConfiguration securityConfiguration = hasCertificateType
                ? new SecurityConfiguration
                {
                    ApplicationCertificates =
                    [
                        CreateCertificateIdentifier(certificateType)
                    ]
                }
                : new SecurityConfiguration
                {
                    ApplicationCertificate = new CertificateIdentifier()
                };

            Assert.That(securityConfiguration.SupportedSecurityPolicies, Is.EqualTo(SupportedOnly(expectedPolicyUris)));
        }

        [Test]
        public void EmptyPolicyEncryptDecryptAndSignAreNoOps()
        {
            _ = NUnitTelemetryContext.Create().CreateLogger<SecurityPoliciesTests>();
            byte[] plainText = [1, 2, 3];

            EncryptedData encrypted = SecurityPolicies.Default.Encrypt(null!, string.Empty, plainText);
            Assert.That(encrypted.Algorithm, Is.Null);
            Assert.That(encrypted.Data, Is.EqualTo(plainText));
            Assert.That(SecurityPolicies.Default.Decrypt(null!, string.Empty, encrypted), Is.EqualTo(plainText));
            Assert.That(SecurityPolicies.Default.Decrypt(null!, string.Empty, null), Is.Null);

            using Certificate certificate = CertificateBuilder
                .Create("CN=SecurityPolicies NoOp")
                .SetRSAKeySize(2048)
                .CreateForRSA();

            SignatureData emptyPolicySignature = SecurityPolicies.Default.CreateSignatureData(
                string.Empty,
                certificate,
                null,
                null,
                null,
                null,
                null,
                null);
            Assert.That(emptyPolicySignature.Algorithm, Is.Null);
            Assert.That(SecurityPolicies.Default.VerifySignatureData(null!, string.Empty, certificate, null, null, null, null, null, null), Is.True);

            SignatureData noneSignature = SecurityPolicies.Default.CreateSignatureData(
                SecurityPolicyInfo.None,
                certificate,
                plainText);
            Assert.That(noneSignature.Algorithm, Is.Null);
            Assert.That(noneSignature.Signature.IsNull, Is.True);
            Assert.That(SecurityPolicies.Default.VerifySignatureData(noneSignature, SecurityPolicyInfo.None, certificate, plainText), Is.True);
        }

        [Test]
        public async Task NoSecurityEncryptAndDecryptAreNoOpsAsync(
            [Values(null, "", SecurityPolicies.None, "None")] string? policyUri,
            [Values] bool empty)
        {
            byte[] plainText = empty ? [] : [1, 2, 3];

            EncryptedData encrypted = SecurityPolicies.Default.Encrypt(null!, policyUri!, plainText);
            Assert.That(encrypted.Algorithm, Is.Null);
            Assert.That(encrypted.Data, Is.EqualTo(plainText));
            Assert.That(SecurityPolicies.Default.Decrypt(null!, policyUri!, encrypted), Is.SameAs(encrypted.Data));
            Assert.That(SecurityPolicies.Default.Decrypt(null!, policyUri!, null), Is.Null);
            Assert.That(
                await SecurityPolicies.Default.DecryptAsync(null!, policyUri!, encrypted).ConfigureAwait(false),
                Is.SameAs(encrypted.Data));
            Assert.That(
                await SecurityPolicies.Default.DecryptAsync(null!, policyUri!, null).ConfigureAwait(false),
                Is.Null);
        }

        /// <summary>
        /// Verifies absent or empty signatures are accepted only by the policy that does not require signing.
        /// </summary>
        [Test]
        public void MissingSignatureIsAcceptedOnlyWithoutSigning(
            [Values(SecurityPolicies.None, SecurityPolicies.Basic256Sha256,
                SecurityPolicies.Aes128_Sha256_RsaOaep, SecurityPolicies.Aes256_Sha256_RsaPss)] string policyUri,
            [Values("null", "missing", "empty")] string signatureKind)
        {
            using Certificate certificate = CertificateBuilder
                .Create("CN=Missing Signature")
                .SetRSAKeySize(2048)
                .CreateForRSA();
            SignatureData signature = (signatureKind switch
            {
                "null" => null,
                "missing" => new SignatureData(),
                _ => new SignatureData
                {
                    Algorithm = SecurityAlgorithms.RsaSha256,
                    Signature = ByteString.Empty
                }
            })!;

            Assert.That(SecurityPolicies.Default.VerifySignatureData(
                signature!, policyUri, certificate, [1, 2, 3]),
                Is.EqualTo(policyUri == SecurityPolicies.None));
        }

        [Test]
        public void UnsupportedPoliciesThrowExpectedServiceResultExceptions()
        {
            ILogger logger = NUnitTelemetryContext.Create().CreateLogger<SecurityPoliciesTests>();
            var encrypted = new EncryptedData { Algorithm = "unknown", Data = [1] };

            ServiceResultException encryptException = Assert.Throws<ServiceResultException>(
                () => SecurityPolicies.Default.Encrypt(null!, "UnknownPolicy", [1]));
            Assert.That(encryptException.StatusCode, Is.EqualTo(StatusCodes.BadSecurityPolicyRejected));

            ServiceResultException decryptException = Assert.Throws<ServiceResultException>(
                () => SecurityPolicies.Default.Decrypt(null!, "UnknownPolicy", encrypted));
            Assert.That(decryptException.StatusCode, Is.EqualTo(StatusCodes.BadSecurityPolicyRejected));

            using Certificate certificate = CertificateBuilder
                .Create("CN=SecurityPolicies Unsupported")
                .SetRSAKeySize(2048)
                .CreateForRSA();

            ServiceResultException createException = Assert.Throws<ServiceResultException>(
                () => SecurityPolicies.Default.CreateSignatureData("UnknownPolicy", certificate, [1]));
            Assert.That(createException.StatusCode, Is.EqualTo(StatusCodes.BadSecurityPolicyRejected));

            ServiceResultException verifyException = Assert.Throws<ServiceResultException>(
                () => SecurityPolicies.Default.VerifySignatureData(new SignatureData(), "UnknownPolicy", certificate, [1]));
            Assert.That(verifyException.StatusCode, Is.EqualTo(StatusCodes.BadSecurityPolicyRejected));
        }

        [TestCase(SecurityPolicies.Basic128Rsa15, SecurityAlgorithms.Rsa15)]
        [TestCase(SecurityPolicies.Basic256, SecurityAlgorithms.RsaOaep)]
        [TestCase(SecurityPolicies.Aes128_Sha256_RsaOaep, SecurityAlgorithms.RsaOaep)]
        [TestCase(SecurityPolicies.Aes256_Sha256_RsaPss, SecurityAlgorithms.RsaOaepSha256)]
        public void RsaEncryptDecryptRoundTripsForSupportedPolicies(string policyUri, string expectedAlgorithm)
        {
            if (SecurityPolicies.Default.GetInfo(policyUri) == null)
            {
                Assert.Ignore("Policy is not supported by this platform.");
            }

            _ = NUnitTelemetryContext.Create().CreateLogger<SecurityPoliciesTests>();
            using Certificate certificate = CertificateBuilder
                .Create("CN=SecurityPolicies Encrypt")
                .SetRSAKeySize(2048)
                .CreateForRSA();
            byte[] plainText = [10, 20, 30, 40];

            EncryptedData encrypted = SecurityPolicies.Default.Encrypt(certificate, policyUri, plainText);
            Assert.That(encrypted.Algorithm, Is.EqualTo(expectedAlgorithm));
            Assert.That(encrypted.Data, Is.Not.EqualTo(plainText));

            byte[] decrypted = SecurityPolicies.Default.Decrypt(certificate, policyUri, encrypted)!;
            Assert.That(decrypted, Is.EqualTo(plainText));
        }

        [TestCase(SecurityPolicies.Basic128Rsa15)]
        [TestCase(SecurityPolicies.Basic256Sha256)]
        [TestCase(SecurityPolicies.Aes256_Sha256_RsaPss)]
        public void SignatureDataRoundTripsForSupportedRsaPolicies(string policyUri)
        {
            if (SecurityPolicies.Default.GetInfo(policyUri) == null)
            {
                Assert.Ignore("Policy is not supported by this platform.");
            }

            using Certificate certificate = CertificateBuilder
                .Create("CN=SecurityPolicies Signature")
                .SetRSAKeySize(2048)
                .CreateForRSA();
            byte[] data = [1, 3, 5, 7, 9];

            SignatureData signature = SecurityPolicies.Default.CreateSignatureData(policyUri, certificate, data);
            Assert.That(signature.Algorithm, Is.Not.Null);
            Assert.That(signature.Signature.IsNull, Is.False);
            Assert.That(SecurityPolicies.Default.VerifySignatureData(signature, policyUri, certificate, data), Is.True);

            ServiceResultException sre = Assert.Throws<ServiceResultException>(
                () => SecurityPolicies.Default.VerifySignatureData(
                    new SignatureData { Algorithm = "unexpected", Signature = signature.Signature },
                    policyUri,
                    certificate,
                    data));
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        public void EnhancedSignatureDataSignsEveryChannelInput(int inputIndex)
        {
            if (SecurityPolicies.Default.GetInfo(SecurityPolicies.RSA_DH_AesGcm) == null)
            {
                Assert.Ignore("Policy is not supported by this platform.");
            }

            using Certificate certificate = CertificateBuilder
                .Create("CN=SecurityPolicies Enhanced")
                .SetRSAKeySize(2048)
                .CreateForRSA();

            byte[][] inputs =
            [
                [1, 11],
                [2, 12],
                [3, 13],
                [4, 14],
                [5, 15],
                [6, 16]
            ];
            SignatureData signature = SecurityPolicies.Default.CreateSignatureData(
                SecurityPolicies.RSA_DH_AesGcm,
                certificate,
                inputs[0],
                inputs[1],
                inputs[2],
                inputs[3],
                inputs[4],
                inputs[5]);

            Assert.That(signature.Signature.IsNull, Is.False);
            Assert.That(
                VerifyEnhancedSignature(signature, certificate, inputs),
                Is.True);

            byte[][] mutatedInputs = new byte[inputs.Length][];
            for (int ii = 0; ii < inputs.Length; ii++)
            {
                mutatedInputs[ii] = (byte[])inputs[ii].Clone();
            }
            mutatedInputs[inputIndex][0]++;

            Assert.That(
                VerifyEnhancedSignature(signature, certificate, mutatedInputs),
                Is.False);
        }

        /// <summary>
        /// OPC 10000-4 6.1.8 (Table 101): for an enhanced user token policy the
        /// UserTokenSignature data on a SecurityMode None channel is
        /// ServerNonce | HASH(ServerCertificate) | ClientNonce; otherwise the full
        /// channel-bound data is signed, and legacy policies keep ServerCertificate | ServerNonce.
        /// </summary>
        [TestCase(SecurityPolicies.ECC_nistP256)]
        [TestCase(SecurityPolicies.RSA_DH_AesGcm)]
        [TestCase(SecurityPolicies.Basic256Sha256)]
        public void UserTokenSignatureDataFollowsChannelSecurityMode(string policyUri)
        {
            SecurityPolicyInfo policy = SecurityPolicies.Default.Find(policyUri)!;
            byte[] thumbprint = [1];
            byte[] serverNonce = [2, 2];
            byte[] serverCertificate = [3, 3, 3];
            byte[] serverChannelCertificate = [4];
            byte[] clientCertificate = [5];
            byte[] clientChannelCertificate = [6];
            byte[] clientNonce = [7, 7];

            byte[] none = policy.GetUserTokenSignatureData(
                thumbprint, serverNonce, serverCertificate, serverChannelCertificate,
                clientCertificate, clientChannelCertificate, clientNonce, MessageSecurityMode.None);
            byte[] secured = policy.GetUserTokenSignatureData(
                thumbprint, serverNonce, serverCertificate, serverChannelCertificate,
                clientCertificate, clientChannelCertificate, clientNonce, MessageSecurityMode.SignAndEncrypt);
            byte[] withoutMode = policy.GetUserTokenSignatureData(
                thumbprint, serverNonce, serverCertificate, serverChannelCertificate,
                clientCertificate, clientChannelCertificate, clientNonce);

            Assert.That(secured, Is.EqualTo(withoutMode));
            if (policy.SecureChannelEnhancements)
            {
                // CA1850: SHA256.HashData() is .NET 5+ only and the suite still targets net48.
#pragma warning disable CA1850
                using var hash = System.Security.Cryptography.SHA256.Create();
                Assert.That(policy.CertificateThumbprintAlgorithm, Is.EqualTo(CertificateThumbprintAlgorithm.SHA256));
                byte[] expected = [.. serverNonce, .. hash.ComputeHash(serverCertificate), .. clientNonce];
#pragma warning restore CA1850
                Assert.That(none, Is.EqualTo(expected));
            }
            else
            {
                Assert.That(none, Is.EqualTo(withoutMode));
                Assert.That(none, Is.EqualTo(new byte[] { 3, 3, 3, 2, 2 }));
            }
        }

        private static bool VerifyEnhancedSignature(
            SignatureData signature,
            Certificate certificate,
            byte[][] inputs)
        {
            return SecurityPolicies.Default.VerifySignatureData(
                signature,
                SecurityPolicies.RSA_DH_AesGcm,
                certificate,
                inputs[0],
                inputs[1],
                inputs[2],
                inputs[3],
                inputs[4],
                inputs[5]);
        }

        private static SecurityPolicyInfo WithPlatformSupport(SecurityPolicyInfo policy, bool isDefaultEcc)
        {
            return new SecurityPolicyInfo(policy)
            {
                PlatformSupport = () => true,
                IsDefaultEcc = isDefaultEcc
            };
        }

        private static IEnumerable<TestCaseData> SecurityConfigurationSupportedPolicyCases()
        {
            yield return new TestCaseData(
                false,
                NodeId.Null,
                new[]
                {
                    SecurityPolicies.None,
                    SecurityPolicies.Basic256Sha256,
                    SecurityPolicies.Aes128_Sha256_RsaOaep,
                    SecurityPolicies.Aes256_Sha256_RsaPss,
                    SecurityPolicies.RSA_DH_AesGcm,
                    SecurityPolicies.RSA_DH_ChaChaPoly
                }).SetName("SecurityConfigurationBuildsExpectedSupportedPolicySetForNullCertificateType");

            yield return new TestCaseData(
                true,
                ObjectTypeIds.ApplicationCertificateType,
                new[]
                {
                    SecurityPolicies.None,
                    SecurityPolicies.Basic256Sha256,
                    SecurityPolicies.Aes128_Sha256_RsaOaep,
                    SecurityPolicies.Aes256_Sha256_RsaPss,
                    SecurityPolicies.RSA_DH_AesGcm,
                    SecurityPolicies.RSA_DH_ChaChaPoly,
                    SecurityPolicies.Basic128Rsa15,
                    SecurityPolicies.Basic256
                }).SetName("SecurityConfigurationBuildsExpectedSupportedPolicySetForApplicationCertificateType");

            yield return new TestCaseData(
                true,
                ObjectTypeIds.RsaSha256ApplicationCertificateType,
                new[]
                {
                    SecurityPolicies.None,
                    SecurityPolicies.Basic256Sha256,
                    SecurityPolicies.Aes128_Sha256_RsaOaep,
                    SecurityPolicies.Aes256_Sha256_RsaPss,
                    SecurityPolicies.RSA_DH_AesGcm,
                    SecurityPolicies.RSA_DH_ChaChaPoly,
                    SecurityPolicies.Basic128Rsa15,
                    SecurityPolicies.Basic256
                }).SetName("SecurityConfigurationBuildsExpectedSupportedPolicySetForRsaSha256CertificateType");

            yield return new TestCaseData(
                true,
                ObjectTypeIds.RsaMinApplicationCertificateType,
                new[]
                {
                    SecurityPolicies.None,
                    SecurityPolicies.Basic128Rsa15,
                    SecurityPolicies.Basic256
                }).SetName("SecurityConfigurationBuildsExpectedSupportedPolicySetForRsaMinCertificateType");

            yield return new TestCaseData(
                true,
                ObjectTypeIds.EccNistP256ApplicationCertificateType,
                new[]
                {
                    SecurityPolicies.None,
                    SecurityPolicies.ECC_nistP256,
                    SecurityPolicies.ECC_nistP256_AesGcm,
                    SecurityPolicies.ECC_nistP256_ChaChaPoly,
                    SecurityPolicies.ECC_ML_KEM_nistP256_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_nistP256_ChaChaPoly
                }).SetName("SecurityConfigurationBuildsExpectedSupportedPolicySetForEccNistP256CertificateType");

            yield return new TestCaseData(
                true,
                ObjectTypeIds.EccNistP384ApplicationCertificateType,
                new[]
                {
                    SecurityPolicies.None,
                    SecurityPolicies.ECC_nistP256,
                    SecurityPolicies.ECC_nistP256_AesGcm,
                    SecurityPolicies.ECC_nistP256_ChaChaPoly,
                    SecurityPolicies.ECC_nistP384,
                    SecurityPolicies.ECC_nistP384_AesGcm,
                    SecurityPolicies.ECC_nistP384_ChaChaPoly,
                    SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly,
                    SecurityPolicies.ECC_ML_KEM_nistP384_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_nistP256_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_nistP256_ChaChaPoly
                }).SetName("SecurityConfigurationBuildsExpectedSupportedPolicySetForEccNistP384CertificateType");

            // the ML-DSA certificate type is not supported on a platform without ML-DSA.
            if (SecurityPolicies.Default.GetInfo(SecurityPolicies.ML_DSA_ML_KEM_AesGcm) != null)
            {
                yield return new TestCaseData(
                    true,
                    ObjectTypeIds.PqcMlDsaApplicationCertificateType,
                    new[]
                    {
                        SecurityPolicies.None,
                        SecurityPolicies.ML_DSA_ML_KEM_AesGcm,
                        SecurityPolicies.ML_DSA_ML_KEM_ChaChaPoly
                    }).SetName("SecurityConfigurationBuildsExpectedSupportedPolicySetForMLDsa65CertificateType");
            }

            yield return new TestCaseData(
                true,
                ObjectTypeIds.EccBrainpoolP256r1ApplicationCertificateType,
                new[]
                {
                    SecurityPolicies.None,
                    SecurityPolicies.ECC_brainpoolP256r1,
                    SecurityPolicies.ECC_brainpoolP256r1_AesGcm,
                    SecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_ChaChaPoly
                }).SetName("SecurityConfigurationBuildsExpectedSupportedPolicySetForEccBrainpoolP256r1CertificateType");

            yield return new TestCaseData(
                true,
                ObjectTypeIds.EccBrainpoolP384r1ApplicationCertificateType,
                new[]
                {
                    SecurityPolicies.None,
                    SecurityPolicies.ECC_brainpoolP256r1,
                    SecurityPolicies.ECC_brainpoolP256r1_AesGcm,
                    SecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly,
                    SecurityPolicies.ECC_brainpoolP384r1,
                    SecurityPolicies.ECC_brainpoolP384r1_AesGcm,
                    SecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_ChaChaPoly,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_ChaChaPoly
                }).SetName("SecurityConfigurationBuildsExpectedSupportedPolicySetForEccBrainpoolP384r1CertificateType");
        }

        private static string[] SupportedOnly(string[] policyUris)
        {
            var supportedPolicyUris = new List<string>();
            foreach (string policyUri in policyUris)
            {
                if (policyUri == SecurityPolicies.None || SecurityPolicies.Default.GetDisplayName(policyUri) != null)
                {
                    supportedPolicyUris.Add(policyUri);
                }
            }

            return [.. supportedPolicyUris];
        }

        private static CertificateIdentifier CreateCertificateIdentifier(NodeId certificateType)
        {
            return new CertificateIdentifier
            {
                CertificateType = certificateType
            };
        }
    }
}
