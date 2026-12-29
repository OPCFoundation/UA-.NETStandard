// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Core.TestFramework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// Every SecurityPolicy names one asymmetric signature algorithm for the
    /// whole certificate chain: an issuer has to have a key of the same
    /// algorithm as the certificate it issued, or the larger curve of the same
    /// family. The certificate manager rejects a chain that mixes algorithms
    /// although every signature in it verifies and its root is trusted.
    /// </summary>
    [TestFixture]
    [Category("Certificate")]
    [Category("CertificateValidator")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class IssuerKeyAlgorithmTests
    {
        private const string ApplicationUri = "urn:localhost:opcfoundation.org:IssuerKeyClient";
        private static readonly ICertificateFactory s_factory = DefaultCertificateFactory.Instance;
        private static readonly ICertificateIssuer s_issuer = DefaultCertificateIssuer.Instance;

        public enum Key
        {
            Rsa,
            NistP256,
            NistP384,
            BrainpoolP256r1
        }

        [TestCase(Key.Rsa, Key.Rsa, true)]
        [TestCase(Key.NistP256, Key.NistP256, true)]
        [TestCase(Key.NistP256, Key.NistP384, true)]
        [TestCase(Key.NistP384, Key.NistP384, true)]
        [TestCase(Key.NistP384, Key.NistP256, false)]
        [TestCase(Key.NistP256, Key.BrainpoolP256r1, false)]
        [TestCase(Key.NistP256, Key.Rsa, false)]
        [TestCase(Key.Rsa, Key.NistP384, false)]
        public async Task IssuerHasToHaveAKeyOfTheAlgorithmOfTheCertificateAsync(
            Key leafKey,
            Key issuerKey,
            bool expected)
        {
            using Certificate? ca = Create("CN=Issuer Key Root CA, O=OPC Foundation", issuerKey, null);
            if (ca == null)
            {
                Assert.Ignore("The curve is not supported on this platform.");
                return;
            }

            using Certificate? leaf = Create("CN=Issuer Key Client, O=OPC Foundation", leafKey, ca);
            if (leaf == null)
            {
                Assert.Ignore("The curve is not supported on this platform.");
                return;
            }

            Assert.That(CryptoUtils.IsIssuerKeyAllowed(leaf, ca), Is.EqualTo(expected));

            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            using TemporaryCertificateManager manager = TemporaryCertificateManager.Create(telemetry);
            using (Certificate publicOnly = Certificate.FromRawData(ca.RawData))
            {
                await manager.TrustedStore.AddAsync(publicOnly).ConfigureAwait(false);
            }
            await manager.TrustedStore.AddCRLAsync(s_issuer.RevokeCertificates(ca, null!, null!))
                .ConfigureAwait(false);
            CertificateManager validator = await manager.UpdateAsync().ConfigureAwait(false);

            using Certificate presented = Certificate.FromRawData(leaf.RawData);
            CertificateValidationResult result = await validator.ValidateAsync(presented).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.EqualTo(expected), result.StatusCode.ToString());
            if (!expected)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificatePolicyCheckFailed));
            }
        }

        private static Certificate? Create(string subject, Key key, Certificate? issuer)
        {
            ICertificateBuilder builder = issuer == null
                ? s_factory.CreateCertificate(subject).SetCAConstraint(0)
                : s_factory.CreateApplicationCertificate(ApplicationUri, "IssuerKeyClient", subject, ["localhost"]);
            builder = builder.SetNotBefore(DateTime.UtcNow.AddDays(-1)).SetLifeTime(12);

            try
            {
                if (issuer == null)
                {
                    return key switch
                    {
                        Key.Rsa => builder.SetRSAKeySize(2048).CreateForRSA(),
                        Key.NistP256 => builder.SetECCurve(ECCurve.NamedCurves.nistP256).CreateForECDsa(),
                        Key.NistP384 => builder.SetECCurve(ECCurve.NamedCurves.nistP384).CreateForECDsa(),
                        _ => builder.SetECCurve(ECCurve.NamedCurves.brainpoolP256r1).CreateForECDsa()
                    };
                }

                // the certificate builder of the stack does not issue a certificate
                // with a key of another family than the one of the issuer; a CA
                // outside the stack does.
                if ((key == Key.Rsa) != (CryptoUtils.GetCertificateKeyAlgorithm(issuer) == CertificateKeyAlgorithm.RSA))
                {
                    return IssueWithPlatform(subject, key, issuer);
                }

                ICertificateBuilderIssuer issued = builder.SetIssuer(issuer);
                return key switch
                {
                    Key.Rsa => issued.SetRSAKeySize(2048).CreateForRSA(),
                    Key.NistP256 => issued.SetECCurve(ECCurve.NamedCurves.nistP256).CreateForECDsa(),
                    Key.NistP384 => issued.SetECCurve(ECCurve.NamedCurves.nistP384).CreateForECDsa(),
                    _ => issued.SetECCurve(ECCurve.NamedCurves.brainpoolP256r1).CreateForECDsa()
                };
            }
            catch (Exception e) when (e is PlatformNotSupportedException or NotSupportedException)
            {
                return null;
            }
        }
        private static Certificate IssueWithPlatform(string subject, Key key, Certificate issuer)
        {
            var name = new X500DistinguishedName(subject);
            if (key == Key.Rsa)
            {
                using var rsa = RSA.Create(2048);
                return IssueWithPlatform(
                    new CertificateRequest(name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                    issuer);
            }

            using var ecdsa = ECDsa.Create(
                key == Key.NistP384 ? ECCurve.NamedCurves.nistP384 : ECCurve.NamedCurves.nistP256);
            return IssueWithPlatform(new CertificateRequest(name, ecdsa, HashAlgorithmName.SHA256), issuer);
        }

        /// <summary>
        /// Issues an application certificate for the key of the request with
        /// the key of <paramref name="issuer"/>, whatever the two algorithms
        /// are, as a CA that is not this stack can.
        /// </summary>
        internal static Certificate IssueWithPlatform(CertificateRequest request, Certificate issuer)
        {
            using X509Certificate2 ca = issuer.AsX509Certificate2();
            using RSA? rsaKey = ca.GetRSAPrivateKey();
            using ECDsa? ecdsaKey = ca.GetECDsaPrivateKey();
            X509SignatureGenerator generator = rsaKey != null
                ? X509SignatureGenerator.CreateForRSA(rsaKey, RSASignaturePadding.Pkcs1)
                : X509SignatureGenerator.CreateForECDsa(ecdsaKey!);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature |
                X509KeyUsageFlags.NonRepudiation |
                X509KeyUsageFlags.KeyEncipherment |
                X509KeyUsageFlags.DataEncipherment,
                true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            request.CertificateExtensions.Add(
                System.Security.Cryptography.X509Certificates.X509AuthorityKeyIdentifierExtension
                    .CreateFromCertificate(ca, true, false));

            byte[] serialNumber = new byte[8];
            RandomNumberGenerator.Fill(serialNumber);
            serialNumber[0] &= 0x7F;

            using X509Certificate2 issued = request.Create(
                ca.SubjectName,
                generator,
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddMonths(6),
                serialNumber);
            return Certificate.FromRawData(issued.RawData);
        }
    }
}
