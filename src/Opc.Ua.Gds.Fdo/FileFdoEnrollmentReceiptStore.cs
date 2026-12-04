// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Stores one FDO enrollment journal in a private directory on a single host.
    /// </summary>
    /// <remarks>
    /// Use a dedicated, access-controlled directory per enrollment scope. The local filesystem must
    /// honor exclusive file leases and atomic same-directory replacement. Do not share the directory
    /// over a network mount or modify it while the store is open.
    /// </remarks>
    public sealed class FileFdoEnrollmentReceiptStore : IFdoEnrollmentReceiptStore, IDisposable
    {
        /// <summary>
        /// Opens a dedicated local directory and acquires its exclusive writer lease.
        /// </summary>
        public FileFdoEnrollmentReceiptStore(string directory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(directory);
            if (!Path.IsPathFullyQualified(directory))
            {
                throw new ArgumentException("The enrollment directory must be absolute.", nameof(directory));
            }
            Directory.CreateDirectory(directory);
            m_path = Path.Combine(directory, "enrollment.bin");
            m_lease = new FileStream(
                Path.Combine(directory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        /// <inheritdoc/>
        public async ValueTask<ByteString> ReadAsync(CancellationToken ct = default)
        {
            await m_gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await ReadCoreAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <inheritdoc/>
        public async ValueTask CreateAsync(
            Func<CancellationToken, ValueTask<ByteString>> create,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(create);
            await m_gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!(await ReadCoreAsync(ct).ConfigureAwait(false)).IsNull)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadInvalidState, "Reconcile the retained enrollment before starting another run.");
                }
                await WriteCoreAsync(await create(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <inheritdoc/>
        public async ValueTask<bool> TryReplaceAsync(
            ByteString expected, ByteString replacement, CancellationToken ct = default)
        {
            if (expected.IsEmpty)
            {
                throw new ArgumentException("An expected receipt is required.", nameof(expected));
            }
            expected = ByteString.From(expected.Span);
            replacement = ByteString.From(replacement.Span);
            await m_gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (await ReadCoreAsync(ct).ConfigureAwait(false) != expected)
                {
                    return false;
                }
                await WriteCoreAsync(replacement, ct).ConfigureAwait(false);
                return true;
            }
            finally
            {
                m_gate.Release();
            }
        }

        /// <summary>
        /// Releases the directory lease after all operations have stopped.
        /// </summary>
        public void Dispose()
        {
            m_lease.Dispose();
            m_gate.Dispose();
        }

        private async ValueTask<ByteString> ReadCoreAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            FileStream input;
            try
            {
                input = new FileStream(m_path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                    FileOptions.Asynchronous);
            }
            catch (FileNotFoundException)
            {
                try
                {
                    File.GetAttributes(m_path + ".pending");
                }
                catch (FileNotFoundException)
                {
                    return default;
                }
                throw new InvalidDataException("A staged enrollment exists without a published receipt.");
            }
            using (input)
            {
                if (input.Length is <= 0 or > MaximumBytes)
                {
                    throw new InvalidDataException("The enrollment receipt has an invalid size.");
                }
                byte[] bytes = new byte[input.Length];
                await input.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                if (input.Position != input.Length)
                {
                    throw new InvalidDataException("The enrollment receipt changed while reading.");
                }
                return ByteString.From(bytes);
            }
        }

        private async ValueTask WriteCoreAsync(ByteString receipt, CancellationToken ct)
        {
            if (receipt.Length is <= 0 or > MaximumBytes)
            {
                throw new InvalidDataException("The enrollment receipt has an invalid size.");
            }
            byte[] bytes = receipt.Span.ToArray();
            string staging = m_path + ".pending";
            using (var output = new FileStream(staging, FileMode.Create, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(bytes, ct).ConfigureAwait(false);
                await output.FlushAsync(ct).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(staging, m_path, overwrite: true);
        }

        private const int MaximumBytes = 1024 * 1024;
        private readonly FileStream m_lease;
        private readonly string m_path;
        private readonly SemaphoreSlim m_gate = new(1, 1);
    }
}
