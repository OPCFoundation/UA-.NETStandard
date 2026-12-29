// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ECCurve = System.Security.Cryptography.ECCurve;
using X509Extension = System.Security.Cryptography.X509Certificates.X509Extension;
#if NETFRAMEWORK
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Asn1.X9;
using Opc.Ua.Security.Certificates.BouncyCastle;
#endif

namespace Opc.Ua.Security.Certificates
{
    /// <summary>
    /// Builds a Certificate.
    /// </summary>
    public sealed class CertificateBuilder : CertificateBuilderBase
    {
        /// <summary>
        /// Create a Certificate builder.
        /// </summary>
        public static ICertificateBuilder Create(X500DistinguishedName subjectName)
        {
            return new CertificateBuilder(subjectName);
        }

        /// <summary>
        /// Create a Certificate builder.
        /// </summary>
        public static ICertificateBuilder Create(string subjectName)
        {
            return new CertificateBuilder(subjectName);
        }

        /// <summary>
        /// Constructor of a Certificate builder.
        /// </summary>
        private CertificateBuilder(X500DistinguishedName subjectName)
            : base(subjectName)
        {
        }

        /// <summary>
        /// Constructor of a Certificate builder.
        /// </summary>
        private CertificateBuilder(string subjectName)
            : base(subjectName)
        {
        }

        /// <inheritdoc/>
        public override Certificate CreateForRSA()
        {
            CreateDefaults();

            if (m_rsaPublicKey != null &&
                (IssuerCAKeyCert == null || !IssuerCAKeyCert.HasPrivateKey))
            {
                throw new NotSupportedException(
                    "Cannot use a public key without an issuer certificate with a private key.");
            }

            RSA? rsaKeyPair = null;
            try
            {
                RSA? rsaPublicKey = m_rsaPublicKey;
                if (rsaPublicKey == null)
                {
                    rsaKeyPair = RSA.Create(m_keySize == 0 ? X509Defaults.RSAKeySize : m_keySize);
                    rsaPublicKey = rsaKeyPair;
                }

                RSASignaturePadding padding = RSASignaturePadding.Pkcs1;
                var request = new CertificateRequest(
                    SubjectName,
                    rsaPublicKey,
                    HashAlgorithmName,
                    padding);

                CreateX509Extensions(request, false);

                X509Certificate2 signedCert;
                byte[] serialNumber = [.. ((IEnumerable<byte>)m_serialNumber!).Reverse()];
                if (IssuerCAKeyCert != null)
                {
                    using RSA rsaIssuerKey = IssuerCAKeyCert.GetRSAPrivateKey() ??
                        throw new CryptographicException("RSA private key not found in issuer certificate.");
                    signedCert = request.Create(
                        IssuerCAKeyCert.SubjectName,
                        X509SignatureGenerator.CreateForRSA(rsaIssuerKey, padding),
                        NotBefore,
                        NotAfter,
                        serialNumber);
                }
                else
                {
                    signedCert = request.Create(
                        SubjectName,
                        X509SignatureGenerator.CreateForRSA(rsaKeyPair ??
                            throw new CryptographicException("RSA key pair is required."), padding),
                        NotBefore,
                        NotAfter,
                        serialNumber);
                }

                var result = Certificate.From(
                    rsaKeyPair == null ? signedCert : signedCert.CopyWithPrivateKey(rsaKeyPair));
                rsaKeyPair = null;
                return result;
            }
            finally
            {
                rsaKeyPair?.Dispose();
            }
        }

        /// <inheritdoc/>
        public override Certificate CreateForRSA(X509SignatureGenerator generator)
        {
            CreateDefaults();

            if (m_rsaPublicKey == null && IssuerCAKeyCert == null)
            {
                throw new NotSupportedException(
                    "Need an issuer certificate or a public key for a signature generator.");
            }

            X500DistinguishedName issuerSubjectName = SubjectName;
            if (IssuerCAKeyCert != null)
            {
                issuerSubjectName = IssuerCAKeyCert.SubjectName;
            }

            RSA? rsaKeyPair = null;
            try
            {
                RSA? rsaPublicKey = m_rsaPublicKey;
                if (rsaPublicKey == null)
                {
                    rsaKeyPair = RSA.Create(m_keySize == 0 ? X509Defaults.RSAKeySize : m_keySize);
                    rsaPublicKey = rsaKeyPair;
                }

                var request = new CertificateRequest(
                    SubjectName,
                    rsaPublicKey,
                    HashAlgorithmName,
                    RSASignaturePadding.Pkcs1);

                CreateX509Extensions(request, false);

                X509Certificate2 signedCert = request.Create(
                    issuerSubjectName,
                    generator,
                    NotBefore,
                    NotAfter,
                    [.. ((IEnumerable<byte>)m_serialNumber!).Reverse()]);

                var result = Certificate.From(
                    rsaKeyPair == null ? signedCert : signedCert.CopyWithPrivateKey(rsaKeyPair));
                rsaKeyPair = null;
                return result;
            }
            finally
            {
                rsaKeyPair?.Dispose();
            }
        }

        /// <inheritdoc/>
        public override Certificate CreateForECDsa()
        {
            if (m_ecdsaPublicKey != null && IssuerCAKeyCert == null)
            {
                throw new NotSupportedException(
                    "Cannot use a public key without an issuer certificate with a private key.");
            }

            if (m_ecdsaPublicKey == null && m_curve == null)
            {
                throw new NotSupportedException(
                    "Need a public key or a ECCurve to create the certificate.");
            }

            CreateDefaults();

            ECDsa? key = null;
            try
            {
                ECDsa? publicKey = m_ecdsaPublicKey;
                if (publicKey == null)
                {
                    key = ECDsa.Create(m_curve!.Value);
                    publicKey = key;
                }

                var request = new CertificateRequest(SubjectName, publicKey, HashAlgorithmName);

                CreateX509Extensions(request, true);

                byte[] serialNumber = [.. ((IEnumerable<byte>)m_serialNumber!).Reverse()];

                X509Certificate2 cert;
                if (IssuerCAKeyCert != null)
                {
                    using ECDsa issuerKey = IssuerCAKeyCert.GetECDsaPrivateKey() ??
                        throw new CryptographicException("ECDsa private key not found in issuer certificate.");
                    cert = request.Create(
                        IssuerCAKeyCert.SubjectName,
                        X509SignatureGenerator.CreateForECDsa(issuerKey),
                        NotBefore,
                        NotAfter,
                        serialNumber);
                }
                else
                {
                    cert = request.Create(
                        SubjectName,
                        X509SignatureGenerator.CreateForECDsa(key ??
                            throw new CryptographicException("ECDsa key pair is required.")),
                        NotBefore,
                        NotAfter,
                        serialNumber);
                }

                var result = Certificate.From(
                    key == null ? cert : cert.CopyWithPrivateKey(key));
                key = null;
                return result;
            }
            finally
            {
                key?.Dispose();
            }
        }

        /// <inheritdoc/>
        public override Certificate CreateForECDsa(X509SignatureGenerator generator)
        {
            if (m_ecdsaPublicKey == null && IssuerCAKeyCert == null)
            {
                throw new NotSupportedException(
                    "Need an issuer certificate or a public key for a signature generator.");
            }

            if (m_ecdsaPublicKey == null && m_curve == null)
            {
                throw new NotSupportedException(
                    "Need a public key or a ECCurve to create the certificate.");
            }

            CreateDefaults();

            // When a public key is supplied without an issuer the certificate
            // is self-signed by the caller-supplied generator, mirroring
            // CreateForRSA(X509SignatureGenerator).
            X500DistinguishedName issuerSubjectName = SubjectName;
            if (IssuerCAKeyCert != null)
            {
                issuerSubjectName = IssuerCAKeyCert.SubjectName;
            }

            ECDsa? key = null;
            try
            {
                ECDsa? publicKey = m_ecdsaPublicKey;
                if (publicKey == null)
                {
                    key = ECDsa.Create(m_curve!.Value);
                    publicKey = key;
                }

                var request = new CertificateRequest(SubjectName, publicKey, HashAlgorithmName);

                CreateX509Extensions(request, true);

                X509Certificate2 signedCert = request.Create(
                    issuerSubjectName,
                    generator,
                    NotBefore,
                    NotAfter,
                    [.. ((IEnumerable<byte>)m_serialNumber!).Reverse()]);

                var result = Certificate.From(
                    key == null ? signedCert : signedCert.CopyWithPrivateKey(key));
                key = null;
                return result;
            }
            finally
            {
                key?.Dispose();
            }
        }

        /// <inheritdoc/>
        public override Certificate CreateForMLDsa()
        {
            if (m_mldsaPublicKey != null && IssuerCAKeyCert == null)
            {
                throw new NotSupportedException(
                    "Cannot use a public key without an issuer certificate with a private key.");
            }

            return CreateForMLDsaCore(null);
        }

        /// <inheritdoc/>
        public override Certificate CreateForMLDsa(X509SignatureGenerator generator)
        {
            if (generator == null)
            {
                throw new ArgumentNullException(nameof(generator));
            }

            if (m_mldsaPublicKey == null && IssuerCAKeyCert == null)
            {
                throw new NotSupportedException(
                    "Need an issuer certificate or a public key for a signature generator.");
            }

            return CreateForMLDsaCore(generator);
        }

        /// <inheritdoc/>
        public override ICertificateBuilderCreateForMLDsaAny SetMLDsaPublicKey(byte[] publicKey)
        {
            if (publicKey == null)
            {
                throw new ArgumentNullException(nameof(publicKey));
            }

#if NET10_0_OR_GREATER
            try
            {
                // validates the encoding and the key.
                // SYSLIB5006: the SubjectPublicKeyInfo members of MLDsa are
                // marked as experimental in .NET 10.
#pragma warning disable SYSLIB5006
                using var key = MLDsa.ImportSubjectPublicKeyInfo(publicKey);
#pragma warning restore SYSLIB5006
            }
            catch (Exception e)
            {
                throw new ArgumentException("Failed to decode the public key.", e);
            }

            m_mldsaPublicKey = (byte[])publicKey.Clone();
            return this;
#else
            throw new NotSupportedException("ML-DSA is not supported on this platform.");
#endif
        }

        /// <summary>
        /// Creates a certificate with a ML-DSA public key.
        /// </summary>
        /// <param name="generator">The generator that signs the certificate, or null
        /// to sign with the ML-DSA key of the issuer or with the new key.</param>
        /// <exception cref="NotSupportedException"></exception>
        /// <exception cref="CryptographicException"></exception>
        private Certificate CreateForMLDsaCore(X509SignatureGenerator? generator)
        {
            if (m_mldsaPublicKey == null && m_mldsaParameterSet == null)
            {
                throw new NotSupportedException(
                    "Need a public key or a ML-DSA parameter set to create the certificate.");
            }

#if NET10_0_OR_GREATER
            if (!MLDsa.IsSupported)
            {
                throw new NotSupportedException("ML-DSA is not supported on this platform.");
            }

            CreateDefaults();

            // SYSLIB5006: the ML-DSA members of CertificateRequest,
            // X509SignatureGenerator and X509Certificate2 and the
            // SubjectPublicKeyInfo members of MLDsa are marked as experimental
            // in .NET 10. They are the only platform API to create a
            // certificate with a ML-DSA key.
#pragma warning disable SYSLIB5006
            MLDsa? key = null;
            MLDsa? importedPublicKey = null;
            try
            {
                MLDsa publicKey;
                if (m_mldsaPublicKey != null)
                {
                    importedPublicKey = MLDsa.ImportSubjectPublicKeyInfo(m_mldsaPublicKey);
                    publicKey = importedPublicKey;
                }
                else
                {
                    key = MLDsa.GenerateKey(MLDsaUtils.GetAlgorithm(m_mldsaParameterSet!.Value));
                    publicKey = key;
                }

                var request = new CertificateRequest(SubjectName, publicKey);

                CreateX509Extensions(request, false, true);

                byte[] serialNumber = [.. ((IEnumerable<byte>)m_serialNumber!).Reverse()];

                X509Certificate2 signedCert;
                if (generator != null)
                {
                    signedCert = request.Create(
                        IssuerCAKeyCert?.SubjectName ?? SubjectName,
                        generator,
                        NotBefore,
                        NotAfter,
                        serialNumber);
                }
                else if (IssuerCAKeyCert != null)
                {
                    using MLDsa issuerKey = IssuerCAKeyCert.GetMLDsaPrivateKey() ??
                        throw new CryptographicException("ML-DSA private key not found in issuer certificate.");
                    signedCert = request.Create(
                        IssuerCAKeyCert.SubjectName,
                        X509SignatureGenerator.CreateForMLDsa(issuerKey),
                        NotBefore,
                        NotAfter,
                        serialNumber);
                }
                else
                {
                    signedCert = request.Create(
                        SubjectName,
                        X509SignatureGenerator.CreateForMLDsa(key ??
                            throw new CryptographicException("ML-DSA key pair is required.")),
                        NotBefore,
                        NotAfter,
                        serialNumber);
                }

                if (key == null)
                {
                    return Certificate.From(signedCert);
                }

                // as for RSA and ECDsa the certificate takes over the new key.
                using (signedCert)
                {
                    var result = Certificate.From(signedCert.CopyWithPrivateKey(key));
                    key = null;
                    return result;
                }
            }
            finally
            {
                key?.Dispose();
                importedPublicKey?.Dispose();
            }
#pragma warning restore SYSLIB5006
#else
            throw new NotSupportedException("ML-DSA is not supported on this platform.");
#endif
        }

        /// <inheritdoc/>
        public override ICertificateBuilderCreateForECDsaAny SetECDsaPublicKey(byte[] publicKey)
        {
            if (publicKey == null)
            {
                throw new ArgumentNullException(nameof(publicKey));
            }

            int bytes = 0;
            try
            {
                m_ecdsaPublicKey = ECDsa.Create();
#if NETFRAMEWORK
                if (Org.BouncyCastle.Security.PublicKeyFactory.CreateKey(publicKey)
                    is not Org.BouncyCastle.Crypto.Parameters.ECPublicKeyParameters asymmetricPubKeyParameters)
                {
                    throw new ArgumentException("Invalid public key format or key type.");
                }

                var asn1Obj = Asn1Object.FromByteArray(publicKey);
                var publicKeyInfo = SubjectPublicKeyInfo.GetInstance(asn1Obj);
                Asn1Encodable algParams = publicKeyInfo.Algorithm.Parameters;
                var x962Params = X962Parameters.GetInstance(algParams);

                var ecParameters = new ECParameters();

                Org.BouncyCastle.Crypto.Parameters.ECDomainParameters domainParameters =
                    asymmetricPubKeyParameters.Parameters;
                Org.BouncyCastle.Math.EC.ECPoint q = asymmetricPubKeyParameters.Q;
                // calculate keySize round up (bitLength + 7) / 8
                int keySizeBytes = (domainParameters.N.BitLength + 7) / 8;

                if (x962Params.IsNamedCurve)
                {
                    // Named
                    var namedCurveOid = (DerObjectIdentifier)x962Params.Parameters;
                    string curveName = namedCurveOid.Id;
                    ecParameters.Curve = ECCurve.CreateFromOid(new Oid(curveName));
                }
                else
                {
                    // Explicit parameters
                    byte[] a = X509Utils.PadWithLeadingZeros(
                        domainParameters.Curve.A.ToBigInteger().ToByteArrayUnsigned(),
                        keySizeBytes);
                    byte[] b = X509Utils.PadWithLeadingZeros(
                        domainParameters.Curve.B.ToBigInteger().ToByteArrayUnsigned(),
                        keySizeBytes);
                    ecParameters.Curve = X509Utils.IdentifyEccCurveByCoefficients(a, b);
                }

                byte[] x = X509Utils.PadWithLeadingZeros(
                    q.AffineXCoord.ToBigInteger().ToByteArrayUnsigned(),
                    keySizeBytes);
                byte[] y = X509Utils.PadWithLeadingZeros(
                    q.AffineYCoord.ToBigInteger().ToByteArrayUnsigned(),
                    keySizeBytes);
                // Use the Q point
                ecParameters.Q = new ECPoint { X = x, Y = y };

                m_ecdsaPublicKey.ImportParameters(ecParameters);
                bytes = publicKey.Length;

#else
                m_ecdsaPublicKey.ImportSubjectPublicKeyInfo(publicKey, out bytes);
#endif
                SetECCurve(m_ecdsaPublicKey.ExportParameters(false).Curve);
            }
            catch (Exception e)
            {
                throw new ArgumentException("Failed to decode the public key.", e);
            }

            if (publicKey.Length != bytes)
            {
                throw new ArgumentException("Decoded the public key but extra bytes were found.");
            }
            return this;
        }

        /// <inheritdoc/>
        public override ICertificateBuilderCreateForRSAAny SetRSAPublicKey(byte[] publicKey)
        {
            if (publicKey == null)
            {
                throw new ArgumentNullException(nameof(publicKey));
            }

            int bytes = 0;
            try
            {
#if NETFRAMEWORK
                m_rsaPublicKey = X509Utils.SetRSAPublicKey(publicKey);
                bytes = publicKey.Length;
#else
                m_rsaPublicKey = RSA.Create();
                m_rsaPublicKey.ImportSubjectPublicKeyInfo(publicKey, out bytes);
#endif
            }
            catch (Exception e)
            {
                throw new ArgumentException("Failed to decode the public key.", e);
            }

            if (publicKey.Length != bytes)
            {
                throw new ArgumentException("Decoded the public key but extra bytes were found.");
            }
            return this;
        }

        /// <summary>
        /// Create some defaults needed to build the certificate.
        /// </summary>
        private void CreateDefaults()
        {
            if (!m_presetSerial)
            {
                NewSerialNumber();
            }
            m_presetSerial = false;

            ValidateSettings();
        }

        /// <summary>
        /// Create the X509 extensions to build the certificate.
        /// </summary>
        /// <param name="request">A certificate request.</param>
        /// <param name="forECDsa">If the certificate is for ECDsa, not RSA.</param>
        /// <param name="forMLDsa">If the certificate is for ML-DSA, not RSA or ECDsa.</param>
        private void CreateX509Extensions(CertificateRequest request, bool forECDsa, bool forMLDsa = false)
        {
            // Basic Constraints
            if (m_extensions.FindExtension<X509BasicConstraintsExtension>() == null)
            {
                X509BasicConstraintsExtension bc = GetBasicContraints();
                request.CertificateExtensions.Add(bc);
            }

            // Subject Key Identifier
            var ski = new X509SubjectKeyIdentifierExtension(
                request.PublicKey,
                X509SubjectKeyIdentifierHashAlgorithm.Sha1,
                false);
            if (m_extensions.FindExtension<X509SubjectKeyIdentifierExtension>() == null)
            {
                request.CertificateExtensions.Add(ski);
            }

            // Authority Key Identifier
            if (m_extensions.FindExtension<X509AuthorityKeyIdentifierExtension>() == null)
            {
                X509Extension authorityKeyIdentifier =
                    IssuerCAKeyCert != null
                        ? IssuerCAKeyCert.BuildAuthorityKeyIdentifier()
                        : new X509AuthorityKeyIdentifierExtension(
                            ski.SubjectKeyIdentifier.FromHexString() ?? [],
                            IssuerName,
                            m_serialNumber!);
                request.CertificateExtensions.Add(authorityKeyIdentifier);
            }

            // Key usage extensions
            if (m_extensions.FindExtension<X509KeyUsageExtension>() == null)
            {
                X509KeyUsageFlags keyUsageFlags;
                if (m_isCA)
                {
                    keyUsageFlags =
                        X509KeyUsageFlags.DigitalSignature |
                        X509KeyUsageFlags.KeyCertSign |
                        X509KeyUsageFlags.CrlSign;
                }
                else
                {
                    if (forMLDsa)
                    {
                        // Key Usage for ML-DSA: a signature key that cannot be used for
                        // key agreement or encipherment (RFC 9881 section 5).
                        keyUsageFlags =
                            X509KeyUsageFlags.DigitalSignature |
                            X509KeyUsageFlags.NonRepudiation;
                    }
                    else if (forECDsa)
                    {
                        // Key Usage for ECDsa
                        keyUsageFlags =
                            X509KeyUsageFlags.DigitalSignature |
                            X509KeyUsageFlags.NonRepudiation |
                            X509KeyUsageFlags.KeyAgreement;
                    }
                    else
                    {
                        // Key usage for RSA
                        keyUsageFlags =
                            X509KeyUsageFlags.DataEncipherment |
                            X509KeyUsageFlags.KeyEncipherment |
                            X509KeyUsageFlags.DigitalSignature |
                            X509KeyUsageFlags.NonRepudiation;
                    }
                    if (IssuerCAKeyCert == null)
                    {
                        // self signed case
                        keyUsageFlags |= X509KeyUsageFlags.KeyCertSign;
                    }
                }

                request.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsageFlags, true));
            }

            if (!m_isCA &&
                !forECDsa &&
                !forMLDsa &&
                m_extensions.FindExtension<X509EnhancedKeyUsageExtension>() == null)
            {
                // Enhanced key usage
                request.CertificateExtensions.Add(
                    new X509EnhancedKeyUsageExtension(
                        [new Oid(Oids.ServerAuthentication), new Oid(Oids.ClientAuthentication)],
                        true));
            }

            foreach (X509Extension extension in m_extensions)
            {
                request.CertificateExtensions.Add(extension);
            }
        }

        /// <summary>
        /// Set the basic constraints for various cases.
        /// </summary>
        private X509BasicConstraintsExtension GetBasicContraints()
        {
            // Basic constraints
            if (!m_isCA && IssuerCAKeyCert == null)
            {
                // see Mantis https://mantis.opcfoundation.org/view.php?id=8370
                // self signed application certificates shall set the CA bit to false
                return new X509BasicConstraintsExtension(false, false, 0, true);
            }
            else if (m_isCA && m_pathLengthConstraint >= 0)
            {
                // CA with constraints
                return new X509BasicConstraintsExtension(true, true, m_pathLengthConstraint, true);
            }
            else
            {
                return new X509BasicConstraintsExtension(m_isCA, false, 0, true);
            }
        }
    }
}
