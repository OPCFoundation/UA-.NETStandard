// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
#if NET5_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
#endif

namespace Opc.Ua.Security.Certificates
{
    /// <summary>
    /// Write certificate/crl data in PEM format.
    /// </summary>
    public static
#if NETFRAMEWORK
        partial
#endif
        class PEMWriter
    {
        /// <summary>
        /// Returns a byte array containing the CRL in PEM format.
        /// </summary>
        public static byte[] ExportCRLAsPEM(byte[] crl)
        {
            return EncodeAsPEM(crl, "X509 CRL");
        }

        /// <summary>
        /// Returns a byte array containing the CSR in PEM format.
        /// </summary>
        public static byte[] ExportCSRAsPEM(byte[] csr)
        {
            return EncodeAsPEM(csr, "CERTIFICATE REQUEST");
        }

        /// <summary>
        /// Returns a byte array containing the cert in PEM format.
        /// </summary>
        public static byte[] ExportCertificateAsPEM(Certificate certificate)
        {
            return EncodeAsPEM(certificate.RawData, "CERTIFICATE");
        }

#if NET5_0_OR_GREATER
        /// <summary>
        /// Returns a byte array containing the public key in PEM format.
        /// </summary>
        /// <exception cref="CryptographicException"></exception>
        public static byte[] ExportPublicKeyAsPEM(Certificate certificate)
        {
            using RSA rsaPublicKey = certificate.GetRSAPublicKey()
                ?? throw new CryptographicException("RSA public key not found.");
            byte[] exportedPublicKey = rsaPublicKey.ExportSubjectPublicKeyInfo();
            return EncodeAsPEM(exportedPublicKey, "PUBLIC KEY");
        }

        /// <summary>
        /// Returns a byte array containing the RSA private key in PEM format.
        /// </summary>
        /// <exception cref="CryptographicException"></exception>
        public static byte[] ExportRSAPrivateKeyAsPEM(Certificate certificate)
        {
            using RSA rsaPrivateKey = certificate.GetRSAPrivateKey()
                ?? throw new CryptographicException("RSA private key not found.");
            // write private key as PKCS#1
            byte[] exportedRSAPrivateKey;
            try
            {
                exportedRSAPrivateKey = rsaPrivateKey.ExportRSAPrivateKey();
            }
            catch (CryptographicException ex)
            {
                throw NotExportable(ex);
            }
            return EncodeAsPEM(exportedRSAPrivateKey, "RSA PRIVATE KEY");
        }

        /// <summary>
        /// Returns a byte array containing the ECDsa private key in PEM format.
        /// </summary>
        /// <exception cref="CryptographicException"></exception>
        public static byte[] ExportECDsaPrivateKeyAsPEM(Certificate certificate)
        {
            using ECDsa ecdsaPrivateKey = certificate.GetECDsaPrivateKey()
                ?? throw new CryptographicException("ECDsa private key not found.");
            // write private key as PKCS#1
            byte[] exportedECPrivateKey;
            try
            {
                exportedECPrivateKey = ecdsaPrivateKey.ExportECPrivateKey();
            }
            catch (CryptographicException ex)
            {
                throw NotExportable(ex);
            }
            return EncodeAsPEM(exportedECPrivateKey, "EC PRIVATE KEY");
        }

        /// <summary>
        /// Builds the exception reported when a private key cannot leave its store.
        /// </summary>
        /// <param name="inner">The underlying failure.</param>
        /// <returns>An exception explaining that the key is not exportable.</returns>
        /// <remarks>
        /// A key held in a TPM, an HSM, a PKCS#11 token or a remote key service is
        /// non extractable by design, so PEM export can never succeed for it. The
        /// raw platform error is unhelpful, so it is replaced with a statement of
        /// the actual constraint.
        /// </remarks>
        private static NotSupportedException NotExportable(CryptographicException inner)
        {
            return new NotSupportedException(
                "The private key cannot be exported to PEM because it is not extractable. " +
                "Keys held in a TPM, an HSM, a PKCS#11 token or a remote key service never " +
                "leave their store.",
                inner);
        }

        /// <summary>
        /// Returns a byte array containing the private key in PEM format.
        /// </summary>
        /// <exception cref="CryptographicException"></exception>
        public static byte[] ExportPrivateKeyAsPEM(
            Certificate certificate,
            ReadOnlySpan<char> password = default)
        {
            byte[]? exportedPkcs8PrivateKey = null;
            try
            {
                using (RSA? rsaPrivateKey = certificate.GetRSAPrivateKey())
                {
                    if (rsaPrivateKey != null)
                    {
                        // write private key as PKCS#8
                        exportedPkcs8PrivateKey = password.IsEmpty || password.IsWhiteSpace()
                            ? rsaPrivateKey.ExportPkcs8PrivateKey()
                            : rsaPrivateKey.ExportEncryptedPkcs8PrivateKey(
                                password.ToArray(),
                                new PbeParameters(
                                    PbeEncryptionAlgorithm.TripleDes3KeyPkcs12,
                                    HashAlgorithmName.SHA1,
                                    2000));
                    }
#if NET10_0_OR_GREATER
                    else if (MLDsaUtils.IsMLDsaPublicKey(certificate))
                    {
                        using MLDsa? mldsaPrivateKey = certificate.GetMLDsaPrivateKey();
                        if (mldsaPrivateKey != null)
                        {
                            // write private key as PKCS#8, encrypted with PBES2.
                            // SYSLIB5006: the PKCS#8 members of MLDsa are marked as
                            // experimental in .NET 10.
#pragma warning disable SYSLIB5006
                            exportedPkcs8PrivateKey = password.IsEmpty || password.IsWhiteSpace()
                                ? mldsaPrivateKey.ExportPkcs8PrivateKey()
                                : mldsaPrivateKey.ExportEncryptedPkcs8PrivateKey(
                                    password,
                                    new PbeParameters(
                                        PbeEncryptionAlgorithm.Aes256Cbc,
                                        HashAlgorithmName.SHA256,
                                        100_000));
#pragma warning restore SYSLIB5006
                        }
                    }
#endif
                    else
                    {
                        using ECDsa? ecdsaPrivateKey = certificate.GetECDsaPrivateKey();
                        if (ecdsaPrivateKey != null)
                        {
                            // write private key as PKCS#8
                            exportedPkcs8PrivateKey = password.IsEmpty || password.IsWhiteSpace()
                                ? ecdsaPrivateKey.ExportPkcs8PrivateKey()
                                : ecdsaPrivateKey.ExportEncryptedPkcs8PrivateKey(
                                    password.ToArray(),
                                    new PbeParameters(
                                        PbeEncryptionAlgorithm.TripleDes3KeyPkcs12,
                                        HashAlgorithmName.SHA1,
                                        2000));
                        }
                    }
                }
            }
            catch (CryptographicException ex)
            {
                throw NotExportable(ex);
            }

            // TODO: returns null content if neither RSA nor ECDsa private key is present.
            return EncodeAsPEM(
                exportedPkcs8PrivateKey ?? throw new CryptographicException("No private key found."),
                password.IsEmpty || password.IsWhiteSpace() ? "PRIVATE KEY" : "ENCRYPTED PRIVATE KEY");
        }

        /// <summary>
        /// Returns a byte array containing the private key in PEM format.
        /// </summary>
        public static bool TryRemovePublicKeyFromPEM(
            string thumbprint,
            ReadOnlySpan<byte> pemDataBlob,
            [NotNullWhen(true)] out byte[]? modifiedPemDataBlob)
        {
            modifiedPemDataBlob = null;
            const string label = "CERTIFICATE";
            string beginlabel = $"-----BEGIN {label}-----";
            string endlabel = $"-----END {label}-----";
            try
            {
                string pemText = Encoding.UTF8.GetString(pemDataBlob);
                int searchPosition = 0;
                int count = 0;
                int endIndex = 0;
                while (endIndex > -1 && count < 99)
                {
                    count++;
                    int beginIndex = pemText.IndexOf(
                        beginlabel,
                        searchPosition,
                        StringComparison.Ordinal);
                    if (beginIndex < 0)
                    {
                        return false;
                    }
                    endIndex = pemText.IndexOf(endlabel, searchPosition, StringComparison.Ordinal);
                    beginIndex += beginlabel.Length;
                    if (endIndex < 0 || endIndex <= beginIndex)
                    {
                        return false;
                    }
                    string pemCertificateContent = pemText[beginIndex..endIndex];
                    var pemCertificateDecoded = new Span<byte>(
                        new byte[pemCertificateContent.Length]);
                    if (Convert.TryFromBase64Chars(
                        pemCertificateContent,
                        pemCertificateDecoded,
                        out int bytesWritten))
                    {
#if NET6_0_OR_GREATER
                        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(
                            pemCertificateDecoded);
#else
                        using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(
                            pemCertificateDecoded.ToArray());
#endif
                        if (thumbprint.Equals(certificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
                        {
                            int blockStart = beginIndex - beginlabel.Length;
                            int blockEnd = endIndex + endlabel.Length;
                            int blockLength = blockEnd - blockStart;
                            modifiedPemDataBlob = Encoding.ASCII.GetBytes(
                                pemText.Replace(
                                    pemText.Substring(blockStart, blockLength),
                                    string.Empty,
                                    StringComparison.Ordinal));
                            return true;
                        }
                    }

                    searchPosition = endIndex + endlabel.Length;
                }
            }
            catch (Exception)
            {
                return false;
            }
            return false;
        }
#endif

        private static byte[] EncodeAsPEM(byte[] content, string contentType)
        {
            if (content == null)
            {
                throw new ArgumentNullException(nameof(content));
            }

            if (string.IsNullOrEmpty(contentType))
            {
                throw new ArgumentNullException(nameof(contentType));
            }

            const int lineLength = 64;
            string base64 = Convert.ToBase64String(content);
            using var textWriter = new StringWriter();
            textWriter.WriteLine("-----BEGIN {0}-----", contentType);

            int offset = 0;
            while (base64.Length - offset > lineLength)
            {
#if NET5_0_OR_GREATER
                textWriter.WriteLine(base64.AsSpan(offset, lineLength));
#else
                textWriter.WriteLine(base64.Substring(offset, lineLength));
#endif
                offset += lineLength;
            }

            int length = base64.Length - offset;
            if (length > 0)
            {
#if NET5_0_OR_GREATER
                textWriter.WriteLine(base64.AsSpan(offset, length));
#else
                textWriter.WriteLine(base64.Substring(offset, length));
#endif
            }

            textWriter.WriteLine("-----END {0}-----", contentType);
            return Encoding.ASCII.GetBytes(textWriter.ToString());
        }
    }
}
