// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Opc.Ua.Security.Certificates
{
    /// <summary>
    /// Builds a CRL.
    /// </summary>
    public sealed class CrlBuilder : IX509CRL
    {
        /// <summary>
        /// Create a CRL builder initialized with a decoded CRL.
        /// </summary>
        /// <param name="crl">The decoded CRL</param>
        public static CrlBuilder Create(IX509CRL crl)
        {
            return new CrlBuilder(crl);
        }

        /// <summary>
        /// Initialize the CRL builder with Issuer.
        /// </summary>
        /// <param name="issuerSubjectName">Issuer name</param>
        public static CrlBuilder Create(X500DistinguishedName issuerSubjectName)
        {
            return new CrlBuilder(issuerSubjectName);
        }

        /// <summary>
        /// Initialize the CRL builder with Issuer and hash algorithm.
        /// </summary>
        /// <param name="issuerSubjectName">Issuer distinguished name</param>
        /// <param name="hashAlgorithmName">The signing algorithm to use.</param>
        public static CrlBuilder Create(
            X500DistinguishedName issuerSubjectName,
            HashAlgorithmName hashAlgorithmName)
        {
            return new CrlBuilder(issuerSubjectName, hashAlgorithmName);
        }

        /// <summary>
        /// Create a CRL builder initialized with a decoded CRL.
        /// </summary>
        /// <param name="crl">The decoded CRL</param>
        private CrlBuilder(IX509CRL crl)
        {
            IssuerName = crl.IssuerName;
            HashAlgorithmName = crl.HashAlgorithmName;
            ThisUpdate = crl.ThisUpdate;
            NextUpdate = crl.NextUpdate;
            RawData = crl.RawData;
            m_revokedCertificates = [.. crl.RevokedCertificates];
            CrlExtensions = [.. crl.CrlExtensions];
        }

        /// <summary>
        /// Initialize the CRL builder with Issuer.
        /// </summary>
        /// <param name="issuerSubjectName">Issuer name</param>
        private CrlBuilder(X500DistinguishedName issuerSubjectName)
            : this(issuerSubjectName, X509Defaults.HashAlgorithmName)
        {
        }

        /// <summary>
        /// Initialize the CRL builder with Issuer and hash algorithm.
        /// </summary>
        /// <param name="issuerSubjectName">Issuer distinguished name</param>
        /// <param name="hashAlgorithmName">The signing algorithm to use.</param>
        private CrlBuilder(
            X500DistinguishedName issuerSubjectName,
            HashAlgorithmName hashAlgorithmName)
            : this()
        {
            IssuerName = issuerSubjectName;
            HashAlgorithmName = hashAlgorithmName;
        }

        /// <summary>
        /// Default constructor.
        /// </summary>
        private CrlBuilder()
        {
            ThisUpdate = DateTime.UtcNow;
            NextUpdate = DateTime.MinValue;
            m_revokedCertificates = [];
            CrlExtensions = [];
            // Late-init: set by chained constructors or by CreateSignature for RawData.
            IssuerName = null!;
            RawData = null!;
        }

        /// <inheritdoc/>
        public X500DistinguishedName IssuerName { get; } = null!;

        /// <inheritdoc/>
        public string Issuer => IssuerName.Name;

        /// <inheritdoc/>
        public DateTime ThisUpdate { get; private set; }

        /// <inheritdoc/>
        public DateTime NextUpdate { get; private set; }

        /// <inheritdoc/>
        public HashAlgorithmName HashAlgorithmName { get; private set; }

        /// <inheritdoc/>
        public IList<RevokedCertificate> RevokedCertificates => m_revokedCertificates;

        /// <inheritdoc/>
        public X509ExtensionCollection CrlExtensions { get; }

        /// <inheritdoc/>
        public byte[] RawData { get; private set; } = null!;

        /// <summary>
        /// Set this update time.
        /// </summary>
        public CrlBuilder SetThisUpdate(DateTime thisUpdate)
        {
            ThisUpdate = thisUpdate;
            return this;
        }

        /// <summary>
        /// Set next update time (optional).
        /// </summary>
        public CrlBuilder SetNextUpdate(DateTime nextUpdate)
        {
            NextUpdate = nextUpdate;
            return this;
        }

        /// <summary>
        /// Set the hash algorithm.
        /// </summary>
        public CrlBuilder SetHashAlgorithm(HashAlgorithmName hashAlgorithmName)
        {
            HashAlgorithmName = hashAlgorithmName;
            return this;
        }

        /// <summary>
        /// Adds revoked certificates by unsigned serial number.
        /// </summary>
        /// <param name="serialNumbers">
        /// Unsigned serial numbers in big-endian order. Each string must be non-empty
        /// and contain an even number of ASCII hex digits in either case, without prefixes or separators.
        /// </param>
        /// <param name="crlReason">The revocation reason.</param>
        /// <remarks>
        /// The builder validates the entire array before adding any entries. It converts
        /// hex digits to uppercase and removes redundant leading zero bytes, keeping
        /// one byte for zero. If the high bit is set, it prefixes <c>00</c>.
        /// For example, <c>8102</c> becomes <c>008102</c>.
        /// To preserve a legacy negative serial number, pass the certificate to
        /// <see cref="AddRevokedCertificate(Certificate, CRLReason)"/>.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="serialNumbers"/> is <c>null</c>.</exception>
        /// <exception cref="ArgumentException"><paramref name="serialNumbers"/> contains a <c>null</c> entry.</exception>
        /// <exception cref="FormatException">A serial number is empty, has odd length, or contains non-hexadecimal characters.</exception>
        public CrlBuilder AddRevokedSerialNumbers(
            string[] serialNumbers,
            CRLReason crlReason = CRLReason.Unspecified)
        {
            if (serialNumbers == null)
            {
                throw new ArgumentNullException(nameof(serialNumbers));
            }

            var revokedCertificates = new List<RevokedCertificate>(serialNumbers.Length);
            foreach (string serialNumber in serialNumbers)
            {
                if (serialNumber == null)
                {
                    throw new ArgumentException(
                        "Serial numbers cannot contain null entries.",
                        nameof(serialNumbers));
                }

                revokedCertificates.Add(new RevokedCertificate(
                    NormalizeUnsignedSerialNumber(serialNumber),
                    crlReason));
            }

            m_revokedCertificates.AddRange(revokedCertificates);
            return this;
        }

        private static string NormalizeUnsignedSerialNumber(string serialNumber)
        {
            if (serialNumber.Length == 0 || (serialNumber.Length & 1) != 0)
            {
                throw new FormatException(
                    "Certificate serial number must be a non-empty hexadecimal string with even length.");
            }

            for (int i = 0; i < serialNumber.Length; i++)
            {
                char c = serialNumber[i];
                bool isHex = c is (>= '0' and <= '9') or (>= 'A' and <= 'F') or (>= 'a' and <= 'f');
                if (!isHex)
                {
                    throw new FormatException(
                        "Certificate serial number must contain only hexadecimal characters.");
                }
            }

            string normalized = serialNumber.ToUpperInvariant();
            int start = 0;
            int lastByteOffset = normalized.Length - 2;
            while (start < lastByteOffset &&
                normalized[start] == '0' &&
                normalized[start + 1] == '0')
            {
                start += 2;
            }

            if (normalized[start] >= '8')
            {
                if (start == 0)
                {
                    return "00" + normalized;
                }
                start -= 2;
            }

            return start == 0
                ? normalized
                : normalized.AsSpan(start).ToString();
        }

        /// <summary>
        /// Add a revoked certificate.
        /// </summary>
        /// <param name="certificate">The certificate to revoke.</param>
        /// <param name="crlReason">The revocation reason</param>
        /// <exception cref="ArgumentNullException"><paramref name="certificate"/> is <c>null</c>.</exception>
        public CrlBuilder AddRevokedCertificate(
            Certificate certificate,
            CRLReason crlReason = CRLReason.Unspecified)
        {
            if (certificate == null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            m_revokedCertificates.Add(new RevokedCertificate(certificate.SerialNumber, crlReason));
            return this;
        }

        /// <summary>
        /// Add a revoked certificate.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="revokedCertificate"/> is <c>null</c>.</exception>
        public CrlBuilder AddRevokedCertificate(RevokedCertificate revokedCertificate)
        {
            if (revokedCertificate == null)
            {
                throw new ArgumentNullException(nameof(revokedCertificate));
            }

            m_revokedCertificates.Add(revokedCertificate);
            return this;
        }

        /// <summary>
        /// Add a list of revoked certificate.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="revokedCertificates"/> is <c>null</c>.</exception>
        public CrlBuilder AddRevokedCertificates(IList<RevokedCertificate> revokedCertificates)
        {
            if (revokedCertificates == null)
            {
                throw new ArgumentNullException(nameof(revokedCertificates));
            }

            m_revokedCertificates.AddRange(revokedCertificates);
            return this;
        }

        /// <summary>
        /// Add a revoked certificate.
        /// </summary>
        public CrlBuilder AddCRLExtension(X509Extension extension)
        {
            CrlExtensions.Add(extension);
            return this;
        }

        /// <summary>
        /// Create the CRL with signature generator.
        /// </summary>
        /// <param name="generator">The RSA or ECDsa signature generator to use.</param>
        /// <returns>The signed CRL.</returns>
        public IX509CRL CreateSignature(X509SignatureGenerator generator)
        {
            byte[] signatureAlgorithm = generator.GetSignatureAlgorithmIdentifier(
                HashAlgorithmName);
            byte[] tbsRawData = Encode(signatureAlgorithm);
            byte[] signature = generator.SignData(tbsRawData, HashAlgorithmName);
            var crlSigner = new X509Signature(tbsRawData, signature, signatureAlgorithm);
            RawData = crlSigner.Encode();
            return this;
        }

        /// <summary>
        /// Create the CRL with signature for RSA.
        /// </summary>
        /// <returns>The signed CRL.</returns>
        /// <exception cref="CryptographicException"></exception>
        public IX509CRL CreateForRSA(Certificate issuerCertificate)
        {
            using RSA rsa = issuerCertificate.GetRSAPrivateKey()
                ?? throw new CryptographicException("RSA private key not found.");
            var generator = X509SignatureGenerator.CreateForRSA(rsa, RSASignaturePadding.Pkcs1);
            return CreateSignature(generator);
        }

        /// <summary>
        /// Create the CRL with signature for ECDsa.
        /// </summary>
        /// <returns>The signed CRL.</returns>
        /// <exception cref="CryptographicException"></exception>
        public IX509CRL CreateForECDsa(Certificate issuerCertificate)
        {
            using ECDsa ecdsa = issuerCertificate.GetECDsaPrivateKey()
                ?? throw new CryptographicException("ECDsa private key not found.");
            var generator = X509SignatureGenerator.CreateForECDsa(ecdsa);
            return CreateSignature(generator);
        }

        /// <summary>
        /// Create the CRL with a pure ML-DSA signature (FIPS 204, RFC 9881).
        /// </summary>
        /// <returns>The signed CRL.</returns>
        /// <exception cref="CryptographicException"></exception>
        /// <exception cref="NotSupportedException">The platform has no ML-DSA.</exception>
        public IX509CRL CreateForMLDsa(Certificate issuerCertificate)
        {
#if NET10_0_OR_GREATER
            using MLDsa mldsa = issuerCertificate.GetMLDsaPrivateKey()
                ?? throw new CryptographicException("ML-DSA private key not found.");
            // SYSLIB5006: the ML-DSA signature generator is marked as experimental
            // in .NET 10. It is the only platform API to sign X.509 data with ML-DSA.
#pragma warning disable SYSLIB5006
            var generator = X509SignatureGenerator.CreateForMLDsa(mldsa);
#pragma warning restore SYSLIB5006
            return CreateSignature(generator);
#else
            throw new NotSupportedException("ML-DSA is not supported on this platform.");
#endif
        }

        /// <summary>
        /// Constructs Certificate Revocation List raw data in X509 ASN format.
        /// </summary>
        /// <param name="signatureAlgorithmIdentifier">
        /// The DER-encoded signature AlgorithmIdentifier.
        /// </param>
        /// <remarks>
        /// <para>CRL fields -- https://tools.ietf.org/html/rfc5280#section-5.1</para>
        /// <para>
        /// CertificateList  ::=  SEQUENCE  {
        ///    tbsCertList          TBSCertList,
        ///    signatureAlgorithm   AlgorithmIdentifier,
        ///    signatureValue       BIT STRING
        ///    }
        /// </para>
        /// <para>
        /// TBSCertList  ::=  SEQUENCE  {
        ///    version                 Version OPTIONAL,
        ///                            -- if present, MUST be v2
        ///    signature               AlgorithmIdentifier,
        ///    issuer                  Name,
        ///    thisUpdate              Time,
        ///    nextUpdate              Time OPTIONAL,
        ///    revokedCertificates     SEQUENCE OF SEQUENCE  {
        ///        userCertificate         CertificateSerialNumber,
        ///        revocationDate          Time,
        ///        crlEntryExtensions      Extensions OPTIONAL
        ///                              -- if present, version MUST be v2
        ///                            }  OPTIONAL,
        ///    crlExtensions           [0]  EXPLICIT Extensions OPTIONAL
        ///                              -- if present, version MUST be v2
        ///                            }
        /// </para>
        /// </remarks>
        internal byte[] Encode(ReadOnlySpan<byte> signatureAlgorithmIdentifier)
        {
            var crlWriter = new AsnWriter(AsnEncodingRules.DER);
            {
                // tbsCertList
                crlWriter.PushSequence();

                // version
                crlWriter.WriteInteger(1);

                // Signature Algorithm Identifier
                crlWriter.WriteEncodedValue(signatureAlgorithmIdentifier);

                // Issuer
                crlWriter.WriteEncodedValue((ReadOnlySpan<byte>)IssuerName.RawData);

                // this update
                WriteTime(crlWriter, ThisUpdate);

                // next update is OPTIONAL
                if (NextUpdate != DateTime.MinValue)
                {
                    // next update
                    WriteTime(crlWriter, NextUpdate);
                }

                // revocedCertificates is OPTIONAL
                if (RevokedCertificates.Count > 0)
                {
                    // sequence to start the revoked certificates.
                    crlWriter.PushSequence();

                    foreach (RevokedCertificate revokedCert in RevokedCertificates)
                    {
                        crlWriter.PushSequence();

                        var srlNumberValue = new BigInteger(revokedCert.UserCertificate);
                        crlWriter.WriteInteger(srlNumberValue);
                        WriteTime(crlWriter, revokedCert.RevocationDate);

                        if (revokedCert.CrlEntryExtensions.Count > 0)
                        {
                            crlWriter.PushSequence();
                            foreach (X509Extension crlEntryExt in revokedCert.CrlEntryExtensions)
                            {
                                crlWriter.WriteExtension(crlEntryExt);
                            }
                            crlWriter.PopSequence();
                        }
                        crlWriter.PopSequence();
                    }

                    crlWriter.PopSequence();
                }

                // CRL extensions OPTIONAL
                if (CrlExtensions.Count > 0)
                {
                    // [0]  EXPLICIT Extensions OPTIONAL
                    var tag = new Asn1Tag(TagClass.ContextSpecific, 0);
                    crlWriter.PushSequence(tag);

                    // CRL extensions
                    crlWriter.PushSequence();
                    foreach (X509Extension extension in CrlExtensions)
                    {
                        crlWriter.WriteExtension(extension);
                    }
                    crlWriter.PopSequence();

                    crlWriter.PopSequence(tag);
                }

                crlWriter.PopSequence();

                return crlWriter.Encode();
            }
        }

        /// <summary>
        /// Write UTC time for 1950 through 2049 and GeneralizedTime outside that range.
        /// </summary>
        /// <param name="writer">The writer to write to.</param>
        /// <param name="dateTime">The date time to write.</param>
        private static void WriteTime(AsnWriter writer, DateTime dateTime)
        {
            DateTime utcTime = dateTime.ToUniversalTime();
            if (utcTime.Year is >= 1950 and < 2050)
            {
                writer.WriteUtcTime(utcTime);
            }
            else
            {
                writer.WriteGeneralizedTime(utcTime, true);
            }
        }

        private readonly List<RevokedCertificate> m_revokedCertificates;
    }
}
