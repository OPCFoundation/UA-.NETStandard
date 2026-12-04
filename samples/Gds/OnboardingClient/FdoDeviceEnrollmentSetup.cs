// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Gds.Fdo;
using Opc.Ua.Security.Certificates;

namespace OnboardingClientSample
{
    /// <summary>
    /// Shares the samples' DCA trust validation and credential installation.
    /// </summary>
    internal static class FdoDeviceEnrollmentSetup
    {
        /// <summary>
        /// Binds the installed credential to its retained key and separate enrollment trust.
        /// The caller keeps the key and trust list alive through TO2.
        /// </summary>
        internal static ValueTask<FdoDeviceEnrollmentHandler> CreateHandlerAsync(
            OnboardingDeviceCredentials credentials,
            Certificate key,
            TrustListData authority,
            ByteString deviceGuid,
            ByteString csr,
            Action? beforeInstall = null,
            FdoDeviceEnrollmentJournal? journal = null,
            CancellationToken ct = default)
        {
            if (authority.TrustedCertificates.Count == 0 ||
                authority.TrustedCertificates.Any(certificate => !X509Utils.IsCertificateAuthority(certificate)))
            {
                throw new InvalidOperationException("Configure enrollment trust with CA certificates only.");
            }
            var trust = new CertificateValidationScope(
                authority.TrustedCertificates.Select(cert => ByteString.From(cert.RawData.AsSpan())).ToArrayOf(),
                authority.IssuerCertificates.Select(cert => ByteString.From(cert.RawData.AsSpan())).ToArrayOf(),
                authority.TrustedCrls.Concat(authority.IssuerCrls)
                    .Select(crl => ByteString.From(crl.RawData.AsSpan())).ToArrayOf());
            return journal == null
                ? ValueTask.FromResult(new FdoDeviceEnrollmentHandler(deviceGuid, csr, ValidateAsync, InstallAsync))
                : journal.BeginAsync(deviceGuid, csr, ValidateAsync, InstallAsync, ct);

            ValueTask ValidateAsync(ByteString leaf, CancellationToken token) =>
                credentials.ValidateExternalCredentialAsync(leaf, key, trust, token);

            async ValueTask InstallAsync(ByteString leaf, CancellationToken token)
            {
                beforeInstall?.Invoke();
                using var issuers = new CertificateCollection();
                foreach (Certificate issuer in authority.IssuerCertificates)
                {
                    issuers.Add(issuer);
                }
                foreach (Certificate anchor in authority.TrustedCertificates)
                {
                    issuers.Add(anchor);
                }
                await credentials.InstallCompletedExternalCredentialAsync(leaf, key, issuers, token)
                    .ConfigureAwait(false);
            }
        }
    }
}
