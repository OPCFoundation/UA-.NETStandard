// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using Opc.Ua;

namespace Pqc.Samples
{
    /// <summary>
    /// A security profile the PQC samples know about: a security policy and the
    /// key algorithm of the certificates it needs.
    /// </summary>
    /// <param name="DisplayName">The display name of the security policy.</param>
    /// <param name="SecurityPolicyUri">The URI of the security policy.</param>
    /// <param name="CertificateAlgorithm">The key algorithm of the application and
    /// user certificates, as accepted by the <c>--algorithm</c> option of the
    /// PqcCertificateTool.</param>
    /// <param name="CertificateType">The OPC UA certificate type of the application
    /// certificates.</param>
    internal sealed record PqcProfile(
        string DisplayName,
        string SecurityPolicyUri,
        string CertificateAlgorithm,
        NodeId CertificateType);

    /// <summary>
    /// The names the PQC server, client and certificate tool have to agree on.
    /// The file is compiled into all three projects.
    /// </summary>
    internal static class PqcSampleDefaults
    {
        /// <summary>
        /// The application name of the server.
        /// </summary>
        public const string ServerApplicationName = "PqcServer";

        /// <summary>
        /// The application URI of the server. <c>localhost</c> is replaced by the host name.
        /// It must match the ApplicationUri in PqcServer.Config.xml.
        /// </summary>
        public const string ServerApplicationUri = "urn:localhost:OPCFoundation:PqcServer";

        /// <summary>
        /// The subject of the server application certificates.
        /// It must match the SubjectName in PqcServer.Config.xml.
        /// </summary>
        public const string ServerSubjectName = "CN=PqcServer, O=OPC Foundation";

        /// <summary>
        /// The application name of the client.
        /// </summary>
        public const string ClientApplicationName = "PqcClient";

        /// <summary>
        /// The application URI of the client. <c>localhost</c> is replaced by the host name.
        /// </summary>
        public const string ClientApplicationUri = "urn:localhost:OPCFoundation:PqcClient";

        /// <summary>
        /// The subject of the client application certificates.
        /// </summary>
        public const string ClientSubjectName = "CN=PqcClient, O=OPC Foundation";

        /// <summary>
        /// The default port of the server.
        /// </summary>
        public const int ServerPort = 62600;

        /// <summary>
        /// The default port of the OPC UA TLS tunnel (<c>opc.tls</c>) of the server.
        /// </summary>
        public const int ServerTlsPort = 62601;

        /// <summary>
        /// The default lifetime in seconds of the SecurityTokens the server issues. It is
        /// short, so that a connection test sees the SecureChannel renewal after a few seconds.
        /// </summary>
        public const int ServerTokenLifetime = 10;

        /// <summary>
        /// The name of the one user the server knows. Sample only.
        /// </summary>
        public const string UserName = "pqcuser";

        /// <summary>
        /// The password of <see cref="UserName"/>. Sample only, never use it elsewhere.
        /// </summary>
        public const string UserPassword = "pqcpassword";

        /// <summary>
        /// The PKI variant without a certificate authority.
        /// </summary>
        public const string SelfSignedVariant = "self-signed";

        /// <summary>
        /// The PKI variant with a root CA that issues the certificates.
        /// </summary>
        public const string OneLevelCaVariant = "ca1";

        /// <summary>
        /// The PKI variant with a root CA and an intermediate CA that issues the certificates.
        /// </summary>
        public const string TwoLevelCaVariant = "ca2";

        /// <summary>
        /// The name of the store below the client PKI directory that holds the user
        /// certificates with their private keys.
        /// </summary>
        public const string ClientUserStore = "user";

        /// <summary>
        /// The security profiles of the samples. Add a line for a new policy;
        /// a new <see cref="PqcProfile.CertificateAlgorithm"/> also needs a
        /// line in the algorithm table of the PqcCertificateTool and the policy and
        /// certificate type in PqcServer.Config.xml.
        /// </summary>
        public static IReadOnlyList<PqcProfile> Profiles { get; } =
        [
            new PqcProfile(
                nameof(SecurityPolicies.ML_DSA_ML_KEM_AesGcm),
                SecurityPolicies.ML_DSA_ML_KEM_AesGcm,
                "MLDsa65",
                ObjectTypeIds.PqcMlDsaApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ML_DSA_ML_KEM_ChaChaPoly),
                SecurityPolicies.ML_DSA_ML_KEM_ChaChaPoly,
                "MLDsa65",
                ObjectTypeIds.PqcMlDsaApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ECC_ML_KEM_nistP256_AesGcm),
                SecurityPolicies.ECC_ML_KEM_nistP256_AesGcm,
                "nistP256",
                ObjectTypeIds.EccNistP256ApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ECC_ML_KEM_nistP256_ChaChaPoly),
                SecurityPolicies.ECC_ML_KEM_nistP256_ChaChaPoly,
                "nistP256",
                ObjectTypeIds.EccNistP256ApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ECC_ML_KEM_nistP384_AesGcm),
                SecurityPolicies.ECC_ML_KEM_nistP384_AesGcm,
                "nistP384",
                ObjectTypeIds.EccNistP384ApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly),
                SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly,
                "nistP384",
                ObjectTypeIds.EccNistP384ApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_AesGcm),
                SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_AesGcm,
                "brainpoolP256r1",
                ObjectTypeIds.EccBrainpoolP256r1ApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_ChaChaPoly),
                SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_ChaChaPoly,
                "brainpoolP256r1",
                ObjectTypeIds.EccBrainpoolP256r1ApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_AesGcm),
                SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_AesGcm,
                "brainpoolP384r1",
                ObjectTypeIds.EccBrainpoolP384r1ApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_ChaChaPoly),
                SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_ChaChaPoly,
                "brainpoolP384r1",
                ObjectTypeIds.EccBrainpoolP384r1ApplicationCertificateType),
            new PqcProfile(
                nameof(SecurityPolicies.ECC_nistP384_ChaChaPoly),
                SecurityPolicies.ECC_nistP384_ChaChaPoly,
                "nistP384",
                ObjectTypeIds.EccNistP384ApplicationCertificateType)
        ];

        /// <summary>
        /// The PKI variants the certificate scripts create.
        /// </summary>
        public static IReadOnlyList<string> Variants { get; } =
        [
            SelfSignedVariant,
            OneLevelCaVariant,
            TwoLevelCaVariant
        ];

        /// <summary>
        /// Returns the subject of the user certificate for a key algorithm.
        /// </summary>
        public static string GetUserSubjectName(string certificateAlgorithm)
        {
            return $"CN=PqcUser {certificateAlgorithm}, O=OPC Foundation";
        }

        /// <summary>
        /// Returns the profile of a security policy, or null if the samples do not know it.
        /// </summary>
        public static PqcProfile? FindProfile(string? securityPolicyUri)
        {
            foreach (PqcProfile profile in Profiles)
            {
                if (string.Equals(profile.SecurityPolicyUri, securityPolicyUri, StringComparison.Ordinal))
                {
                    return profile;
                }
            }
            return null;
        }

        /// <summary>
        /// Returns the directory of the certificate stores of one application in one
        /// PKI variant, e.g. <c>pki/ca1/server</c>.
        /// </summary>
        /// <param name="pkiRoot">The directory with the PKI variants, or null to find it.</param>
        /// <param name="variant">The name of the PKI variant.</param>
        /// <param name="application"><c>server</c> or <c>client</c>.</param>
        public static string GetPkiDirectory(string? pkiRoot, string variant, string application)
        {
            return Path.GetFullPath(Path.Combine(pkiRoot ?? FindPkiRoot(), variant, application));
        }

        /// <summary>
        /// Finds the <c>samples/PQC/pki</c> directory the certificate scripts write to:
        /// <c>pki</c> in the <c>PQC</c> directory the current directory or the
        /// application directory is in. Returns <c>pki</c> in the current
        /// directory if neither is below a <c>PQC</c> directory.
        /// </summary>
        public static string FindPkiRoot()
        {
            foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                for (DirectoryInfo? directory = new(start); directory != null; directory = directory.Parent)
                {
                    if (string.Equals(directory.Name, "PQC", StringComparison.OrdinalIgnoreCase))
                    {
                        return Path.Combine(directory.FullName, "pki");
                    }
                }
            }
            return Path.Combine(Directory.GetCurrentDirectory(), "pki");
        }
    }
}
