// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Opc.Ua.Configuration
{
    /// <summary>
    /// Migration shim for the <see cref="ApplicationConfigurationBuilder"/>
    /// overload that 2.1 removed.
    /// </summary>
    /// <remarks>
    /// 2.0.3 marked the overload obsolete on
    /// <see cref="IApplicationConfigurationBuilderSecurity"/> only, so code
    /// that called it on the class got no warning.
    /// </remarks>
    public static class ApplicationConfigurationBuilderShims
    {
        extension(ApplicationConfigurationBuilder builder)
        {
            /// <summary>
            /// Adds the security configuration with one application
            /// certificate, identified by its subject name, and the default
            /// stores below the PKI roots.
            /// </summary>
            /// <param name="subjectName">Application certificate subject name as
            /// distinguished name. A DC=localhost entry is converted to the
            /// hostname. The common name CN= is mandatory.</param>
            /// <param name="pkiRoot">The path to the pki root. By default all
            /// cert stores use the pki root.</param>
            /// <param name="appRoot">The path to the app cert store, if
            /// different than the pki root.</param>
            /// <param name="rejectedRoot">The path to the rejected certificate
            /// store.</param>
            [Obsolete(MigrationShim.Removed +
                "Use AddSecurityConfiguration(ArrayOf<CertificateIdentifier> certIdList, string pkiRoot = null, string rejectedRoot = null) instead." +
                MigrationShim.ConfigurationGuide)]
            public IApplicationConfigurationBuilderSecurityOptions AddSecurityConfiguration(
                string subjectName,
                string? pkiRoot = null,
                string? appRoot = null,
                string? rejectedRoot = null)
            {
                if (builder == null)
                {
                    throw new ArgumentNullException(nameof(builder));
                }
                string resolvedAppRoot = DefaultPKIRoot(appRoot ?? pkiRoot);
                var applicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreIdentifier.DetermineStoreType(resolvedAppRoot),
                    StorePath = DefaultApplicationStorePath(resolvedAppRoot),
                    SubjectName = Utils.ReplaceDCLocalhost(subjectName)
                };
                return builder.AddSecurityConfiguration(
                    [applicationCertificate],
                    pkiRoot,
                    rejectedRoot);
            }
        }

        /// <summary>
        /// Mirrors ApplicationConfigurationBuilder.DefaultPKIRoot.
        /// </summary>
        private static string DefaultPKIRoot(string? root)
        {
            if (root == null ||
                root.Equals(CertificateStoreType.Directory, StringComparison.OrdinalIgnoreCase))
            {
                return CertificateStoreIdentifier.DefaultPKIRoot;
            }
            if (root.Equals(CertificateStoreType.X509Store, StringComparison.OrdinalIgnoreCase))
            {
                return CertificateStoreIdentifier.CurrentUser;
            }
            return root;
        }

        /// <summary>
        /// Mirrors ApplicationConfigurationBuilder.DefaultCertificateStorePath
        /// for the application certificate store.
        /// </summary>
        private static string DefaultApplicationStorePath(string pkiRoot)
        {
            string pkiRootType = CertificateStoreIdentifier.DetermineStoreType(pkiRoot);
            if (pkiRootType.Equals(CertificateStoreType.Directory, StringComparison.OrdinalIgnoreCase))
            {
                const string leafPath = "own";

                // The caller may have provided the leaf path already.
                int startIndex = pkiRoot.Length - leafPath.Length;
                char lastChar = pkiRoot[pkiRoot.Length - 1];
                if (lastChar == Path.DirectorySeparatorChar ||
                    lastChar == Path.AltDirectorySeparatorChar)
                {
                    startIndex--;
                }
                if (startIndex > 0 &&
                    pkiRoot
                        .Substring(startIndex, leafPath.Length)
                        .Equals(leafPath, StringComparison.OrdinalIgnoreCase))
                {
                    return pkiRoot;
                }
                return Path.Combine(pkiRoot, leafPath);
            }
            if (pkiRootType.Equals(CertificateStoreType.X509Store, StringComparison.OrdinalIgnoreCase))
            {
#if !NETFRAMEWORK
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                    pkiRoot.StartsWith(CertificateStoreIdentifier.CurrentUser, StringComparison.OrdinalIgnoreCase))
                {
                    return pkiRoot + "My";
                }
#endif
                return pkiRoot + "UA_MachineDefault";
            }
            throw new NotSupportedException("Unsupported store type.");
        }
    }
}
