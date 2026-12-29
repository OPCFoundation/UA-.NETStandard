// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET5_0_OR_GREATER

using System;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Opc.Ua.Security.Certificates
{
    /// <summary>
    /// Methods or read PEM data.
    /// </summary>
    public static class PEMReader
    {
        /// <summary>
        /// Checks if the PEM data contains a private key.
        /// </summary>
        /// <param name="pemDataBlob">The PEM data as a byte span.</param>
        /// <returns>True if a private key is found.</returns>
        public static bool ContainsPrivateKey(ReadOnlySpan<byte> pemDataBlob)
        {
            try
            {
                string pemText = Encoding.UTF8.GetString(pemDataBlob);

                string[] valuesToCheck =
                [
                    "-----BEGIN PRIVATE KEY-----",
                    "-----BEGIN RSA PRIVATE KEY-----",
                    "-----BEGIN ENCRYPTED PRIVATE KEY-----",
                    "-----BEGIN EC PRIVATE KEY-----"
                ];

                return valuesToCheck.Any(
                    value => pemText.Contains(value, StringComparison.Ordinal));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Import multiple X509 certificates from PEM data.
        /// Examines at most 99 certificate blocks. Any certificate carrying an
        /// empty subject or issuer name is skipped rather than imported.
        /// </summary>
        /// <param name="pemDataBlob">The PEM datablob as byte array.</param>
        /// <returns>The certificates.</returns>
        public static X509Certificate2Collection ImportPublicKeysFromPEM(
            ReadOnlySpan<byte> pemDataBlob)
        {
            var certificates = new X509Certificate2Collection();
            const string label = "CERTIFICATE";
            string beginlabel = $"-----BEGIN {label}-----";
            string endlabel = $"-----END {label}-----";
            try
            {
                ReadOnlySpan<char> pemText = Encoding.UTF8.GetString(pemDataBlob).AsSpan();
                int count = 0;
                int endIndex = 0;
                while (endIndex > -1 && count < 99)
                {
                    count++;
                    int beginIndex = pemText.IndexOf(beginlabel, StringComparison.Ordinal);
                    if (beginIndex < 0)
                    {
                        return certificates;
                    }
                    endIndex = pemText.IndexOf(endlabel, StringComparison.Ordinal);
                    beginIndex += beginlabel.Length;
                    if (endIndex < 0 || endIndex <= beginIndex)
                    {
                        return certificates;
                    }
                    ReadOnlySpan<char> pemCertificateContent = pemText[beginIndex..endIndex];
                    var pemCertificateDecoded = new Span<byte>(
                        new byte[pemCertificateContent.Length]);
                    if (Convert.TryFromBase64Chars(
                        pemCertificateContent,
                        pemCertificateDecoded,
                        out int bytesWritten))
                    {
#if NET6_0_OR_GREATER
                        X509Certificate2 certificate =
                            X509CertificateLoader.LoadCertificate(pemCertificateDecoded);
#else
                        X509Certificate2 certificate =
                            X509CertificateLoader.LoadCertificate(pemCertificateDecoded.ToArray());
#endif
                        // A certificate with an empty subject or issuer name can never
                        // take part in a trust decision (RFC 5280 §4.1.2.4). Skip it
                        // rather than dropping the rest of the file, so one malformed
                        // entry cannot empty an otherwise usable trust list, and so
                        // this reader agrees with the BouncyCastle backed one used on
                        // .NET Framework.
                        if (DistinguishedNameUtils.HasEmptyDistinguishedName(certificate))
                        {
                            certificate.Dispose();
                        }
                        else
                        {
                            certificates.Add(certificate);
                        }
                    }

                    pemText = pemText[(endIndex + endlabel.Length)..];
                }
            }
            catch (CryptographicException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CryptographicException(
                    "Failed to decode the PEM encoded Certificates.",
                    ex);
            }
            return certificates;
        }

        /// <summary>
        /// Import a PKCS#8 private key or RSA private key from PEM.
        /// The PKCS#8 private key may be encrypted using a password.
        /// </summary>
        /// <param name="pemDataBlob">The PEM datablob as byte span.</param>
        /// <param name="password">The password to use (optional).</param>
        /// <returns>The RSA private key.</returns>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="CryptographicException"></exception>
        public static RSA ImportRsaPrivateKeyFromPEM(
            ReadOnlySpan<byte> pemDataBlob,
            ReadOnlySpan<char> password)
        {
            string[] labels = ["ENCRYPTED PRIVATE KEY", "PRIVATE KEY", "RSA PRIVATE KEY"];
            try
            {
                string pemText = Encoding.UTF8.GetString(pemDataBlob);
                for (int labelIndex = 0; labelIndex < labels.Length; labelIndex++)
                {
                    string label = labels[labelIndex];
                    string beginlabel = $"-----BEGIN {label}-----";
                    int beginIndex = pemText.IndexOf(beginlabel, StringComparison.Ordinal);
                    if (beginIndex < 0)
                    {
                        continue;
                    }
                    string endlabel = $"-----END {label}-----";
                    int endIndex = pemText.IndexOf(endlabel, StringComparison.Ordinal);
                    beginIndex += beginlabel.Length;
                    if (endIndex < 0 || endIndex <= beginIndex)
                    {
                        continue;
                    }
                    string pemData = pemText[beginIndex..endIndex];
                    byte[] pemDecoded = new byte[pemData.Length];
                    if (Convert.TryFromBase64Chars(pemData, pemDecoded, out int bytesDecoded))
                    {
                        var rsaPrivateKey = RSA.Create();
                        int bytesRead;
                        switch (labelIndex)
                        {
                            case 0:
                                if (password.IsEmpty || password.IsWhiteSpace())
                                {
                                    throw new ArgumentException(
                                        "Need password for encrypted private key.");
                                }
                                rsaPrivateKey.ImportEncryptedPkcs8PrivateKey(
                                    password,
                                    pemDecoded,
                                    out bytesRead);
                                break;
                            case 1:
                                rsaPrivateKey.ImportPkcs8PrivateKey(pemDecoded, out bytesRead);
                                break;
                            case 2:
                                rsaPrivateKey.ImportRSAPrivateKey(pemDecoded, out bytesRead);
                                break;
                            default:
                                Debug.Fail($"Unexpected label index {labelIndex}.");
                                break;
                        }
                        return rsaPrivateKey;
                    }
                }
            }
            catch (CryptographicException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new CryptographicException("Failed to decode the PEM private key.", ex);
            }
            throw new ArgumentException("No private PEM key found.");
        }

        /// <summary>
        /// Import ECDSA private key from PEM data
        /// The PKCS#8 private key may be encrypted using a password
        /// </summary>
        /// <param name="pemDataBlob">The PEM data as byte array.</param>
        /// <param name="password">The password to use if the key is encrypted (optional)</param>
        /// <returns>ECDsa instance containing the private key</returns>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="CryptographicException"></exception>
        public static ECDsa ImportECDsaPrivateKeyFromPEM(
            byte[] pemDataBlob,
            ReadOnlySpan<char> password)
        {
            // PEM labels for EC keys. Probably need adjustment
            string[] labels = ["ENCRYPTED PRIVATE KEY", "PRIVATE KEY", "EC PRIVATE KEY"];

            try
            {
                // Convert PEM data to text for parsing
                string pemText = Encoding.UTF8.GetString(pemDataBlob);

                for (int labelIndex = 0; labelIndex < labels.Length; labelIndex++)
                {
                    string label = labels[labelIndex];
                    string beginLabel = $"-----BEGIN {label}-----";
                    int beginIndex = pemText.IndexOf(beginLabel, StringComparison.Ordinal);
                    if (beginIndex < 0)
                    {
                        continue;
                    }
                    string endLabel = $"-----END {label}-----";
                    int endIndex = pemText.IndexOf(endLabel, StringComparison.Ordinal);

                    beginIndex += beginLabel.Length;
                    if (endIndex < 0 || endIndex <= beginIndex)
                    {
                        continue;
                    }

                    // Extract the base64-encoded section
                    string pemData = pemText[beginIndex..endIndex].Trim();
                    byte[] decodedBytes = new byte[pemData.Length];
                    if (Convert.TryFromBase64Chars(pemData, decodedBytes, out int bytesDecoded))
                    {
                        // Resize array to actual decoded length
                        Array.Resize(ref decodedBytes, bytesDecoded);

                        // Create an ECDsa object
                        var ecdsaKey = ECDsa.Create();
                        switch (labelIndex)
                        {
                            case 0:
                                // ENCRYPTED PRIVATE KEY
                                if (password.IsEmpty || password.IsWhiteSpace())
                                {
                                    throw new ArgumentException(
                                        "A password is required for an encrypted private key.");
                                }
                                ecdsaKey.ImportEncryptedPkcs8PrivateKey(
                                    password,
                                    decodedBytes,
                                    out _);
                                break;
                            case 1:
                                // PRIVATE KEY (Unencrypted PKCS#8)
                                ecdsaKey.ImportPkcs8PrivateKey(decodedBytes, out _);
                                break;
                            case 2:
                                // EC PRIVATE KEY
                                ecdsaKey.ImportECPrivateKey(decodedBytes, out _);
                                break;
                            default:
                                Debug.Fail($"Unexpected label index {labelIndex}.");
                                break;
                        }
                        return ecdsaKey;
                    }
                }
            }
            catch (CryptographicException)
            {
                // Re-throw to handle upstream
                throw;
            }
            catch (Exception ex)
            {
                throw new CryptographicException("Failed to decode the PEM ECDSA private key.", ex);
            }

            // If no recognized PEM label was found
            throw new ArgumentException("No ECDSA private PEM key found.");
        }

#if NET10_0_OR_GREATER
        /// <summary>
        /// Import a ML-DSA private key from PEM data.
        /// The PKCS#8 private key may be encrypted using a password.
        /// </summary>
        /// <param name="pemDataBlob">The PEM data as byte array.</param>
        /// <param name="password">The password to use if the key is encrypted (optional)</param>
        /// <returns>MLDsa instance containing the private key</returns>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="CryptographicException"></exception>
        public static MLDsa ImportMLDsaPrivateKeyFromPEM(
            byte[] pemDataBlob,
            ReadOnlySpan<char> password)
        {
            string[] labels = ["ENCRYPTED PRIVATE KEY", "PRIVATE KEY"];

            try
            {
                // Convert PEM data to text for parsing
                string pemText = Encoding.UTF8.GetString(pemDataBlob);

                for (int labelIndex = 0; labelIndex < labels.Length; labelIndex++)
                {
                    string label = labels[labelIndex];
                    string beginLabel = $"-----BEGIN {label}-----";
                    int beginIndex = pemText.IndexOf(beginLabel, StringComparison.Ordinal);
                    if (beginIndex < 0)
                    {
                        continue;
                    }
                    string endLabel = $"-----END {label}-----";
                    int endIndex = pemText.IndexOf(endLabel, StringComparison.Ordinal);

                    beginIndex += beginLabel.Length;
                    if (endIndex < 0 || endIndex <= beginIndex)
                    {
                        continue;
                    }

                    // Extract the base64-encoded section
                    string pemData = pemText[beginIndex..endIndex].Trim();
                    byte[] decodedBytes = new byte[pemData.Length];
                    if (Convert.TryFromBase64Chars(pemData, decodedBytes, out int bytesDecoded))
                    {
                        // Resize array to actual decoded length
                        Array.Resize(ref decodedBytes, bytesDecoded);

                        // SYSLIB5006: the PKCS#8 members of MLDsa are marked as
                        // experimental in .NET 10.
#pragma warning disable SYSLIB5006
                        if (labelIndex == 0)
                        {
                            // ENCRYPTED PRIVATE KEY
                            if (password.IsEmpty || password.IsWhiteSpace())
                            {
                                throw new ArgumentException(
                                    "A password is required for an encrypted private key.");
                            }
                            return MLDsa.ImportEncryptedPkcs8PrivateKey(password, decodedBytes);
                        }

                        // PRIVATE KEY (Unencrypted PKCS#8)
                        return MLDsa.ImportPkcs8PrivateKey(decodedBytes);
#pragma warning restore SYSLIB5006
                    }
                }
            }
            catch (CryptographicException)
            {
                // Re-throw to handle upstream
                throw;
            }
            catch (Exception ex)
            {
                throw new CryptographicException("Failed to decode the PEM ML-DSA private key.", ex);
            }

            // If no recognized PEM label was found
            throw new ArgumentException("No ML-DSA private PEM key found.");
        }
#endif
    }
}
#endif
