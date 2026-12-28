// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Keeps the <c>Server.UrisVersion</c> in a text file. The file is replaced as a whole, so
    /// it has either the previous or the new value. Each server needs a file of its own.
    /// </summary>
    public sealed class FileUrisVersionStore : IUrisVersionStore
    {
        /// <summary>
        /// Creates the store.
        /// </summary>
        /// <param name="filePath">The file. It and its directory are created when the first
        /// value is saved.</param>
        /// <exception cref="ArgumentException"><paramref name="filePath"/> is null or empty.</exception>
        public FileUrisVersionStore(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                throw new ArgumentException("The path of the file is required.", nameof(filePath));
            }
            m_filePath = Path.GetFullPath(filePath);
        }

        /// <inheritdoc/>
        /// <exception cref="InvalidDataException">The file has other content than a value
        /// that was saved.</exception>
        public async ValueTask<uint> LoadAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(m_filePath))
            {
                return 0;
            }
            string content;
            using (var stream = new FileStream(
                m_filePath, FileMode.Open, FileAccess.Read, FileShare.Read, kBufferSize, useAsync: true))
            using (var reader = new StreamReader(stream))
            {
#if NET8_0_OR_GREATER
                content = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
#else
                content = await reader.ReadToEndAsync().ConfigureAwait(false);
#endif
            }
            if (!uint.TryParse(
                content,
                NumberStyles.AllowTrailingWhite,
                CultureInfo.InvariantCulture,
                out uint urisVersion))
            {
                throw new InvalidDataException("The file has no UrisVersion.");
            }
            return urisVersion;
        }

        /// <inheritdoc/>
        public async ValueTask SaveAsync(uint urisVersion, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(m_filePath)!);
            string temporaryFile = m_filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(
                    temporaryFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, kBufferSize, useAsync: true))
                {
                    byte[] content = Encoding.ASCII.GetBytes(urisVersion.ToString(CultureInfo.InvariantCulture));
#if NET8_0_OR_GREATER
                    await stream.WriteAsync(content.AsMemory(), cancellationToken).ConfigureAwait(false);
#else
                    await stream.WriteAsync(content, 0, content.Length, cancellationToken).ConfigureAwait(false);
#endif
                    // FlushAsync leaves the content in the cache of the operating system.
                    stream.Flush(flushToDisk: true);
                }
                if (File.Exists(m_filePath))
                {
                    File.Replace(temporaryFile, m_filePath, null);
                }
                else
                {
                    File.Move(temporaryFile, m_filePath);
                }
            }
            finally
            {
                if (File.Exists(temporaryFile))
                {
                    File.Delete(temporaryFile);
                }
            }
        }

        private const int kBufferSize = 4096;

        private readonly string m_filePath;
    }
}
