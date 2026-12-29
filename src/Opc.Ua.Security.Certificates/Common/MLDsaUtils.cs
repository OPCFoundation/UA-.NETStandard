// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;

namespace Opc.Ua.Security.Certificates
{
    /// <summary>
    /// The ML-DSA parameter sets defined by FIPS 204.
    /// </summary>
    public enum MLDsaParameterSet
    {
        /// <summary>
        /// ML-DSA-44 (NIST category 2).
        /// </summary>
        MLDsa44,

        /// <summary>
        /// ML-DSA-65 (NIST category 3).
        /// </summary>
        MLDsa65,

        /// <summary>
        /// ML-DSA-87 (NIST category 5).
        /// </summary>
        MLDsa87
    }

    /// <summary>
    /// Functions for certificates with a ML-DSA (FIPS 204) key.
    /// </summary>
    /// <remarks>
    /// All signatures are the pure (not pre-hash) variant with an empty
    /// context, as RFC 9881 requires for X.509 certificates and CRLs. The
    /// platform implementation is used on .NET 10 and later. On other target
    /// frameworks <see cref="IsSupported"/> is <c>false</c>, the signing
    /// functions throw <see cref="NotSupportedException"/> and the
    /// verification functions report a failure.
    /// </remarks>
    public static class MLDsaUtils
    {
        /// <summary>
        /// Whether ML-DSA is available on this platform.
        /// </summary>
        public static bool IsSupported
        {
            get
            {
#if NET10_0_OR_GREATER
                return MLDsa.IsSupported;
#else
                return false;
#endif
            }
        }

        /// <summary>
        /// Returns the Oid of the public key and of the signature of a parameter set.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public static string GetOid(MLDsaParameterSet parameterSet)
        {
            return parameterSet switch
            {
                MLDsaParameterSet.MLDsa44 => Oids.MLDsa44,
                MLDsaParameterSet.MLDsa65 => Oids.MLDsa65,
                MLDsaParameterSet.MLDsa87 => Oids.MLDsa87,
                _ => throw new ArgumentOutOfRangeException(nameof(parameterSet))
            };
        }

        /// <summary>
        /// The length in bytes of a signature.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public static int GetSignatureLength(MLDsaParameterSet parameterSet)
        {
            return parameterSet switch
            {
                MLDsaParameterSet.MLDsa44 => 2420,
                MLDsaParameterSet.MLDsa65 => 3309,
                MLDsaParameterSet.MLDsa87 => 4627,
                _ => throw new ArgumentOutOfRangeException(nameof(parameterSet))
            };
        }

        /// <summary>
        /// The length in bytes of an encoded public key.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        public static int GetPublicKeyLength(MLDsaParameterSet parameterSet)
        {
            return parameterSet switch
            {
                MLDsaParameterSet.MLDsa44 => 1312,
                MLDsaParameterSet.MLDsa65 => 1952,
                MLDsaParameterSet.MLDsa87 => 2592,
                _ => throw new ArgumentOutOfRangeException(nameof(parameterSet))
            };
        }

        /// <summary>
        /// Returns the parameter set a public key or signature Oid identifies.
        /// </summary>
        /// <param name="oid">The Oid of a public key or signature algorithm.</param>
        /// <param name="parameterSet">The parameter set.</param>
        /// <returns><c>false</c> if the Oid is not a pure ML-DSA Oid.</returns>
        public static bool TryGetParameterSet(string? oid, out MLDsaParameterSet parameterSet)
        {
            switch (oid)
            {
                case Oids.MLDsa44:
                    parameterSet = MLDsaParameterSet.MLDsa44;
                    return true;
                case Oids.MLDsa65:
                    parameterSet = MLDsaParameterSet.MLDsa65;
                    return true;
                case Oids.MLDsa87:
                    parameterSet = MLDsaParameterSet.MLDsa87;
                    return true;
                default:
                    parameterSet = default;
                    return false;
            }
        }

        /// <summary>
        /// Returns the parameter set of the public key of a certificate.
        /// </summary>
        /// <param name="certificate">The certificate.</param>
        /// <param name="parameterSet">The parameter set.</param>
        /// <returns><c>false</c> if the certificate has no ML-DSA public key.</returns>
        /// <exception cref="ArgumentNullException"></exception>
        public static bool TryGetParameterSet(Certificate certificate, out MLDsaParameterSet parameterSet)
        {
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            return TryGetParameterSet(certificate.GetKeyAlgorithm(), out parameterSet);
        }

        /// <summary>
        /// Returns true if the public key of the certificate is a ML-DSA key.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public static bool IsMLDsaPublicKey(Certificate certificate)
        {
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            return Oids.IsMLDsa(certificate.GetKeyAlgorithm());
        }

        /// <summary>
        /// Returns true if the certificate was signed with ML-DSA.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public static bool IsMLDsaSignature(Certificate certificate)
        {
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            return Oids.IsMLDsa(certificate.SignatureAlgorithm.Value);
        }

        /// <summary>
        /// Signs the data with the ML-DSA private key of the certificate.
        /// </summary>
        /// <param name="certificate">The certificate with a ML-DSA private key.</param>
        /// <param name="data">The data to sign. It is not hashed first.</param>
        /// <returns>The signature.</returns>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="CryptographicException">The certificate has no ML-DSA private key.</exception>
        /// <exception cref="NotSupportedException">The platform has no ML-DSA.</exception>
        public static byte[] SignData(Certificate certificate, ReadOnlySpan<byte> data)
        {
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

#if NET10_0_OR_GREATER
            using MLDsa key = certificate.GetMLDsaPrivateKey()
                ?? throw new CryptographicException("ML-DSA private key not found.");
            byte[] signature = new byte[key.Algorithm.SignatureSizeInBytes];
            key.SignData(data, signature);
            return signature;
#else
            throw new NotSupportedException("ML-DSA is not supported on this platform.");
#endif
        }

        /// <summary>
        /// Verifies a signature with the ML-DSA public key of the certificate.
        /// </summary>
        /// <param name="certificate">The certificate with a ML-DSA public key.</param>
        /// <param name="data">The data that was signed.</param>
        /// <param name="signature">The signature.</param>
        /// <returns>
        /// <c>true</c> if the signature is valid; <c>false</c> if it is not, if
        /// the certificate has no ML-DSA public key or if the platform has no
        /// ML-DSA.
        /// </returns>
        /// <exception cref="ArgumentNullException"></exception>
        public static bool VerifyData(
            Certificate certificate,
            ReadOnlySpan<byte> data,
            ReadOnlySpan<byte> signature)
        {
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

#if NET10_0_OR_GREATER
            if (!MLDsa.IsSupported || !IsMLDsaPublicKey(certificate))
            {
                return false;
            }

            using MLDsa? key = certificate.GetMLDsaPublicKey();
            return key != null &&
                signature.Length == key.Algorithm.SignatureSizeInBytes &&
                key.VerifyData(data, signature);
#else
            return false;
#endif
        }

        /// <summary>
        /// Verifies that the ML-DSA private key of a certificate belongs to the
        /// public key of a certificate.
        /// </summary>
        /// <param name="certWithPublicKey">The certificate with the public key.</param>
        /// <param name="certWithPrivateKey">The certificate with the private key.</param>
        /// <param name="throwOnError">Whether a mismatch is reported as an exception.</param>
        /// <exception cref="CryptographicException"></exception>
        public static bool VerifyKeyPair(
            Certificate certWithPublicKey,
            Certificate certWithPrivateKey,
            bool throwOnError = false)
        {
            bool result = false;
            try
            {
                byte[] testBlock = new byte[X509PfxUtils.TestBlockSize];
                UnsecureRandom.Shared.NextBytes(testBlock);
                byte[] signature = SignData(certWithPrivateKey, testBlock);
                result = VerifyData(certWithPublicKey, testBlock, signature);
            }
            catch (Exception) when (!throwOnError)
            {
            }

            if (!result && throwOnError)
            {
                throw new CryptographicException(
                    "The public/private key pair in the certificates do not match.");
            }

            return result;
        }

#if NET10_0_OR_GREATER
        /// <summary>
        /// Returns the platform algorithm of a parameter set.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        internal static MLDsaAlgorithm GetAlgorithm(MLDsaParameterSet parameterSet)
        {
            return parameterSet switch
            {
                MLDsaParameterSet.MLDsa44 => MLDsaAlgorithm.MLDsa44,
                MLDsaParameterSet.MLDsa65 => MLDsaAlgorithm.MLDsa65,
                MLDsaParameterSet.MLDsa87 => MLDsaAlgorithm.MLDsa87,
                _ => throw new ArgumentOutOfRangeException(nameof(parameterSet))
            };
        }
#endif
    }
}
