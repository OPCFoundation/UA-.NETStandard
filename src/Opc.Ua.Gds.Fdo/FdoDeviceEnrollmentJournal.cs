// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Fences device enrollment across restarts. A retained attempt requires reconciliation before a new TO2 run.
    /// </summary>
    public sealed class FdoDeviceEnrollmentJournal
    {
        /// <summary>
        /// Borrows a durable store dedicated to this device and DCA identity, separate from the Owner's receipt.
        /// </summary>
        public FdoDeviceEnrollmentJournal(IFdoEnrollmentReceiptStore store)
        {
            m_store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <summary>
        /// Reserves an attempt before TO2 and returns its single-use handler. The caller must use the exact CSR
        /// and retain its private key in the configured key store.
        /// </summary>
        public async ValueTask<FdoDeviceEnrollmentHandler> BeginAsync(
            ByteString deviceGuid,
            ByteString csr,
            Func<ByteString, CancellationToken, ValueTask> validate,
            Func<ByteString, CancellationToken, ValueTask> install,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(validate);
            ArgumentNullException.ThrowIfNull(install);
            if (deviceGuid.Length != 16 || csr.IsEmpty)
            {
                throw new ArgumentException("The wire-order Device GUID and exact CSR are required.");
            }
            deviceGuid = ByteString.From(deviceGuid.Span);
            csr = ByteString.From(csr.Span);
            byte[] initial = new byte[RecordSize];
            initial[0] = Version;
            Guid.NewGuid().TryWriteBytes(initial.AsSpan(2, 16));
            deviceGuid.Span.CopyTo(initial.AsSpan(18, 16));
            SHA256.HashData(csr.Span, initial.AsSpan(34, 32));
            ByteString reserved = ByteString.From(initial);
            ByteString validated = default;
            await m_store.CreateAsync(_ => ValueTask.FromResult(ByteString.From(reserved.Span)), ct)
                .ConfigureAwait(false);
            return new FdoDeviceEnrollmentHandler(deviceGuid, csr,
                async (runId, certificate, token) =>
                {
                    await validate(certificate, token).ConfigureAwait(false);
                    byte[] record = reserved.Span.ToArray();
                    record[1] = AwaitingAcknowledgement;
                    SHA256.HashData(certificate.Span, record.AsSpan(66, 32));
                    runId.TryWriteBytes(record.AsSpan(98, 16));
                    validated = ByteString.From(record);
                    await ReplaceAsync(reserved, validated, token).ConfigureAwait(false);
                },
                async (certificate, token) =>
                {
                    ByteString installing = WithState(validated, Installing);
                    await ReplaceAsync(validated, installing, token).ConfigureAwait(false);
                    await install(certificate, token).ConfigureAwait(false);
                    await ReplaceAsync(installing, WithState(installing, Installed), token).ConfigureAwait(false);
                });
        }

        /// <summary>
        /// Checks whether a completed journal records the supplied installed leaf and original CSR.
        /// This check does not authorize a retry or establish that the private key is still present.
        /// </summary>
        public async ValueTask<bool> MatchesCompletedInstallationAsync(
            ByteString csr, ByteString certificate, CancellationToken ct = default)
        {
            if (csr.IsEmpty || certificate.IsEmpty)
            {
                throw new ArgumentException("The original CSR and installed leaf are required.");
            }
            byte[] csrHash = SHA256.HashData(csr.Span);
            byte[] certificateHash = SHA256.HashData(certificate.Span);
            ByteString record = await m_store.ReadAsync(ct).ConfigureAwait(false);
            if (record.IsNull)
            {
                return false;
            }
            if (record.Length != RecordSize || record.Span[0] != Version || record.Span[1] > Installed)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError, "The retained Device attempt is invalid.");
            }
            return record.Span[1] == Installed &&
                CryptographicOperations.FixedTimeEquals(csrHash, record.Span.Slice(34, 32)) &&
                CryptographicOperations.FixedTimeEquals(certificateHash, record.Span.Slice(66, 32));
        }

        private async ValueTask ReplaceAsync(ByteString expected, ByteString replacement, CancellationToken ct)
        {
            if (!await m_store.TryReplaceAsync(expected, replacement, ct).ConfigureAwait(false))
            {
                throw new ServiceResultException(
                    StatusCodes.BadInvalidState, "The retained Device enrollment changed during TO2.");
            }
        }

        private static ByteString WithState(ByteString receipt, byte state)
        {
            byte[] result = receipt.Span.ToArray();
            result[1] = state;
            return ByteString.From(result);
        }

        private const byte Version = 1;
        private const byte AwaitingAcknowledgement = 1;
        private const byte Installing = 2;
        private const byte Installed = 3;
        private const int RecordSize = 114;
        private readonly IFdoEnrollmentReceiptStore m_store;
    }
}
