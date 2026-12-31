// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using global::Fdo.Enrollment;
using global::Fdo.Initialization;
using global::Fdo.Rendezvous;
using global::Fdo.ServiceInfo;
using global::Fdo.Transport.Http;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Runs one FDO 1.1 initial DCA enrollment with an explicitly provisioned Device credential.
    /// </summary>
    public sealed class Fdo11DeviceEnrollment
    {
        /// <summary>
        /// Binds the version-101 Device to its TO1 result, retained CSR and host's enrollment handler.
        /// Use a handler from <see cref="FdoDeviceEnrollmentJournal"/> for restart fencing.
        /// The caller retains the attestation key and voucher secret handle through the run.
        /// </summary>
        public Fdo11DeviceEnrollment(
            FdoDeviceInitializeCredential credential, FdoDeviceRendezvousResult redirect, ECDsa attestationKey,
            FdoDeviceMetadata metadata, ByteString csr, FdoDeviceEnrollmentHandler handler)
        {
            ArgumentNullException.ThrowIfNull(credential);
            ArgumentNullException.ThrowIfNull(redirect);
            ArgumentNullException.ThrowIfNull(attestationKey);
            ArgumentNullException.ThrowIfNull(metadata);
            m_handler = handler ?? throw new ArgumentNullException(nameof(handler));
            if (credential.ProtocolVersion != 101)
            {
                throw new ArgumentException("A version-101 Device credential is required.", nameof(credential));
            }
            m_csr = ByteString.From(csr.Span);
            m_guid = ByteString.From(credential.DeviceGuid.Span);
            m_module = new DeviceModule(Fdo11EnrollmentMessages.EncodeDer("csr", m_csr));
            m_device = new Fdo11DeviceReuseSession(credential, redirect, attestationKey, metadata);
            m_device.ConfigureServiceInfoModules([m_module]);
        }

        /// <summary>
        /// Returns the installed DCA certificate after the selected Owner authenticates and completes TO2.
        /// The caller supplies the approved Owner URI and a cancellation budget for the entire run.
        /// </summary>
        public ValueTask<ByteString> RunAsync(
            Uri owner, FdoHttpPrivateTrust? privateTrust = null, CancellationToken ct = default)
        {
            return RunCoreAsync(owner, null, privateTrust, ct);
        }

        /// <summary>
        /// Enrolls against a host-admitted DNS destination, retaining the original HTTP and TLS authority.
        /// </summary>
        public ValueTask<ByteString> RunAsync(
            Uri owner, IPAddress resolvedAddress, FdoHttpPrivateTrust? privateTrust, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(resolvedAddress);
            return RunCoreAsync(owner, resolvedAddress, privateTrust, ct);
        }

        private async ValueTask<ByteString> RunCoreAsync(
            Uri owner, IPAddress? resolvedAddress, FdoHttpPrivateTrust? privateTrust, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(owner);
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Exchange(ref m_started, 1) != 0)
            {
                throw new InvalidOperationException("The FDO 1.1 Device enrollment has already started.");
            }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task wire = resolvedAddress == null
                ? FdoHttp.RunFdo11DeviceReuseAsync(m_device, owner, privateTrust, lifetime.Token).AsTask()
                : FdoHttp.RunFdo11DeviceReuseAsync(m_device, owner, resolvedAddress, privateTrust, lifetime.Token)
                    .AsTask();
            try
            {
                if (await Task.WhenAny(wire, m_module.Leaf).WaitAsync(lifetime.Token).ConfigureAwait(false) == wire)
                {
                    await wire.ConfigureAwait(false);
                    throw Fdo11EnrollmentMessages.Unexpected();
                }
                ByteString leaf = await m_module.Leaf.ConfigureAwait(false);
                await m_handler.ValidateAsync(m_runId, m_guid, m_csr, leaf, lifetime.Token).ConfigureAwait(false);
                m_module.ConfirmValidation();
                await wire.ConfigureAwait(false);
                if (!m_module.Accepted)
                {
                    throw Fdo11EnrollmentMessages.Unexpected();
                }
                lifetime.Token.ThrowIfCancellationRequested();
                await m_handler.InstallAsync(m_runId, m_guid, m_csr, leaf, lifetime.Token).ConfigureAwait(false);
                return leaf;
            }
            finally
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                await wire.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        private sealed class DeviceModule(Fdo11ServiceInfoValue request) : IFdo11DeviceServiceInfoModule
        {
            public string Name => Fdo11EnrollmentMessages.Module;
            public Task<ByteString> Leaf => m_leaf.Task;
            public bool Accepted { get; private set; }

            public void ConfirmValidation()
            {
                Volatile.Write(ref m_validated, true);
            }

            public IReadOnlyList<Fdo11ServiceInfoValue> Receive(Fdo11ServiceInfoValue message)
            {
                switch (message.Name)
                {
                    case "active" when !m_active && Fdo11EnrollmentMessages.IsFlag(message):
                        m_active = true;
                        return [request];
                    case "ready" when m_active && !m_requested && Fdo11EnrollmentMessages.IsFlag(message):
                        m_requested = true;
                        return [Fdo11EnrollmentMessages.Flag("fetch")];
                    case "certificate" when m_requested && !m_leaf.Task.IsCompleted:
                        m_leaf.SetResult(Fdo11EnrollmentMessages.ReadDer(message));
                        return [Fdo11EnrollmentMessages.Flag("pending")];
                    case "poll" when m_leaf.Task.IsCompleted && !Accepted && Fdo11EnrollmentMessages.IsFlag(message):
                        Accepted = Volatile.Read(ref m_validated);
                        return [Fdo11EnrollmentMessages.Flag(Accepted ? "accepted" : "pending")];
                    default:
                        throw Fdo11EnrollmentMessages.Unexpected();
                }
            }

            private readonly TaskCompletionSource<ByteString> m_leaf =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            private bool m_active;
            private bool m_requested;
            private bool m_validated;
        }

        private readonly Fdo11DeviceReuseSession m_device;
        private readonly DeviceModule m_module;
        private readonly FdoDeviceEnrollmentHandler m_handler;
        private readonly ByteString m_csr;
        private readonly ByteString m_guid;
        private readonly Guid m_runId = Guid.NewGuid();
        private int m_started;
    }
}
