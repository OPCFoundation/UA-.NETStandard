// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using global::Fdo.Enrollment;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Binds one FDO device session to the device's retained CSR and host-owned DCA credential handling.
    /// </summary>
    /// <remarks>
    /// Use one instance per session. Validation must check enrollment trust and the locally retained key
    /// without installing anything. Installation must persist the key pair before activating the credential.
    /// The host must reconcile uncertain installation before starting a new run.
    /// </remarks>
    public sealed class FdoDeviceEnrollmentHandler : IFdoDeviceEnrollmentHandler
    {
        /// <summary>
        /// Captures the expected wire-order device GUID and exact CSR for initial client-key enrollment.
        /// </summary>
        public FdoDeviceEnrollmentHandler(
            ByteString deviceGuid,
            ByteString csr,
            Func<ByteString, CancellationToken, ValueTask> validate,
            Func<ByteString, CancellationToken, ValueTask> install)
        {
            if (deviceGuid.Length != 16 || csr.IsEmpty)
            {
                throw new ArgumentException("The wire-order Device GUID and exact CSR are required.");
            }
            ArgumentNullException.ThrowIfNull(validate);
            m_validate = (_, certificate, ct) => validate(certificate, ct);
            m_install = install ?? throw new ArgumentNullException(nameof(install));
            m_deviceGuid = ByteString.From(deviceGuid.Span);
            m_csr = ByteString.From(csr.Span);
        }

        /// <summary>
        /// Exposes the authenticated Device run identifier to the restart journal.
        /// </summary>
        internal FdoDeviceEnrollmentHandler(
            ByteString deviceGuid,
            ByteString csr,
            Func<Guid, ByteString, CancellationToken, ValueTask> validate,
            Func<ByteString, CancellationToken, ValueTask> install)
        {
            m_deviceGuid = deviceGuid;
            m_csr = csr;
            m_validate = validate;
            m_install = install;
        }

        /// <inheritdoc/>
        ValueTask IFdoDeviceEnrollmentHandler.ValidateCertificateAsync(
            FdoDeviceEnrollment enrollment, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(enrollment);
            RequireInitialEnrollment(enrollment);
            return ValidateAsync(enrollment.RunId, ByteString.From(enrollment.DeviceGuid.Span),
                ByteString.From(enrollment.CertificateSigningRequest.Span),
                ByteString.From(enrollment.Certificate.Span), cancellationToken);
        }

        /// <inheritdoc/>
        ValueTask IFdoDeviceEnrollmentHandler.InstallAsync(
            FdoDeviceEnrollment enrollment, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(enrollment);
            RequireInitialEnrollment(enrollment);
            return InstallAsync(enrollment.RunId, ByteString.From(enrollment.DeviceGuid.Span),
                ByteString.From(enrollment.CertificateSigningRequest.Span),
                ByteString.From(enrollment.Certificate.Span), cancellationToken);
        }

        /// <summary>
        /// Validates one exact Device enrollment obtained from an authenticated exchange.
        /// </summary>
        internal async ValueTask ValidateAsync(
            Guid runId, ByteString deviceGuid, ByteString csr, ByteString leaf, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!MatchesRequest(runId, deviceGuid, csr, leaf) || Interlocked.CompareExchange(ref m_state, 1, 0) != 0)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "Unexpected enrollment evidence.");
            }
            ByteString certificate = ByteString.From(leaf.Span);
            await m_validate(runId, certificate, ct).ConfigureAwait(false);
            m_certificate = certificate;
            m_runId = runId;
            Volatile.Write(ref m_state, 2);
        }

        /// <summary>
        /// Installs the previously validated leaf after authenticated protocol completion.
        /// </summary>
        internal ValueTask InstallAsync(
            Guid runId, ByteString deviceGuid, ByteString csr, ByteString leaf, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!MatchesRequest(runId, deviceGuid, csr, leaf) ||
                Volatile.Read(ref m_state) != 2 ||
                m_runId != runId ||
                !leaf.Span.SequenceEqual(m_certificate.Span) ||
                Interlocked.CompareExchange(ref m_state, 3, 2) != 2)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "No matching validated enrollment.");
            }
            return m_install(ByteString.From(m_certificate.Span), ct);
        }

        private bool MatchesRequest(Guid runId, ByteString deviceGuid, ByteString csr, ByteString leaf)
        {
            return runId != Guid.Empty &&
                !leaf.IsEmpty &&
                deviceGuid.Span.SequenceEqual(m_deviceGuid.Span) &&
                csr.Span.SequenceEqual(m_csr.Span);
        }

        private static void RequireInitialEnrollment(FdoDeviceEnrollment enrollment)
        {
            if (enrollment.IsReenrollment || enrollment.IsServerKeyGeneration)
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed, "Only initial client-key enrollment is supported.");
            }
        }

        private readonly ByteString m_deviceGuid;
        private readonly ByteString m_csr;
        private readonly Func<Guid, ByteString, CancellationToken, ValueTask> m_validate;
        private readonly Func<ByteString, CancellationToken, ValueTask> m_install;
        private ByteString m_certificate;
        private Guid m_runId;
        private int m_state;
    }
}
