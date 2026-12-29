// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// The certificate registry a listener gives to its channels. It always reads the
    /// registry the listener uses now, so a channel that is still being set up cannot
    /// open with the certificates of a registry that was replaced in the meantime.
    /// </summary>
    internal sealed class CurrentCertificateRegistry : ICertificateRegistry
    {
        private CurrentCertificateRegistry(Func<ICertificateRegistry> current)
        {
            m_current = current;
        }

        /// <summary>
        /// Creates the registry of a channel, or returns <c>null</c> when the listener
        /// has none.
        /// </summary>
        /// <param name="current">Returns the registry the listener uses now.</param>
        public static ICertificateRegistry Create(Func<ICertificateRegistry> current)
        {
            return current() == null ? null! : new CurrentCertificateRegistry(current);
        }

        /// <inheritdoc/>
        public bool SendCertificateChain => m_current().SendCertificateChain;

        /// <inheritdoc/>
        public CertificateEntryCollection SnapshotApplicationCertificates()
        {
            return m_current().SnapshotApplicationCertificates();
        }

        /// <inheritdoc/>
        public CertificateEntry? AcquireApplicationCertificateByType(NodeId certificateType)
        {
            return m_current().AcquireApplicationCertificateByType(certificateType);
        }

        /// <inheritdoc/>
        public CertificateEntry? AcquireApplicationCertificateBySecurityPolicy(string securityPolicyUri)
        {
            return m_current().AcquireApplicationCertificateBySecurityPolicy(securityPolicyUri);
        }

        /// <inheritdoc/>
        public Task<bool> GetIssuersAsync(
            Certificate certificate,
            IList<CertificateIssuerReference> issuers,
            CancellationToken ct = default)
        {
            return m_current().GetIssuersAsync(certificate, issuers, ct);
        }

        private readonly Func<ICertificateRegistry> m_current;
    }
}
