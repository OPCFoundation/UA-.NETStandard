// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua
{
    /// <summary>
    /// Migration shims for the <see cref="CertificateFactory"/> statics
    /// removed in 2.1.
    /// </summary>
    public static class CertificateFactoryShims
    {
        extension(CertificateFactory)
        {
            /// <summary>
            /// Creates a certificate from its DER encoding.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use Create without useCache parameter" +
                MigrationShim.Guide)]
            public static Certificate Create(ReadOnlyMemory<byte> encodedData, bool useCache)
            {
                _ = useCache;
                return DefaultCertificateFactory.Instance.CreateFromRawData(encodedData);
            }

            /// <summary>
            /// Creates a certificate from its DER encoding.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use Certificate.FromRawData or ICertificateFactory.CreateFromRawData (DefaultCertificateFactory.Instance) instead." +
                MigrationShim.Guide)]
            public static Certificate Create(ReadOnlyMemory<byte> encodedData)
            {
                return DefaultCertificateFactory.Instance.CreateFromRawData(encodedData);
            }

            /// <summary>
            /// Returns the certificate.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "This method just returns the certificate and can be removed" +
                MigrationShim.Guide)]
            public static Certificate Load(Certificate certificate, bool ensurePrivateKeyAccessible)
            {
                _ = ensurePrivateKeyAccessible;
                return certificate;
            }

            /// <summary>
            /// Creates a certificate builder for a subject name.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use ICertificateFactory.CreateCertificate for new code." +
                MigrationShim.Guide)]
            public static ICertificateBuilder CreateCertificate(string subjectName)
            {
                return DefaultCertificateFactory.Instance.CreateCertificate(subjectName);
            }

            /// <summary>
            /// Creates a certificate builder for an application certificate.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use ICertificateFactory.CreateApplicationCertificate for new code." +
                MigrationShim.Guide)]
            public static ICertificateBuilder CreateCertificate(
                string applicationUri,
                string applicationName,
                string subjectName,
                ArrayOf<string> domainNames = default)
            {
                return DefaultCertificateFactory.Instance.CreateApplicationCertificate(
                    applicationUri,
                    applicationName,
                    subjectName,
                    domainNames.ToArray());
            }

            /// <summary>
            /// Revokes certificates and returns the merged CRL of the issuer,
            /// valid for 12 months.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use ICertificateIssuer.RevokeCertificates for new code." +
                MigrationShim.Guide)]
            public static X509CRL RevokeCertificate(
                Certificate issuerCertificate,
                X509CRLCollection issuerCrls,
                CertificateCollection revokedCertificates)
            {
                DateTime now = DateTime.UtcNow;
                return DefaultCertificateIssuer.Instance.RevokeCertificates(
                    issuerCertificate,
                    issuerCrls,
                    revokedCertificates,
                    now,
                    now.AddMonths(12));
            }

            /// <summary>
            /// Revokes certificates and returns the merged CRL of the issuer.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use ICertificateIssuer.RevokeCertificates for new code." +
                MigrationShim.Guide)]
            public static X509CRL RevokeCertificate(
                Certificate issuerCertificate,
                X509CRLCollection issuerCrls,
                CertificateCollection revokedCertificates,
                DateTime thisUpdate,
                DateTime nextUpdate)
            {
                return DefaultCertificateIssuer.Instance.RevokeCertificates(
                    issuerCertificate,
                    issuerCrls,
                    revokedCertificates,
                    thisUpdate,
                    nextUpdate);
            }

            /// <summary>
            /// Combines a certificate with a PEM encoded private key.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use ICertificateFactory.CreateWithPEMPrivateKey (DefaultCertificateFactory.Instance) for new code." +
                MigrationShim.Guide)]
            public static Certificate CreateCertificateWithPEMPrivateKey(
                Certificate certificate,
                byte[] pemDataBlob)
            {
                return DefaultCertificateFactory.Instance.CreateWithPEMPrivateKey(certificate, pemDataBlob);
            }

            /// <summary>
            /// Combines a certificate with a password protected PEM encoded
            /// private key.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use ICertificateFactory.CreateWithPEMPrivateKey (DefaultCertificateFactory.Instance) for new code." +
                MigrationShim.Guide)]
            public static Certificate CreateCertificateWithPEMPrivateKey(
                Certificate certificate,
                byte[] pemDataBlob,
                ReadOnlySpan<char> password)
            {
                return DefaultCertificateFactory.Instance.CreateWithPEMPrivateKey(
                    certificate,
                    pemDataBlob,
                    password);
            }

            /// <summary>
            /// Creates a certificate signing request.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use ICertificateFactory.CreateSigningRequest for new code." +
                MigrationShim.Guide)]
            public static byte[] CreateSigningRequest(
                Certificate certificate,
                ArrayOf<string> domainNames = default)
            {
                return DefaultCertificateFactory.Instance.CreateSigningRequest(
                    certificate,
                    domainNames.ToArray());
            }

            /// <summary>
            /// Combines a certificate with the private key of another one.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use ICertificateFactory.CreateWithPrivateKey (DefaultCertificateFactory.Instance) for new code." +
                MigrationShim.Guide)]
            public static Certificate CreateCertificateWithPrivateKey(
                Certificate certificate,
                Certificate certificateWithPrivateKey)
            {
                return DefaultCertificateFactory.Instance.CreateWithPrivateKey(
                    certificate,
                    certificateWithPrivateKey);
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="X509Utils"/> members removed in 2.1.
    /// </summary>
    public static class X509UtilsShims
    {
        extension(X509Utils)
        {
            /// <summary>
            /// Returns the first application URI of the certificate, or an
            /// empty string.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use GetApplicationUrisFromCertificate instead. The certificate may contain more than one Uri." +
                MigrationShim.Guide)]
            public static string GetApplicationUriFromCertificate(Certificate certificate)
            {
                var uris = X509Utils.GetApplicationUrisFromCertificate(certificate);
                return uris.Count > 0 ? uris[0] : string.Empty;
            }
        }

        /// <summary>
        /// Adds the certificate to a store.
        /// </summary>
        [Obsolete(MigrationShim.Removed + "Use AddToStoreAsync instead" + MigrationShim.Guide)]
        public static Certificate AddToStore(
            this Certificate certificate,
            string storeType,
            string storePath,
            string? password = null)
        {
            return MigrationShim.Wait(certificate.AddToStoreAsync(
                storeType,
                storePath,
                password?.ToCharArray(),
                MigrationShim.Telemetry));
        }

        /// <summary>
        /// Adds the certificate to a store.
        /// </summary>
        [Obsolete(MigrationShim.Removed + "Use AddToStoreAsync instead" + MigrationShim.Guide)]
        public static Certificate AddToStore(
            this Certificate certificate,
            CertificateStoreIdentifier storeIdentifier,
            string? password = null)
        {
            return MigrationShim.Wait(certificate.AddToStoreAsync(
                storeIdentifier,
                password?.ToCharArray(),
                MigrationShim.Telemetry));
        }
    }

    /// <summary>
    /// Migration shims for the certificate store and trust list members
    /// removed in 2.1.
    /// </summary>
    public static class CertificateStoreShims
    {
        extension(CertificateStoreIdentifier storeIdentifier)
        {
            /// <summary>
            /// Opens the store with <see cref="MigrationShim.Telemetry"/>.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use OpenStore(ITelemetryContext) instead" +
                MigrationShim.Guide)]
            public ICertificateStore OpenStore()
            {
                return storeIdentifier.OpenStore(MigrationShim.Telemetry!);
            }
        }

        extension(CertificateTrustList trustList)
        {
            /// <summary>
            /// Returns the certificates in the trust list.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use GetCertificatesAsync() instead." +
                MigrationShim.Guide)]
            public Task<CertificateCollection> GetCertificates()
            {
                return trustList.GetCertificatesAsync(MigrationShim.Telemetry!);
            }
        }
    }
}

namespace Opc.Ua.Security
{
    /// <summary>
    /// Migration shims for the <see cref="SecuredApplication"/> schema
    /// members removed in 2.1.
    /// </summary>
    public static class SecuredApplicationShims
    {
        extension(CertificateIdentifier certificateIdentifier)
        {
            /// <summary>
            /// Finds the certificate.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use FindAsync()" + MigrationShim.Guide)]
            public Task<Certificate?> Find()
            {
                return certificateIdentifier.FindAsync(MigrationShim.Telemetry);
            }

            /// <summary>
            /// Finds the certificate, optionally with its private key.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use FindAsync(needPrivateKey)" + MigrationShim.Guide)]
            public Task<Certificate?> Find(bool needPrivateKey)
            {
                return certificateIdentifier.FindAsync(needPrivateKey, MigrationShim.Telemetry);
            }
        }

        extension(CertificateStoreIdentifier storeIdentifier)
        {
            /// <summary>
            /// Opens the store with <see cref="MigrationShim.Telemetry"/>.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use OpenStore(ITelemetryContext) instead" +
                MigrationShim.Guide)]
            public ICertificateStore OpenStore()
            {
                return storeIdentifier.OpenStore(MigrationShim.Telemetry!);
            }
        }

        extension(SecuredApplication)
        {
            /// <summary>
            /// Calculates the security level of an endpoint.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use CalculateSecurityLevel(MessageSecurityMode mode, string policyUri, ILogger logger) instead." +
                MigrationShim.Guide)]
            public static byte CalculateSecurityLevel(MessageSecurityMode mode, string policyUri)
            {
                return SecuredApplication.CalculateSecurityLevel(
                    mode,
                    policyUri,
                    MigrationShim.Telemetry.CreateLogger<SecuredApplication>());
            }
        }
    }
}
