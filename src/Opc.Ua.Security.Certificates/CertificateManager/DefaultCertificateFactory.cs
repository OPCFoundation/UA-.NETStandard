// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Opc.Ua.Security.Certificates
{
    /// <summary>
    /// Default implementation of <see cref="ICertificateFactory"/> that
    /// delegates to the types available in the Security.Certificates library.
    /// </summary>
    public sealed class DefaultCertificateFactory : ICertificateFactory
    {
        /// <summary>
        /// Gets the shared singleton instance of <see cref="DefaultCertificateFactory"/>.
        /// </summary>
        /// <remarks>
        /// Use this singleton when no dependency-injected <see cref="ICertificateFactory"/>
        /// is available. The default factory is stateless and safe to share
        /// across threads.
        /// </remarks>
        public static ICertificateFactory Instance { get; } = new DefaultCertificateFactory();

        /// <inheritdoc/>
        public Certificate CreateFromRawData(ReadOnlyMemory<byte> encodedData)
        {
            return Certificate.FromRawData(encodedData.ToArray());
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Accepts at most 16 DER-encoded certificates and releases the parsed prefix on failure.
        /// </remarks>
        public CertificateCollection ParseChainBlob(ReadOnlyMemory<byte> chainBlob)
        {
            CertificateCollection? collection = [];
            try
            {
                int offset = 0;
                while (offset < chainBlob.Length)
                {
                    if (collection.Count >= 16)
                    {
                        throw new CryptographicException("The certificate chain exceeds 16 certificates.");
                    }

                    Asn1Tag tag = AsnDecoder.ReadEncodedValue(
                        chainBlob.Span[offset..], AsnEncodingRules.DER,
                        out _, out _, out int encodedLength);
                    if (!tag.HasSameClassAndValue(Asn1Tag.Sequence) || !tag.IsConstructed)
                    {
                        throw new CryptographicException("The certificate is not an ASN.1 sequence.");
                    }
                    ReadOnlyMemory<byte> certBlob = chainBlob.Slice(offset, encodedLength);
                    using var cert = Certificate.FromRawData(certBlob);
                    collection.Add(cert);
                    offset += certBlob.Length;
                }

                CertificateCollection result = collection;
                collection = null;
                return result;
            }
            catch (AsnContentException exception)
            {
                throw new CryptographicException("Failed to decode the X509 sequence.", exception);
            }
            finally
            {
                collection?.Dispose();
            }
        }

        /// <inheritdoc/>
        public ICertificateBuilder CreateCertificate(string subjectName)
        {
            return CertificateBuilder.Create(subjectName);
        }

        /// <inheritdoc/>
        public ICertificateBuilder CreateApplicationCertificate(
            string applicationUri,
            string applicationName,
            string subjectName,
            IReadOnlyList<string>? domainNames = null)
        {
            ICertificateBuilder builder = CertificateBuilder.Create(subjectName);

            if (applicationUri != null || (domainNames != null && domainNames.Count > 0))
            {
                string[] applicationUris = applicationUri != null
                    ? [applicationUri]
                    : [];
                builder.AddExtension(
                    new X509SubjectAltNameExtension(
                        applicationUris,
                        domainNames ?? []));
            }

            return builder;
        }

        /// <inheritdoc/>
        public byte[] CreateSigningRequest(
            Certificate certificate,
            IReadOnlyList<string>? domainNames = null)
        {
            return CreateSigningRequest(certificate, certificate.SubjectName, domainNames);
        }

        /// <summary>
        /// Creates a signing request using the existing key and an explicit subject.
        /// </summary>
        /// <exception cref="NotSupportedException">The required RSA or ECDsa key is not available.</exception>
        /// <exception cref="CryptographicException">The certificate's signature algorithm has no OID.</exception>
        internal static byte[] CreateSigningRequest(
            Certificate certificate,
            X500DistinguishedName subjectName,
            IReadOnlyList<string>? domainNames)
        {
            if (!certificate.HasPrivateKey)
            {
                throw new NotSupportedException(
                    "Need a certificate with a private key.");
            }

#if NET10_0_OR_GREATER
            if (MLDsaUtils.IsMLDsaPublicKey(certificate))
            {
                return CreateMLDsaSigningRequest(certificate, subjectName, domainNames);
            }
#endif

            bool isECDsa = X509PfxUtils.IsECDsaSignature(certificate);
            CertificateRequest request;
            using RSA? rsaPublicKey = !isECDsa ? certificate.GetRSAPublicKey() : null;
            using ECDsa? ecDsaPublicKey = isECDsa ? certificate.GetECDsaPublicKey() : null;

            if (!isECDsa)
            {
                request = new CertificateRequest(
                    subjectName,
                    rsaPublicKey ?? throw new NotSupportedException("The certificate does not contain an RSA public key."),
                    Oids.GetHashAlgorithmName(certificate.SignatureAlgorithm.Value ??
                        throw new CryptographicException("Signature algorithm OID value is null.")),
                    RSASignaturePadding.Pkcs1);
            }
            else
            {
                request = new CertificateRequest(
                    subjectName,
                    ecDsaPublicKey ?? throw new NotSupportedException("The certificate does not contain an ECDsa public key."),
                    Oids.GetHashAlgorithmName(certificate.SignatureAlgorithm.Value ??
                        throw new CryptographicException("Signature algorithm OID value is null.")));
            }

            request.CertificateExtensions.Add(
                CreateSigningRequestSubjectAltName(certificate, domainNames));

            if (!isECDsa)
            {
                using RSA rsa = certificate.GetRSAPrivateKey()
                    ?? throw new NotSupportedException(
                        "The certificate does not contain an RSA private key.");
                var generator =
                    X509SignatureGenerator.CreateForRSA(
                        rsa, RSASignaturePadding.Pkcs1);
                return request.CreateSigningRequest(generator);
            }
            else
            {
                using ECDsa key = certificate.GetECDsaPrivateKey()
                    ?? throw new NotSupportedException(
                        "The certificate does not contain an ECDsa private key.");
                var generator =
                    X509SignatureGenerator.CreateForECDsa(key);
                return request.CreateSigningRequest(generator);
            }
        }

        /// <summary>
        /// Creates the subject alternative name of a signing request from the
        /// application URIs and the domain names of the existing certificate
        /// and the additional domain names.
        /// </summary>
        private static X509Extension CreateSigningRequestSubjectAltName(
            Certificate certificate,
            IReadOnlyList<string>? domainNames)
        {
            // Collect domain names from the existing certificate.
            List<string> domainNameList = domainNames != null
                ? [.. domainNames]
                : [];

            X509SubjectAltNameExtension? alternateName =
                certificate.FindExtension<X509SubjectAltNameExtension>();

            if (alternateName != null)
            {
                foreach (string name in alternateName.DomainNames)
                {
                    if (!domainNameList.Any(
                        s => s.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    {
                        domainNameList.Add(name);
                    }
                }

                foreach (string ipAddress in alternateName.IPAddresses)
                {
                    if (!domainNameList.Any(
                        s => s.Equals(
                            ipAddress, StringComparison.OrdinalIgnoreCase)))
                    {
                        domainNameList.Add(ipAddress);
                    }
                }
            }

            // Collect application URIs from the existing certificate.
            IReadOnlyList<string> applicationUris = alternateName?.Uris
                ?? [];

            // Subject Alternative Name
            var subjectAltName = new X509SubjectAltNameExtension(
                applicationUris, domainNameList);
            return new X509Extension(subjectAltName, false);
        }

#if NET10_0_OR_GREATER
        /// <summary>
        /// Creates a signing request with the existing ML-DSA key and an explicit subject.
        /// </summary>
        /// <exception cref="NotSupportedException">The ML-DSA private key is not available.</exception>
        private static byte[] CreateMLDsaSigningRequest(
            Certificate certificate,
            X500DistinguishedName subjectName,
            IReadOnlyList<string>? domainNames)
        {
            using MLDsa key = certificate.GetMLDsaPrivateKey()
                ?? throw new NotSupportedException(
                    "The certificate does not contain a ML-DSA private key.");

            // SYSLIB5006: the ML-DSA members of CertificateRequest and
            // X509SignatureGenerator are marked as experimental in .NET 10.
#pragma warning disable SYSLIB5006
            var request = new CertificateRequest(subjectName, key);
            request.CertificateExtensions.Add(
                CreateSigningRequestSubjectAltName(certificate, domainNames));
            return request.CreateSigningRequest(X509SignatureGenerator.CreateForMLDsa(key));
#pragma warning restore SYSLIB5006
        }
#endif

        /// <inheritdoc/>
        public Certificate CreateWithPEMPrivateKey(
            Certificate certificate,
            byte[] pemDataBlob,
            ReadOnlySpan<char> password = default)
        {
            // CA2000: ownership of the CopyWithPrivateKey result transfers
            // directly to DetachFromSourceKey, which disposes it (via its
            // own `using`) once the independent PFX round-trip copy has
            // been produced; the analyzer cannot see across that boundary.
#pragma warning disable CA2000
#if NET10_0_OR_GREATER
            if (MLDsaUtils.IsMLDsaPublicKey(certificate))
            {
                using MLDsa mldsaPrivateKey =
                    PEMReader.ImportMLDsaPrivateKeyFromPEM(
                        pemDataBlob, password);
                using var mldsaCert = Certificate.FromRawData(certificate.RawData);
                return DetachFromSourceKey(mldsaCert.CopyWithPrivateKey(mldsaPrivateKey));
            }
#endif

            if (X509PfxUtils.IsECDsaSignature(certificate))
            {
                using ECDsa ecdsaPrivateKey =
                    PEMReader.ImportECDsaPrivateKeyFromPEM(
                        pemDataBlob, password);
                using var cert = Certificate.FromRawData(certificate.RawData);
                return DetachFromSourceKey(cert.CopyWithPrivateKey(ecdsaPrivateKey));
            }

            using RSA rsaPrivateKey =
                PEMReader.ImportRsaPrivateKeyFromPEM(pemDataBlob, password);
            using var rsaCert = Certificate.FromRawData(certificate.RawData);
            return DetachFromSourceKey(rsaCert.CopyWithPrivateKey(rsaPrivateKey));
#pragma warning restore CA2000
        }

        /// <inheritdoc/>
        public Certificate CreateWithPrivateKey(
            Certificate certificate,
            Certificate certificateWithPrivateKey)
        {
            if (!certificateWithPrivateKey.HasPrivateKey)
            {
                throw new NotSupportedException(
                    "Need a certificate with a private key.");
            }

            // CA2000: ownership of the CopyWithPrivateKey result transfers
            // directly to DetachFromSourceKey, which disposes it (via its
            // own `using`) once the independent PFX round-trip copy has
            // been produced; the analyzer cannot see across that boundary.
#pragma warning disable CA2000
            // Some platforms (observed on .NET Framework) restrict raw
            // private-key parameter export on ephemeral CNG keys, which
            // CopyWithPrivateKey needs internally. Re-importing the
            // caller-supplied source certificate through a PFX round trip
            // first — via AddRef so the caller's own reference is
            // untouched — guarantees the extracted key supports export
            // regardless of how certificateWithPrivateKey was originally
            // loaded.
            using Certificate normalizedSource = DetachFromSourceKey(certificateWithPrivateKey.AddRef());

#if NET10_0_OR_GREATER
            if (MLDsaUtils.IsMLDsaPublicKey(certificate))
            {
                if (!MLDsaUtils.VerifyKeyPair(
                    certificate, normalizedSource))
                {
                    throw new NotSupportedException(
                        "The public and the private key pair doesn't match.");
                }

                using MLDsa privateKey =
                    normalizedSource.GetMLDsaPrivateKey()
                    ?? throw new NotSupportedException(
                        "The certificate does not contain a ML-DSA private key.");
                return DetachFromSourceKey(certificate.CopyWithPrivateKey(privateKey));
            }
#endif

            if (X509PfxUtils.IsECDsaSignature(certificate))
            {
                if (!X509PfxUtils.VerifyECDsaKeyPair(
                    certificate, normalizedSource))
                {
                    throw new NotSupportedException(
                        "The public and the private key pair doesn't match.");
                }

                using ECDsa privateKey =
                    normalizedSource.GetECDsaPrivateKey()
                    ?? throw new NotSupportedException(
                        "The certificate does not contain an ECDsa private key.");
                return DetachFromSourceKey(certificate.CopyWithPrivateKey(privateKey));
            }
            else
            {
                if (!X509PfxUtils.VerifyRSAKeyPair(
                    certificate, normalizedSource))
                {
                    throw new NotSupportedException(
                        "The public and the private key pair doesn't match.");
                }

                using RSA privateKey =
                    normalizedSource.GetRSAPrivateKey()
                    ?? throw new NotSupportedException(
                        "The certificate does not contain an RSA private key.");
                return DetachFromSourceKey(certificate.CopyWithPrivateKey(privateKey));
            }
#pragma warning restore CA2000
        }

        /// <summary>
        /// Detaches a certificate's private key from whatever RSA/ECDsa key
        /// object was combined into it via <c>X509Certificate2.CopyWithPrivateKey</c>
        /// (or the ECDsa overload).
        /// </summary>
        /// <remarks>
        /// <c>CopyWithPrivateKey</c> does not deep-copy the supplied key:
        /// the returned certificate can share the underlying (possibly
        /// ephemeral) native key handle with the caller-supplied key
        /// object. Since every caller of <see cref="CreateWithPrivateKey"/>
        /// and <see cref="CreateWithPEMPrivateKey"/> disposes that source
        /// key immediately (typically via a <c>using</c> statement around
        /// the call), the combined certificate's private key can otherwise
        /// fail with a "Keyset does not exist" <see cref="CryptographicException"/>
        /// the moment it is used — most commonly observed on Windows with
        /// ephemeral CNG keys. Round-tripping through an in-memory PFX
        /// export/import while the source key is still alive produces a
        /// certificate whose private key is fully independent, mirroring
        /// the technique <c>X509Utils.CreateCopyWithPrivateKey</c> already
        /// uses for the same reason.
        /// </remarks>
        private static Certificate DetachFromSourceKey(Certificate combined)
        {
            using (combined)
            {
                char[] passcode = CreateTransientPassword();
                try
                {
                    // CA2000: ownership of the loaded X509Certificate2 transfers
                    // to the Certificate wrapper returned here; it is disposed
                    // together with that wrapper by the caller.
#pragma warning disable CA2000
                    return Certificate.From(X509CertificateLoader.LoadPkcs12(
                        combined.Export(X509ContentType.Pfx, passcode),
                        passcode,
                        X509KeyStorageFlags.Exportable));
#pragma warning restore CA2000
                }
                catch (CryptographicException)
                {
                    // The key is not extractable, which means it is not an
                    // ephemeral handle owned by a soon to be disposed caller but
                    // a key that lives elsewhere: in a TPM, an HSM, a PKCS#11
                    // token or a remote key service. There is nothing to detach,
                    // and the certificate is already safe to hand on.
                    return combined.AddRef();
                }
                finally
                {
                    Array.Clear(passcode, 0, passcode.Length);
                }
            }
        }

        /// <summary>
        /// Creates a short-lived random passphrase used only to shepherd a
        /// certificate through the in-memory PFX round trip performed by
        /// <see cref="DetachFromSourceKey"/>. The passphrase never leaves
        /// this process and is cleared immediately after use.
        /// </summary>
        private static char[] CreateTransientPassword()
        {
            const int length = 18;
            byte[] tokenBuffer = new byte[length];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(tokenBuffer);
            }

            char[] passcode = Convert.ToBase64String(tokenBuffer).ToCharArray();
            Array.Clear(tokenBuffer, 0, tokenBuffer.Length);
            return passcode;
        }
    }
}
