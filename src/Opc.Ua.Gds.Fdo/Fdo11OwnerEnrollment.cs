// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using global::Fdo.Enrollment;
using global::Fdo.ServiceInfo;
using global::Fdo.Transport.Http;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Hosts one version-101 HTTP Owner enrollment and commits the exact receipt before exposing Done2.
    /// </summary>
    public sealed class Fdo11OwnerEnrollment : IDisposable
    {
        /// <summary>
        /// Opens an enrollment with the extended voucher for the approved Device. The FDO role validates
        /// the voucher and proves possession of the Device key before dispatching ServiceInfo.
        /// The caller retains the Owner signing key through the run.
        /// </summary>
        public Fdo11OwnerEnrollment(
            ByteString voucher, ECDsa ownerKey, ByteString manufacturerKey, ByteString deviceTrustAnchor,
            X509RevocationMode revocationMode, FdoRegistrarEnrollmentPolicy policy,
            ushort maxRequestBytes = ushort.MaxValue, string pathPrefix = "")
        {
            ArgumentNullException.ThrowIfNull(ownerKey);
            m_policy = policy ?? throw new ArgumentNullException(nameof(policy));
            byte[] voucherBytes = voucher.Span.ToArray();
            (m_guid, m_attestation) = ReadVoucherDevice(voucherBytes);
            m_owner = new Fdo11OwnerReuseSession(
                voucherBytes, ownerKey, manufacturerKey.Span.ToArray(), deviceTrustAnchor.Span.ToArray(),
                revocationMode);
            try
            {
                m_owner.ConfigureServiceInfoModules([m_module]);
                m_binding = FdoHttpServerSession.ForFdo11OwnerReuse(m_owner, maxRequestBytes, pathPrefix);
            }
            catch
            {
                m_owner.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Whether the HTTP host confirmed delivery of the final response to its transport.
        /// This does not prove Device delivery or installation.
        /// </summary>
        public bool IsComplete => m_binding.IsComplete;

        /// <summary>
        /// Processes a request for this run. The HTTP host must serialize each request through response
        /// publication and call <see cref="ConfirmResponseSent"/> after successfully sending its response.
        /// Dispose and reconcile the receipt if any accepted turn cannot be completed.
        /// </summary>
        public async ValueTask<FdoHttpServerResponse> ProcessAsync(
            FdoHttpServerRequest request, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (Interlocked.Exchange(ref m_busy, 1) != 0)
            {
                throw new InvalidOperationException("A request is already in progress.");
            }
            bool awaitingHostWork = false;
            try
            {
                if (m_failed)
                {
                    throw new InvalidOperationException("The FDO 1.1 Owner enrollment has ended.");
                }
                FdoHttpServerResponse response = await m_binding.ProcessAsync(request, ct).ConfigureAwait(false);
                if (response.IsTerminal)
                {
                    return response;
                }
                awaitingHostWork = true;
                if (m_module.NeedsCertificate)
                {
                    ByteString leaf = await m_policy.AuthorizeAndIssueAsync(
                        m_runId, m_guid, m_attestation, m_module.Csr, ct).ConfigureAwait(false);
                    m_module.SetCertificate(leaf);
                }
                if (m_module.Polling && response.MessageType == (ushort)FdoTo2MessageType.OwnerServiceInfo11)
                {
                    // Bound the rate of authenticated polls while the Device validates the issued leaf.
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
                }
                if (response.MessageType == (ushort)FdoTo2MessageType.Done2)
                {
                    if (!m_module.Accepted)
                    {
                        throw Fdo11EnrollmentMessages.Unexpected();
                    }
                    await m_policy.CommitAsync(m_runId, m_guid, m_attestation, m_module.Csr,
                        m_module.Leaf, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                awaitingHostWork = false;
                return response;
            }
            finally
            {
                if (awaitingHostWork)
                {
                    m_failed = true;
                }
                Volatile.Write(ref m_busy, 0);
            }
        }

        /// <summary>
        /// Confirms successful handoff of the response returned by <see cref="ProcessAsync"/>.
        /// </summary>
        public void ConfirmResponseSent()
        {
            if (Interlocked.Exchange(ref m_busy, 1) != 0)
            {
                throw new InvalidOperationException("A request is already in progress.");
            }
            try
            {
                if (m_failed)
                {
                    throw new InvalidOperationException("The FDO 1.1 Owner enrollment has ended.");
                }
                m_binding.ConfirmResponseSent();
            }
            finally
            {
                Volatile.Write(ref m_busy, 0);
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            try
            {
                m_binding.Dispose();
            }
            finally
            {
                m_owner.Dispose();
            }
        }

        private static (ByteString Guid, ByteString Attestation) ReadVoucherDevice(byte[] voucher)
        {
            // Read only identity fields from the same immutable bytes the Owner role verifies.
            var outer = new CborReader(voucher, CborConformanceMode.Canonical);
            if (outer.ReadStartArray() != 5 || outer.ReadUInt32() != 101)
            {
                throw Fdo11EnrollmentMessages.Unexpected();
            }
            var header = new CborReader(outer.ReadDefiniteLengthByteString(), CborConformanceMode.Canonical);
            if (header.ReadStartArray() != 6 || header.ReadUInt32() != 101)
            {
                throw Fdo11EnrollmentMessages.Unexpected();
            }
            ReadOnlyMemory<byte> guid = header.ReadDefiniteLengthByteString();
            outer.SkipValue();
            if (guid.Length != 16 || outer.ReadStartArray() is not > 0)
            {
                throw Fdo11EnrollmentMessages.Unexpected();
            }
            return (ByteString.From(guid.Span), ByteString.From(outer.ReadDefiniteLengthByteString().Span));
        }

        private sealed class OwnerModule : IFdo11OwnerServiceInfoModule
        {
            public string Name => Fdo11EnrollmentMessages.Module;
            public bool IsRequired => true;
            public ByteString Csr { get; private set; }
            public ByteString Leaf { get; private set; }
            public bool NeedsCertificate => !Csr.IsEmpty && Leaf.IsEmpty;
            public bool Polling => m_polls != 0 && !Accepted;
            public bool Accepted { get; private set; }

            public void SetCertificate(ByteString leaf)
            {
                m_certificate = Fdo11EnrollmentMessages.EncodeDer("certificate", leaf);
                Leaf = leaf;
            }

            public Fdo11ServiceInfoStep Receive(
                IReadOnlyList<Fdo11ServiceInfoValue> messages, IReadOnlyList<Fdo11ServiceInfoValue> inventory)
            {
                if (Csr.IsEmpty && messages is [var request] && request.Name == "csr")
                {
                    Csr = Fdo11EnrollmentMessages.ReadDer(request);
                    return new Fdo11ServiceInfoStep(false, [Fdo11EnrollmentMessages.Flag("ready")]);
                }
                if (!m_sent &&
                    m_certificate != null &&
                    messages is [var fetch] &&
                    fetch.Name == "fetch" &&
                    Fdo11EnrollmentMessages.IsFlag(fetch))
                {
                    m_sent = true;
                    return new Fdo11ServiceInfoStep(false, [m_certificate]);
                }
                if (m_sent && !Accepted && messages is [var status] && Fdo11EnrollmentMessages.IsFlag(status))
                {
                    if (status.Name == "pending" && ++m_polls <= 300)
                    {
                        return new Fdo11ServiceInfoStep(false, [Fdo11EnrollmentMessages.Flag("poll")]);
                    }
                    if (status.Name == "accepted" && m_polls != 0)
                    {
                        Accepted = true;
                        return new Fdo11ServiceInfoStep(true, []);
                    }
                }
                throw Fdo11EnrollmentMessages.Unexpected();
            }

            private Fdo11ServiceInfoValue? m_certificate;
            private bool m_sent;
            private int m_polls;
        }

        private readonly FdoHttpServerSession m_binding;
        private readonly Fdo11OwnerReuseSession m_owner;
        private readonly OwnerModule m_module = new();
        private readonly FdoRegistrarEnrollmentPolicy m_policy;
        private readonly ByteString m_guid;
        private readonly ByteString m_attestation;
        private readonly Guid m_runId = Guid.NewGuid();
        private int m_busy;
        private bool m_failed;
    }
}
