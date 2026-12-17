// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Formats.Asn1;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Security.Certificates.Tests
{
    /// <summary>
    /// Tests for the CRL class.
    /// </summary>
    [TestFixture]
    [Category("CRL")]
    [Parallelizable]
    [TestFixtureSource(nameof(FixtureArgs))]
    [SetCulture("en-us")]
    public class CRLTests
    {
        [DatapointSource]
        public static readonly CRLAsset[] CRLTestCases =
        [
            .. AssetCollection<CRLAsset>.CreateFromFiles(TestUtils.EnumerateTestAssets("*.crl"))
        ];

        [DatapointSource]
        public static readonly KeyHashPair[] KeyHashPairs = new KeyHashPairCollection
        {
            { 2048, HashAlgorithmName.SHA256 },
            { 3072, HashAlgorithmName.SHA384 },
            { 4096, HashAlgorithmName.SHA512 }
        }.ToArray();

        /// <summary>
        /// CertificateTypes to run the Test with
        /// </summary>
        public static readonly object[] FixtureArgs =
        [
            new object[]
            {
                nameof(ObjectTypeIds.RsaSha256ApplicationCertificateType),
                ObjectTypeIds.RsaSha256ApplicationCertificateType
            },
            new object[]
            {
                nameof(ObjectTypeIds.EccNistP256ApplicationCertificateType),
                ObjectTypeIds.EccNistP256ApplicationCertificateType
            },
            new object[]
            {
                nameof(ObjectTypeIds.EccNistP384ApplicationCertificateType),
                ObjectTypeIds.EccNistP384ApplicationCertificateType
            },
            new object[]
            {
                nameof(ObjectTypeIds.EccBrainpoolP256r1ApplicationCertificateType),
                ObjectTypeIds.EccBrainpoolP256r1ApplicationCertificateType
            },
            new object[]
            {
                nameof(ObjectTypeIds.EccBrainpoolP384r1ApplicationCertificateType),
                ObjectTypeIds.EccBrainpoolP384r1ApplicationCertificateType
            }
        ];

        public CRLTests(string certificateTypeString, NodeId certificateType)
        {
            if (!Utils.IsSupportedCertificateType(certificateType))
            {
                Assert.Ignore(
                    $"Certificate type {certificateTypeString} is not supported on this platform.");
            }

            m_certificateType = certificateType;
        }

        /// <summary>
        /// Set up a an issuer cert to run the tests with
        /// </summary>
        [OneTimeSetUp]
        protected void OneTimeSetUp()
        {
            ECCurve? curve = CryptoUtils.GetCurveFromCertificateTypeId(m_certificateType);

            if (curve != null)
            {
                m_issuerCert = CertificateBuilder
                    .Create("CN=Root CA, O=OPC Foundation")
                    .SetCAConstraint()
                    .SetECCurve(curve.Value)
                    .CreateForECDsa();
            }
            // RSA Certificate
            else
            {
                m_issuerCert = CertificateBuilder
                    .Create("CN=Root CA, O=OPC Foundation")
                    .SetCAConstraint()
                    .CreateForRSA();
            }
        }

        /// <summary>
        /// Clean up the Test PKI folder
        /// </summary>
        [OneTimeTearDown]
        protected void OneTimeTearDown()
        {
            m_issuerCert?.Dispose();
        }

        /// <summary>
        /// Verify self signed app certs.
        /// </summary>
        [Theory]
        public void DecodeCRLs(CRLAsset crlAsset)
        {
            var x509Crl = new X509CRL(crlAsset.Crl);
            Assert.That(x509Crl, Is.Not.Null);
            TestContext.Out.WriteLine($"CRLAsset:   {x509Crl.Issuer}");
            string crlInfo = WriteCRL(x509Crl);
            TestContext.Out.WriteLine(crlInfo);
        }

        /// <summary>
        /// Validate a CRL Builder and decoder pass.
        /// </summary>
        [Test]
        public void CrlInternalBuilderTest()
        {
            var dname = new X500DistinguishedName("CN=Test, O=OPC Foundation");
            HashAlgorithmName hash = HashAlgorithmName.SHA256;
            CrlBuilder crlBuilder = CrlBuilder
                .Create(dname, hash)
                .SetNextUpdate(DateTime.Today.AddDays(30).ToUniversalTime());
            byte[] serial = [4, 5, 6, 7];
            var revokedarray = new RevokedCertificate(serial);
            crlBuilder.RevokedCertificates.Add(revokedarray);
            const string serstring = "45678910";
            var revokedstring = new RevokedCertificate(serstring);
            crlBuilder.RevokedCertificates.Add(revokedstring);
            crlBuilder.CrlExtensions.Add(X509Extensions.BuildCRLNumber(123));
            byte[] crlEncoded = EncodeTbs(crlBuilder);
            ValidateCRL(serial, serstring, hash, crlBuilder, crlEncoded);
        }

        /// <summary>
        /// Verify the inner and outer CRL signature algorithms are identical.
        /// </summary>
        [Test]
        public void SignedCrlUsesIdenticalSignatureAlgorithmIdentifiers()
        {
            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .SetThisUpdate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .SetNextUpdate(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

            IX509CRL crl = X509PfxUtils.IsECDsaSignature(m_issuerCert)
                ? crlBuilder.CreateForECDsa(m_issuerCert)
                : crlBuilder.CreateForRSA(m_issuerCert);

            AssertSignatureAlgorithmIdentifiersMatch(crl.RawData);
        }

        /// <summary>
        /// Verify <see cref="CrlBuilder.CreateSignature"/> embeds the exact signature
        /// AlgorithmIdentifier produced by the generator into the TBSCertList, independent
        /// of the issuer certificate key type.
        /// </summary>
        [Test]
        public void CreateSignatureEmbedsGeneratorSignatureAlgorithmIdentifier()
        {
            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .SetThisUpdate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .SetNextUpdate(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

            using RSA rsa = RSA.Create(2048);
            var generator = X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1);
            byte[] expectedAlgorithm = generator.GetSignatureAlgorithmIdentifier(
                HashAlgorithmName.SHA256);

            IX509CRL crl = crlBuilder.CreateSignature(generator);

            AssertSignatureAlgorithmIdentifiersMatch(crl.RawData);
            Assert.That(ReadTbsSignatureAlgorithm(crl.RawData), Is.EqualTo(expectedAlgorithm));
        }

        /// <summary>
        /// Validate the full CRL encoder and decoder pass.
        /// </summary>
        [Theory]
        public void CrlBuilderTest(bool empty, bool noExtensions, KeyHashPair keyHashPair)
        {
            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, keyHashPair.HashAlgorithmName)
                .SetThisUpdate(DateTime.UtcNow.Date)
                .SetNextUpdate(DateTime.UtcNow.Date.AddDays(30));

            byte[] serial = [4, 5, 6, 7];
            const string serstring = "123456789101";
            if (!empty)
            {
                // little endian byte array as serial number?
                var revokedarray = new RevokedCertificate(serial)
                {
                    RevocationDate = DateTime.UtcNow.AddDays(30)
                };
                crlBuilder.RevokedCertificates.Add(revokedarray);
                var revokedstring = new RevokedCertificate(serstring);
                crlBuilder.RevokedCertificates.Add(revokedstring);
            }

            if (!noExtensions)
            {
                crlBuilder.CrlExtensions.Add(X509Extensions.BuildCRLNumber(1111));
                crlBuilder.CrlExtensions.Add(m_issuerCert.BuildAuthorityKeyIdentifier());
            }
            IX509CRL i509Crl;
            if (X509PfxUtils.IsECDsaSignature(m_issuerCert))
            {
                i509Crl = crlBuilder.CreateForECDsa(m_issuerCert);
            }
            else
            {
                i509Crl = crlBuilder.CreateForRSA(m_issuerCert);
            }
            var x509Crl = new X509CRL(i509Crl.RawData);
            Assert.That(x509Crl, Is.Not.Null);
            Assert.That(x509Crl.CrlExtensions, Is.Not.Null);
            Assert.That(x509Crl.RevokedCertificates, Is.Not.Null);
            Assert.That(x509Crl.IssuerName.RawData, Is.EqualTo(m_issuerCert.SubjectName.RawData));
            Assert.That(x509Crl.ThisUpdate, Is.EqualTo(crlBuilder.ThisUpdate));
            Assert.That(x509Crl.NextUpdate, Is.EqualTo(crlBuilder.NextUpdate));

            if (empty)
            {
                Assert.That(x509Crl.RevokedCertificates, Is.Empty);
            }
            else
            {
                Assert.That(x509Crl.RevokedCertificates, Has.Count.EqualTo(2));
                Assert.That(x509Crl.RevokedCertificates[0].UserCertificate, Is.EqualTo(serial));
                Assert.That(x509Crl.RevokedCertificates[1].SerialNumber, Is.EqualTo(serstring));
            }

            if (noExtensions)
            {
                Assert.That(x509Crl.CrlExtensions, Is.Empty);
            }
            else
            {
                Assert.That(x509Crl.CrlExtensions, Has.Count.EqualTo(2));
            }

            using var issuerPubKey = Certificate.FromRawData(
                m_issuerCert.RawData);
            Assert.That(x509Crl.VerifySignature(issuerPubKey, true), Is.True);
        }

        /// <summary>
        /// Validate the full CRL encoder and decoder pass.
        /// </summary>
        [Theory]
        public void CrlBuilderTestWithSignatureGenerator(KeyHashPair keyHashPair)
        {
            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, keyHashPair.HashAlgorithmName)
                .SetThisUpdate(DateTime.UtcNow.Date)
                .SetNextUpdate(DateTime.UtcNow.Date.AddDays(30));

            // little endian byte array as serial number?
            byte[] serial = [4, 5, 6, 7];
            var revokedarray = new RevokedCertificate(serial);
            crlBuilder.RevokedCertificates.Add(revokedarray);

            const string serstring = "709876543210";
            var revokedstring = new RevokedCertificate(serstring);
            crlBuilder.RevokedCertificates.Add(revokedstring);

            crlBuilder.CrlExtensions.Add(X509Extensions.BuildCRLNumber(1111));
            crlBuilder.CrlExtensions.Add(m_issuerCert.BuildAuthorityKeyIdentifier());

            IX509CRL ix509Crl;
            if (X509PfxUtils.IsECDsaSignature(m_issuerCert))
            {
                using ECDsa ecdsa = m_issuerCert.GetECDsaPrivateKey()!;
                var generator = X509SignatureGenerator.CreateForECDsa(ecdsa!);
                ix509Crl = crlBuilder.CreateSignature(generator);
            }
            else
            {
                using RSA rsa = m_issuerCert.GetRSAPrivateKey()!;
                var generator = X509SignatureGenerator.CreateForRSA(rsa!, RSASignaturePadding.Pkcs1);
                ix509Crl = crlBuilder.CreateSignature(generator);
            }
            var x509Crl = new X509CRL(ix509Crl);
            Assert.That(x509Crl, Is.Not.Null);
            Assert.That(x509Crl.CrlExtensions, Is.Not.Null);
            Assert.That(x509Crl.RevokedCertificates, Is.Not.Null);
            Assert.That(x509Crl.IssuerName.RawData, Is.EqualTo(m_issuerCert.SubjectName.RawData));
            Assert.That(x509Crl.ThisUpdate, Is.EqualTo(crlBuilder.ThisUpdate));
            Assert.That(x509Crl.NextUpdate, Is.EqualTo(crlBuilder.NextUpdate));
            Assert.That(x509Crl.RevokedCertificates, Has.Count.EqualTo(2));
            Assert.That(x509Crl.RevokedCertificates[0].UserCertificate, Is.EqualTo(serial));
            Assert.That(x509Crl.RevokedCertificates[1].SerialNumber, Is.EqualTo(serstring));
            Assert.That(x509Crl.CrlExtensions, Has.Count.EqualTo(2));
            using var issuerPubKey = Certificate.FromRawData(
                m_issuerCert.RawData);
            Assert.That(x509Crl.VerifySignature(issuerPubKey, true), Is.True);
        }

        /// <summary>
        /// Validate a CRL Builder and decoder pass on using utc and generalized times.
        /// </summary>
        [Test]
        public void CrlUtcAndGeneralizedTimeTest()
        {
            // Generate a CRL with dates over 2050
            var dname = new X500DistinguishedName("CN=Test, O=OPC Foundation");
            HashAlgorithmName hash = HashAlgorithmName.SHA256;
            var baseYear = new DateTime(2055, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            CrlBuilder crlBuilder = CrlBuilder
                .Create(dname, hash)
                .SetThisUpdate(baseYear)
                .SetNextUpdate(baseYear.AddDays(100));
            byte[] serial = [4, 5, 6, 7];
            var revokedarray = new RevokedCertificate(serial)
            {
                RevocationDate = baseYear.AddDays(1)
            };
            crlBuilder.RevokedCertificates.Add(revokedarray);
            const string serstring = "45678910";
            var revokedstring = new RevokedCertificate(serstring)
            {
                RevocationDate = baseYear.AddDays(1)
            };
            crlBuilder.RevokedCertificates.Add(revokedstring);
            crlBuilder.CrlExtensions.Add(X509Extensions.BuildCRLNumber(123));
            byte[] crlEncoded = EncodeTbs(crlBuilder);
            Assert.That(crlEncoded, Is.Not.Null);
            ValidateCRL(serial, serstring, hash, crlBuilder, crlEncoded);

            // Generate a CRL with dates up-to 2050
            baseYear = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            crlBuilder = CrlBuilder.Create(dname, hash).SetThisUpdate(baseYear)
                .SetNextUpdate(baseYear.AddDays(100));
            revokedarray = new RevokedCertificate(serial);
            crlBuilder.RevokedCertificates.Add(revokedarray);
            revokedstring = new RevokedCertificate(serstring)
            {
                RevocationDate = baseYear.AddDays(20)
            };
            crlBuilder.RevokedCertificates.Add(revokedstring);
            crlBuilder.CrlExtensions.Add(X509Extensions.BuildCRLNumber(123));
            crlEncoded = EncodeTbs(crlBuilder);
            Assert.That(crlEncoded, Is.Not.Null);
            ValidateCRL(serial, serstring, hash, crlBuilder, crlEncoded);
        }

        [Test]
        public void IsRevokedChecksIssuerDistinguishedName()
        {
            byte[] sharedSerial = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
            using Certificate otherCa = CertificateBuilder
                .Create("CN=Other Root CA, O=OPC Foundation")
                .SetCAConstraint()
                .CreateForRSA();

            using Certificate issuedByCrlCa = CreateLeafWithSerial(m_issuerCert, sharedSerial);
            using Certificate notRevokedByCrlCa = CreateLeafWithSerial(m_issuerCert, [0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x18]);
            using Certificate issuedByOtherCa = CreateLeafWithSerial(otherCa, sharedSerial);

            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .SetThisUpdate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .SetNextUpdate(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))
                .AddRevokedCertificate(issuedByCrlCa);

            IX509CRL builtCrl = X509PfxUtils.IsECDsaSignature(m_issuerCert)
                ? crlBuilder.CreateForECDsa(m_issuerCert)
                : crlBuilder.CreateForRSA(m_issuerCert);
            var decodedCrl = new X509CRL(builtCrl.RawData);

            Assert.Multiple(() =>
            {
                Assert.That(decodedCrl.IsRevoked(issuedByCrlCa), Is.True);
                Assert.That(decodedCrl.IsRevoked(notRevokedByCrlCa), Is.False);
                Assert.That(
                    () => decodedCrl.IsRevoked(issuedByOtherCa),
                    Throws.TypeOf<CryptographicException>());
            });
        }

        [Test]
        public void CrlBuilderEncodesHighBitSerialNumberAsPositiveInteger()
        {
            const string highBitSerialHex = "8102030405060708";
            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .SetThisUpdate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .SetNextUpdate(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))
                .AddRevokedSerialNumbers([highBitSerialHex]);

            IX509CRL builtCrl = X509PfxUtils.IsECDsaSignature(m_issuerCert)
                ? crlBuilder.CreateForECDsa(m_issuerCert)
                : crlBuilder.CreateForRSA(m_issuerCert);

            // Verify DER ASN.1 INTEGER is strictly positive per RFC 5280 §4.1.2.2.
            var crlReader = new AsnReader(builtCrl.RawData, AsnEncodingRules.DER);
            AsnReader crlSeq = crlReader.ReadSequence();
            AsnReader tbsSeq = crlSeq.ReadSequence();
            _ = tbsSeq.ReadInteger(); // version
            _ = tbsSeq.ReadEncodedValue(); // signature algorithm
            _ = tbsSeq.ReadEncodedValue(); // issuer
            _ = tbsSeq.ReadEncodedValue(); // thisUpdate
            _ = tbsSeq.ReadEncodedValue(); // nextUpdate
            AsnReader revokedSeq = tbsSeq.ReadSequence();
            AsnReader entrySeq = revokedSeq.ReadSequence();
            BigInteger encodedSerial = entrySeq.ReadInteger();
            Assert.That(encodedSerial, Is.EqualTo(new BigInteger(0x8102030405060708UL)));

            // Verify X509CRL.IsRevoked matches a real certificate carrying the same high-bit serial.
            using RSA leafKey = RSA.Create(2048);
            var req = new CertificateRequest(
                "CN=HighBitSerialLeaf",
                leafKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            byte[] bigEndianSerial = [0x81, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
            using X509Certificate2 leafX509 = X509PfxUtils.IsECDsaSignature(m_issuerCert)
                ? CreateSignedLeafWithEcdsaIssuer(req, m_issuerCert, bigEndianSerial)
                : req.Create(
                    m_issuerCert.X509,
                    DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(30),
                    bigEndianSerial);
            using Certificate leafCert = Certificate.FromRawData(leafX509.RawData);

            var copiedCrl = new X509CRL(builtCrl);
            var decodedCrl = new X509CRL(builtCrl.RawData);
            Assert.Multiple(() =>
            {
                Assert.That(copiedCrl.IsRevoked(leafCert), Is.True);
                Assert.That(decodedCrl.IsRevoked(leafCert), Is.True);
            });

            // Already sign-padded unsigned serial input must not be double-padded.
            CrlBuilder paddedBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .AddRevokedSerialNumbers(["00" + highBitSerialHex]);
            Assert.That(
                paddedBuilder.RevokedCertificates[0].UserCertificate,
                Is.EqualTo(new byte[] { 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x81, 0x00 }));
        }

        [Test]
        public void CrlBuilderNormalizesLeadingZeroUnsignedSerialNumbers()
        {
            const string lowBitOverPaddedHex = "00123456789ABCDE";
            const string highBitOverPaddedHex = "00008102030405060708";
            const string zeroOverPaddedHex = "0000";

            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .SetThisUpdate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .SetNextUpdate(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))
                .AddRevokedSerialNumbers([lowBitOverPaddedHex, highBitOverPaddedHex, zeroOverPaddedHex]);

            IX509CRL builtCrl = X509PfxUtils.IsECDsaSignature(m_issuerCert)
                ? crlBuilder.CreateForECDsa(m_issuerCert)
                : crlBuilder.CreateForRSA(m_issuerCert);

            using Certificate lowBitCert = CreateSignedLeafWithBigEndianSerial(
                "CN=LowBitLeadingZeroLeaf",
                [0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE]);
            using Certificate highBitCert = CreateSignedLeafWithBigEndianSerial(
                "CN=HighBitLeadingZeroLeaf",
                [0x81, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08]);

            var copiedCrl = new X509CRL(builtCrl);
            var decodedCrl = new X509CRL(builtCrl.RawData);

            Assert.Multiple(() =>
            {
                Assert.That(
                    copiedCrl.RevokedCertificates[0].UserCertificate,
                    Is.EqualTo(decodedCrl.RevokedCertificates[0].UserCertificate));
                Assert.That(
                    copiedCrl.RevokedCertificates[1].UserCertificate,
                    Is.EqualTo(decodedCrl.RevokedCertificates[1].UserCertificate));
                Assert.That(
                    copiedCrl.RevokedCertificates[2].UserCertificate,
                    Is.EqualTo(new byte[] { 0x00 }));
                Assert.That(
                    copiedCrl.RevokedCertificates[2].UserCertificate,
                    Is.EqualTo(decodedCrl.RevokedCertificates[2].UserCertificate));
                Assert.That(copiedCrl.IsRevoked(lowBitCert), Is.True);
                Assert.That(decodedCrl.IsRevoked(lowBitCert), Is.True);
                Assert.That(copiedCrl.IsRevoked(highBitCert), Is.True);
                Assert.That(decodedCrl.IsRevoked(highBitCert), Is.True);
            });
        }

        [Test]
        public void CrlBuilderNormalizesLowercaseUnsignedSerialNumbers()
        {
            const string paddedLowercaseHighBitHex = "00ab12";
            const string unpaddedLowercaseHighBitHex = "cd34";
            const string paddedLowercaseLowBitHex = "0012ef";

            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .SetThisUpdate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .SetNextUpdate(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))
                .AddRevokedSerialNumbers([
                    paddedLowercaseHighBitHex,
                    unpaddedLowercaseHighBitHex,
                    paddedLowercaseLowBitHex
                ]);

            IX509CRL builtCrl = X509PfxUtils.IsECDsaSignature(m_issuerCert)
                ? crlBuilder.CreateForECDsa(m_issuerCert)
                : crlBuilder.CreateForRSA(m_issuerCert);

            using Certificate ab12Cert = CreateSignedLeafWithBigEndianSerial(
                "CN=LowercaseAb12Leaf",
                [0xAB, 0x12]);
            using Certificate cd34Cert = CreateSignedLeafWithBigEndianSerial(
                "CN=LowercaseCd34Leaf",
                [0xCD, 0x34]);
            using Certificate lowBitCert = CreateSignedLeafWithBigEndianSerial(
                "CN=Lowercase12EfLeaf",
                [0x12, 0xEF]);
            using Certificate unrelated12Cert = CreateSignedLeafWithBigEndianSerial(
                "CN=Unrelated12Leaf",
                [0x12]);

            var copiedCrl = new X509CRL(builtCrl);
            var decodedCrl = new X509CRL(builtCrl.RawData);

            Assert.Multiple(() =>
            {
                Assert.That(
                    copiedCrl.RevokedCertificates[0].UserCertificate,
                    Is.EqualTo(new byte[] { 0x12, 0xAB, 0x00 }));
                Assert.That(
                    copiedCrl.RevokedCertificates[0].UserCertificate,
                    Is.EqualTo(decodedCrl.RevokedCertificates[0].UserCertificate));
                Assert.That(
                    copiedCrl.RevokedCertificates[1].UserCertificate,
                    Is.EqualTo(new byte[] { 0x34, 0xCD, 0x00 }));
                Assert.That(
                    copiedCrl.RevokedCertificates[1].UserCertificate,
                    Is.EqualTo(decodedCrl.RevokedCertificates[1].UserCertificate));
                Assert.That(
                    copiedCrl.RevokedCertificates[2].UserCertificate,
                    Is.EqualTo(new byte[] { 0xEF, 0x12 }));
                Assert.That(
                    copiedCrl.RevokedCertificates[2].UserCertificate,
                    Is.EqualTo(decodedCrl.RevokedCertificates[2].UserCertificate));
                Assert.That(copiedCrl.IsRevoked(ab12Cert), Is.True);
                Assert.That(decodedCrl.IsRevoked(ab12Cert), Is.True);
                Assert.That(copiedCrl.IsRevoked(cd34Cert), Is.True);
                Assert.That(decodedCrl.IsRevoked(cd34Cert), Is.True);
                Assert.That(copiedCrl.IsRevoked(lowBitCert), Is.True);
                Assert.That(decodedCrl.IsRevoked(lowBitCert), Is.True);
                Assert.That(copiedCrl.IsRevoked(unrelated12Cert), Is.False);
                Assert.That(decodedCrl.IsRevoked(unrelated12Cert), Is.False);
            });
        }

        [TestCase("00 12 34")]
        [TestCase("00-12-34")]
        [TestCase("00GG34")]
        [TestCase("0x1234")]
        [TestCase(" 0012 ")]
        [TestCase("")]
        [TestCase("1")]
        [TestCase("001")]
        [TestCase("00ab1")]
        [TestCase("\u0660\u0661")]
        public void CrlBuilderRejectsMalformedUnsignedSerialNumbers(string malformedSerial)
        {
            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .SetThisUpdate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .SetNextUpdate(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

            Assert.That(
                () => crlBuilder.AddRevokedSerialNumbers([malformedSerial]),
                Throws.TypeOf<FormatException>());
            Assert.That(crlBuilder.RevokedCertificates, Is.Empty);
        }

        [Test]
        public void CrlBuilderRejectsNullOrMalformedEntryWithoutPartialMutation()
        {
            CrlBuilder crlBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .SetThisUpdate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .SetNextUpdate(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

            Assert.Multiple(() =>
            {
                Assert.That(
                    () => crlBuilder.AddRevokedSerialNumbers([null!]),
                    Throws.InstanceOf<ArgumentException>());
                Assert.That(
                    () => crlBuilder.AddRevokedSerialNumbers(["0102", "00 12 34"]),
                    Throws.TypeOf<FormatException>());
                Assert.That(crlBuilder.RevokedCertificates, Is.Empty);
            });
        }

        private Certificate CreateSignedLeafWithBigEndianSerial(string subjectName, byte[] bigEndianSerial)
        {
            using RSA leafKey = RSA.Create(2048);
            var req = new CertificateRequest(
                subjectName,
                leafKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            using X509Certificate2 leafX509 = X509PfxUtils.IsECDsaSignature(m_issuerCert)
                ? CreateSignedLeafWithEcdsaIssuer(req, m_issuerCert, bigEndianSerial)
                : req.Create(
                    m_issuerCert.X509,
                    DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(30),
                    bigEndianSerial);
            return Certificate.FromRawData(leafX509.RawData);
        }

        [Test]
        public void CrlBuilderPreservesDecodedNegativeSerialWhenReSigning()
        {
            // Legacy CRL carrying a negative DER ASN.1 INTEGER serial (0x81 0x02 = -32510).
            byte[] negativeSerialLittleEndian = [0x02, 0x81];
            var expectedNegativeValue = new BigInteger(negativeSerialLittleEndian);
            Assert.That(expectedNegativeValue, Is.LessThan(BigInteger.Zero));

            CrlBuilder initialBuilder = CrlBuilder
                .Create(m_issuerCert.SubjectName, HashAlgorithmName.SHA256)
                .SetThisUpdate(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .SetNextUpdate(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))
                .AddRevokedCertificate(new RevokedCertificate(negativeSerialLittleEndian));

            IX509CRL initialCrl = X509PfxUtils.IsECDsaSignature(m_issuerCert)
                ? initialBuilder.CreateForECDsa(m_issuerCert)
                : initialBuilder.CreateForRSA(m_issuerCert);
            var decodedInitial = new X509CRL(initialCrl.RawData);
            Assert.That(
                decodedInitial.RevokedCertificates[0].UserCertificate,
                Is.EqualTo(negativeSerialLittleEndian));

            // Re-signing the decoded CRL must preserve the signed serial rather than rewriting it to positive.
            CrlBuilder resignedBuilder = CrlBuilder.Create(decodedInitial);
            IX509CRL resignedCrl = X509PfxUtils.IsECDsaSignature(m_issuerCert)
                ? resignedBuilder.CreateForECDsa(m_issuerCert)
                : resignedBuilder.CreateForRSA(m_issuerCert);

            var crlReader = new AsnReader(resignedCrl.RawData, AsnEncodingRules.DER);
            AsnReader crlSeq = crlReader.ReadSequence();
            AsnReader tbsSeq = crlSeq.ReadSequence();
            _ = tbsSeq.ReadInteger(); // version
            _ = tbsSeq.ReadEncodedValue(); // signature algorithm
            _ = tbsSeq.ReadEncodedValue(); // issuer
            _ = tbsSeq.ReadEncodedValue(); // thisUpdate
            _ = tbsSeq.ReadEncodedValue(); // nextUpdate
            AsnReader revokedSeq = tbsSeq.ReadSequence();
            AsnReader entrySeq = revokedSeq.ReadSequence();
            BigInteger reencodedSerial = entrySeq.ReadInteger();

            var decodedResigned = new X509CRL(resignedCrl.RawData);
            Assert.Multiple(() =>
            {
                Assert.That(reencodedSerial, Is.EqualTo(expectedNegativeValue));
                Assert.That(
                    decodedResigned.RevokedCertificates[0].UserCertificate,
                    Is.EqualTo(negativeSerialLittleEndian));
            });
        }

        private static X509Certificate2 CreateSignedLeafWithEcdsaIssuer(
            CertificateRequest req,
            Certificate issuer,
            byte[] bigEndianSerial)
        {
            using ECDsa issuerKey = issuer.X509.GetECDsaPrivateKey()!;
            X509SignatureGenerator generator = X509SignatureGenerator.CreateForECDsa(issuerKey);
            return req.Create(
                issuer.SubjectName,
                generator,
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(30),
                bigEndianSerial);
        }

        private Certificate CreateLeafWithSerial(Certificate issuer, byte[] serialNumber)
        {
            ICertificateBuilderIssuer builder = CertificateBuilder
                .Create("CN=Leaf, O=OPC Foundation")
                .SetSerialNumber(serialNumber)
                .SetIssuer(issuer);
            if (X509PfxUtils.IsECDsaSignature(issuer))
            {
                ECCurve? curve = CryptoUtils.GetCurveFromCertificateTypeId(m_certificateType);
                return builder.SetECCurve(curve!.Value).CreateForECDsa();
            }
            return builder.CreateForRSA();
        }

        private static string WriteCRL(X509CRL x509Crl)
        {
            var stringBuilder = new StringBuilder();
            stringBuilder.Append("Issuer:     ").AppendLine(x509Crl.Issuer)
                .Append("ThisUpdate: ").Append(x509Crl.ThisUpdate).AppendLine()
                .Append("NextUpdate: ").Append(x509Crl.NextUpdate).AppendLine()
                .AppendLine("RevokedCertificates:");
            foreach (RevokedCertificate revokedCert in x509Crl.RevokedCertificates)
            {
                stringBuilder
                    .AppendFormat(
                        CultureInfo.InvariantCulture,
                        "{0:20}, ",
                        revokedCert.SerialNumber)
                    .Append(revokedCert.RevocationDate)
                    .Append(", ");
                foreach (X509Extension entryExt in revokedCert.CrlEntryExtensions)
                {
                    stringBuilder.Append(entryExt.Format(false)).Append(' ');
                }
                stringBuilder.AppendLine(string.Empty);
            }
            stringBuilder.AppendLine("Extensions:");
            foreach (X509Extension extension in x509Crl.CrlExtensions)
            {
                stringBuilder.AppendLine(extension.Format(false));
            }
            return stringBuilder.ToString();
        }

        private static void ValidateCRL(
            byte[] serial,
            string serstring,
            HashAlgorithmName hash,
            CrlBuilder crlBuilder,
            byte[] crlEncoded)
        {
            Assert.That(crlEncoded, Is.Not.Null);
            var x509Crl = new X509CRL();
            x509Crl.DecodeCrl(crlEncoded);
            Assert.That(x509Crl, Is.Not.Null);
            Assert.That(x509Crl.CrlExtensions, Is.Not.Null);
            Assert.That(x509Crl.RevokedCertificates, Is.Not.Null);
            Assert.That(x509Crl.IssuerName.RawData, Is.EqualTo(crlBuilder.IssuerName.RawData));
            Assert.That(
                crlBuilder.ThisUpdate,
                Is.EqualTo(x509Crl.ThisUpdate).Within(TimeSpan.FromSeconds(1)));
            Assert.That(
                crlBuilder.NextUpdate,
                Is.EqualTo(x509Crl.NextUpdate).Within(TimeSpan.FromSeconds(1)));
            Assert.That(x509Crl.RevokedCertificates, Has.Count.EqualTo(2));
            Assert.That(x509Crl.RevokedCertificates[0].UserCertificate, Is.EqualTo(serial));
            Assert.That(x509Crl.RevokedCertificates[1].SerialNumber, Is.EqualTo(serstring));
            Assert.That(x509Crl.CrlExtensions, Has.Count.EqualTo(1));
            Assert.That(x509Crl.HashAlgorithmName, Is.EqualTo(hash));
        }

        private static void AssertSignatureAlgorithmIdentifiersMatch(byte[] rawData)
        {
            var crlReader = new AsnReader(rawData, AsnEncodingRules.DER);
            AsnReader crl = crlReader.ReadSequence();
            crlReader.ThrowIfNotEmpty();
            ReadOnlyMemory<byte> tbs = crl.ReadEncodedValue();
            byte[] outerAlgorithm = crl.ReadEncodedValue().ToArray();
            _ = crl.ReadBitString(out int unusedBitCount);
            crl.ThrowIfNotEmpty();

            var tbsReader = new AsnReader(tbs, AsnEncodingRules.DER);
            AsnReader tbsCrl = tbsReader.ReadSequence();
            tbsReader.ThrowIfNotEmpty();
            _ = tbsCrl.ReadInteger();
            byte[] innerAlgorithm = tbsCrl.ReadEncodedValue().ToArray();

            Assert.That(unusedBitCount, Is.Zero);
            Assert.That(innerAlgorithm, Is.EqualTo(outerAlgorithm));
        }

        private static byte[] ReadTbsSignatureAlgorithm(byte[] rawData)
        {
            var crlReader = new AsnReader(rawData, AsnEncodingRules.DER);
            AsnReader crl = crlReader.ReadSequence();
            ReadOnlyMemory<byte> tbs = crl.ReadEncodedValue();

            var tbsReader = new AsnReader(tbs, AsnEncodingRules.DER);
            AsnReader tbsCrl = tbsReader.ReadSequence();
            _ = tbsCrl.ReadInteger();
            return tbsCrl.ReadEncodedValue().ToArray();
        }

        private static byte[] EncodeTbs(CrlBuilder crlBuilder)
        {
            using RSA rsa = RSA.Create();
            var generator = X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1);
            byte[] signatureAlgorithm = generator.GetSignatureAlgorithmIdentifier(
                crlBuilder.HashAlgorithmName);
            return crlBuilder.Encode(signatureAlgorithm);
        }

        private Certificate m_issuerCert = null!;
        private readonly NodeId m_certificateType;
    }
}
