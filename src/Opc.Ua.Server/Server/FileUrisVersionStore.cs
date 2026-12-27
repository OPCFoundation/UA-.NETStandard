// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Text;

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
        public uint Load()
        {
            if (!File.Exists(m_filePath))
            {
                return 0;
            }
            string content = File.ReadAllText(m_filePath);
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
        public void Save(uint urisVersion)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(m_filePath)!);
            string temporaryFile = m_filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.Write))
                {
                    byte[] content = Encoding.ASCII.GetBytes(urisVersion.ToString(CultureInfo.InvariantCulture));
                    stream.Write(content, 0, content.Length);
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

        private readonly string m_filePath;
    }
}
