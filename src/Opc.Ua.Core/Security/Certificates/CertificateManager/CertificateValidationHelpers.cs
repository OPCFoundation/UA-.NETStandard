// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua
{
    /// <summary>
    /// Static helpers for certificate validation. These helpers were
    /// previously private/internal members of the legacy
    /// <c>CertificateValidator</c> class; they are exposed here so that
    /// modern callers (e.g. <see cref="CertificateValidationCore"/>,
    /// <see cref="CertificateValidationExtensions"/>) can share them
    /// without depending on the obsolete type.
    /// </summary>
    public static class CertificateValidationHelpers
    {
        /// <summary>
        /// Dictionary of named curves and their bit sizes.
        /// </summary>
        internal static readonly Dictionary<string, int> NamedCurveBitSizes = new()
        {
            // NIST Curves
            { ECCurve.NamedCurves.nistP256.Oid.Value ?? "1.2.840.10045.3.1.7", 256 }, // NIST P-256
            { ECCurve.NamedCurves.nistP384.Oid.Value ?? "1.3.132.0.34", 384 }, // NIST P-384
            { ECCurve.NamedCurves.nistP521.Oid.Value ?? "1.3.132.0.35", 521 }, // NIST P-521
            // Brainpool Curves
            { ECCurve.NamedCurves.brainpoolP256r1.Oid.Value ?? "1.3.36.3.3.2.8.1.1.7", 256 }, // BrainpoolP256r1
            { ECCurve.NamedCurves.brainpoolP384r1.Oid.Value ?? "1.3.36.3.3.2.8.1.1.11", 384 } // BrainpoolP384r1
        };

        /// <summary>
        /// Builds a validation certificate collection from the TLS leaf certificate and chain.
        /// </summary>
        /// <param name="certificate">The TLS leaf certificate.</param>
        /// <param name="chain">The TLS chain, if the platform supplied one.</param>
        /// <param name="emptyChainHandling">How to handle a non-null chain with no elements.</param>
        /// <returns>
        /// A certificate collection that owns DER copies of the platform certificates.
        /// </returns>
        internal static CertificateCollection BuildValidationCertificateCollection(
            X509Certificate? certificate,
            X509Chain? chain,
            EmptyChainHandling emptyChainHandling = EmptyChainHandling.FallbackToLeafCertificate)
        {
            return BuildValidationCertificateCollection(
                certificate,
                chain,
                CreateCertificateFromRawData,
                emptyChainHandling);
        }

        /// <summary>
        /// Builds a validation certificate collection using the supplied factory.
        /// </summary>
        /// <param name="certificate">The TLS leaf certificate.</param>
        /// <param name="chain">The TLS chain, if the platform supplied one.</param>
        /// <param name="createCertificate">The factory that creates owned certificates.</param>
        /// <param name="emptyChainHandling">How to handle a non-null chain with no elements.</param>
        /// <returns>
        /// A certificate collection that owns the certificates created by the factory.
        /// </returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="createCertificate"/> compares equal to <see langword="null"/>.
        /// </exception>
        internal static CertificateCollection BuildValidationCertificateCollection(
            X509Certificate? certificate,
            X509Chain? chain,
            Func<X509Certificate, Certificate> createCertificate,
            EmptyChainHandling emptyChainHandling = EmptyChainHandling.FallbackToLeafCertificate)
        {
            if (createCertificate == null)
            {
                throw new ArgumentNullException(nameof(createCertificate));
            }

            var validationChain = new CertificateCollection();
            try
            {
                if (chain?.ChainElements != null)
                {
                    if (chain.ChainElements.Count > 0)
                    {
                        foreach (X509ChainElement element in chain.ChainElements)
                        {
                            using Certificate chainCertificate = createCertificate(element.Certificate);
                            validationChain.Add(chainCertificate);
                        }
                    }
                    else if (certificate != null &&
                        emptyChainHandling == EmptyChainHandling.FallbackToLeafCertificate)
                    {
                        using Certificate serverCertificate = createCertificate(certificate);
                        validationChain.Add(serverCertificate);
                    }
                }
                else if (certificate != null)
                {
                    using Certificate serverCertificate = createCertificate(certificate);
                    validationChain.Add(serverCertificate);
                }

                return validationChain;
            }
            catch
            {
                validationChain.Dispose();
                throw;
            }
        }

        private static Certificate CreateCertificateFromRawData(X509Certificate certificate)
        {
            return Certificate.FromRawData(certificate.GetRawCertData());
        }

        internal enum EmptyChainHandling
        {
            FallbackToLeafCertificate,
            PreserveEmptyChain
        }

        /// <summary>
        /// Returns if a certificate is signed with a SHA1 algorithm.
        /// </summary>
        internal static bool IsSHA1SignatureAlgorithm(Oid oid)
        {
            return oid.Value
                is "1.3.14.3.2.29"
                    or // sha1RSA
                    "1.2.840.10040.4.3"
                    or // sha1DSA
                    Oids.ECDsaWithSha1
                    or // sha1ECDSA
                    "1.2.840.113549.1.1.5"
                    or // sha1RSA
                    "1.3.14.3.2.13"
                    or // sha1DSA
                    "1.3.14.3.2.27"; // dsaSHA1
        }

        /// <summary>
        /// Returns if a self signed certificate is properly signed.
        /// </summary>
        internal static bool IsSignatureValid(Certificate cert)
        {
            return X509Utils.VerifySelfSigned(cert);
        }

        /// <summary>
        /// Checks the signature of <paramref name="certificate"/> with the public key of
        /// <paramref name="issuer"/>.
        /// </summary>
        /// <param name="certificate">The certificate whose signature is checked.</param>
        /// <param name="issuer">The certificate of the signer.</param>
        /// <returns>
        /// Whether the signature matches, or null if it cannot be checked, for example
        /// because the signature algorithm is not supported.
        /// </returns>
        internal static bool? CheckSignature(Certificate certificate, Certificate issuer)
        {
            try
            {
                var signature = new X509Signature(certificate.RawData);
                using X509Certificate2 signer = issuer.AsX509Certificate2();
                return signature.Verify(signer) &&
                    (!X509PfxUtils.IsECDsaSignature(certificate) || HasPositiveIntegers(signature.Signature));
            }
            catch (AsnContentException)
            {
                // The value is not an encoded ECDSA signature.
                return false;
            }
            catch (Exception ex) when (ex is CryptographicException or NotSupportedException)
            {
                return null;
            }
        }

        /// <summary>
        /// Returns whether r and s of an ECDSA signature are positive, as platform chain engines
        /// require. <see cref="X509Signature"/> reads them as unsigned: it also checks revocation
        /// lists, and a list it refused would no longer revoke any certificate.
        /// </summary>
        private static bool HasPositiveIntegers(byte[] signature)
        {
            AsnReader reader = new AsnReader(signature, AsnEncodingRules.DER).ReadSequence();
            int firstSignBit = reader.ReadIntegerBytes().Span[0] & 0x80;
            return firstSignBit == 0 && (reader.ReadIntegerBytes().Span[0] & 0x80) == 0;
        }

        /// <summary>
        /// Returns whether a certificate that acts as an Issuer/CA in a chain
        /// asserts the KeyUsage required by OPC UA for CA Certificates.
        /// </summary>
        /// <remarks>
        /// OPC 10000-6 (Mappings) §6.2.4, Table 52 (Issuer Certificate)
        /// requires CA Certificates to carry a KeyUsage extension that asserts
        /// both keyCertSign and cRLSign. A CA whose KeyUsage extension is absent
        /// yields <see cref="X509KeyUsageFlags.None"/> and therefore also fails
        /// this check. OPC 10000-4 (Services) §6.1.3, Table 100
        /// ("Certificate Usage") maps a mismatch to the (suppressible)
        /// Bad_CertificateIssuerUseNotAllowed status. This has to be verified
        /// explicitly because the platform X509Chain does not reject a CA whose
        /// KeyUsage extension is absent (RFC 5280 §4.2.1.3: absence implies no
        /// usage restriction).
        /// </remarks>
        /// <param name="certificate">The issuer/CA certificate to check.</param>
        /// <returns>
        /// True if both keyCertSign and cRLSign are asserted; otherwise false.
        /// </returns>
        internal static bool HasRequiredIssuerKeyUsage(Certificate certificate)
        {
            const X509KeyUsageFlags required =
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign;
            return (X509Utils.GetKeyUsage(certificate) & required) == required;
        }

        /// <summary>
        /// Find the domain in a certificate in the
        /// endpoint that was used to connect a session.
        /// </summary>
        /// <param name="serverCertificate">The server certificate which is tested for domain names.</param>
        /// <param name="endpointUrl">The endpoint Url which was used to connect.</param>
        /// <returns>True if domain was found.</returns>
        internal static bool FindDomain(Certificate serverCertificate, Uri endpointUrl)
        {
            bool domainFound = false;

            // check the certificate domains.
            ArrayOf<string> domains = X509Utils.GetDomainsFromCertificate(serverCertificate);

            if (!domains.IsEmpty)
            {
                string hostname;
                string dnsHostName = hostname = endpointUrl.IdnHost;
                bool isLocalHost = false;
                if (endpointUrl.HostNameType == UriHostNameType.Dns)
                {
                    if (string.Equals(dnsHostName, "localhost", StringComparison.OrdinalIgnoreCase))
                    {
                        isLocalHost = true;
                    }
                    else
                    {
                        // strip domain names from hostname
                        hostname = dnsHostName.Split('.')[0];
                    }
                }
                else
                {
                    // dnsHostname is a IPv4 or IPv6 address
                    // normalize ip addresses, cert parser returns normalized addresses
                    hostname = Utils.NormalizedIPAddress(dnsHostName);
                    if (hostname is "127.0.0.1" or "::1")
                    {
                        isLocalHost = true;
                    }
                }

                if (isLocalHost)
                {
                    dnsHostName = Utils.GetFullQualifiedDomainName();
                    hostname = Utils.GetHostName();
                }

                for (int ii = 0; ii < domains.Count; ii++)
                {
                    if (string.Equals(hostname, domains[ii], StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(dnsHostName, domains[ii], StringComparison.OrdinalIgnoreCase))
                    {
                        domainFound = true;
                        break;
                    }
                }
            }
            return domainFound;
        }

        /// <summary>
        /// Returns if the certificate is secure enough for the profile.
        /// </summary>
        /// <param name="certificate">The certificate to check.</param>
        /// <param name="requiredKeySizeInBits">The required key size in bits.</param>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="NotSupportedException"></exception>
        public static bool IsECSecureForProfile(
            Certificate certificate,
            int requiredKeySizeInBits)
        {
            using ECDsa ecdsa =
                certificate.GetECDsaPublicKey()
                ?? throw new ArgumentException("Certificate does not contain an ECC public key");

            if (ecdsa.KeySize != 0)
            {
                return ecdsa.KeySize >= requiredKeySizeInBits;
            }
            ECCurve curve = ecdsa.ExportParameters(false).Curve;

            if (curve.IsNamed)
            {
                if (NamedCurveBitSizes.TryGetValue(curve.Oid.Value!, out int curveSize))
                {
                    return curveSize >= requiredKeySizeInBits;
                }
                throw new NotSupportedException($"Unknown named curve: {curve.Oid.Value}");
            }

            throw new NotSupportedException("Unsupported curve type.");
        }

        /// <summary>
        /// Validates that the application URI in the supplied
        /// <paramref name="serverCertificate"/> matches the application URI
        /// in the endpoint description.
        /// </summary>
        /// <param name="serverCertificate">The server certificate.</param>
        /// <param name="endpoint">The endpoint used to connect.</param>
        /// <returns>
        /// <see cref="ServiceResult.Good"/> on success; otherwise a
        /// <see cref="StatusCodes.BadCertificateUriInvalid"/> result
        /// describing the mismatch.
        /// </returns>
        public static ServiceResult ValidateServerCertificateApplicationUri(
            Certificate serverCertificate,
            ConfiguredEndpoint endpoint)
        {
            string? applicationUri = endpoint?.Description?.Server?.ApplicationUri;

            // check that an ApplicatioUri is specified for the Endpoint
            if (string.IsNullOrEmpty(applicationUri))
            {
                return ServiceResult.Create(
                    StatusCodes.BadCertificateUriInvalid,
                    "Server did not return an ApplicationUri in the EndpointDescription.");
            }

            // Check if the application URI matches any URI in the certificate
            // and get the list of certificate URIs in a single call
            if (!X509Utils.CompareApplicationUriWithCertificate(
                serverCertificate,
                applicationUri!,
                out IReadOnlyList<string> certificateApplicationUris))
            {
                if (certificateApplicationUris.Count == 0)
                {
                    return ServiceResult.Create(
                        StatusCodes.BadCertificateUriInvalid,
                        "The Server Certificate ({0}) does not contain an applicationUri.",
                        serverCertificate.Subject);
                }

                return ServiceResult.Create(
                    StatusCodes.BadCertificateUriInvalid,
                    "The Application in the EndpointDescription ({0}) is not in the Server Certificate ({1}).",
                    applicationUri!, serverCertificate.Subject);
            }

            return ServiceResult.Good;
        }
    }
}
