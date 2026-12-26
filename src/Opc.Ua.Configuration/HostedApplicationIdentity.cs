// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;

namespace Opc.Ua.Configuration
{
    /// <summary>
    /// The application name of a hosted server and the certificate store root and
    /// certificate subject derived from it when the options leave them empty.
    /// </summary>
    internal sealed class HostedApplicationIdentity
    {
        /// <summary>
        /// Resolves the identity from the hosting options.
        /// </summary>
        /// <param name="applicationName">The configured application name.</param>
        /// <param name="defaultApplicationName">The name used when none is configured.</param>
        /// <param name="pkiRoot">The configured certificate store root.</param>
        /// <param name="subjectName">The configured certificate subject.</param>
        /// <param name="logger">Receives the warning about stores in the legacy location.</param>
        public HostedApplicationIdentity(
            string? applicationName,
            string defaultApplicationName,
            string? pkiRoot,
            string? subjectName,
            ILogger? logger)
        {
            ApplicationName = string.IsNullOrEmpty(applicationName)
                ? defaultApplicationName
                : applicationName!;
            PkiRoot = string.IsNullOrEmpty(pkiRoot)
                ? DefaultPkiRoot.Get(ApplicationName, logger)
                : pkiRoot!;
            SubjectName = string.IsNullOrEmpty(subjectName)
                ? $"CN={ApplicationName}, O=OPC Foundation, DC=localhost"
                : subjectName!;
        }

        /// <summary>
        /// The application name.
        /// </summary>
        public string ApplicationName { get; }

        /// <summary>
        /// The root directory of the certificate stores.
        /// </summary>
        public string PkiRoot { get; }

        /// <summary>
        /// The subject of the application certificates.
        /// </summary>
        public string SubjectName { get; }

        /// <summary>
        /// The default application certificates below <see cref="PkiRoot"/>.
        /// </summary>
        public ArrayOf<CertificateIdentifier> CreateCertificates()
        {
            return ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                SubjectName,
                CertificateStoreType.Directory,
                PkiRoot);
        }
    }
}
