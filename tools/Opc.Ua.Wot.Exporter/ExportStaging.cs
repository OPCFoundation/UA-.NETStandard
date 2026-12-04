// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Wot.Exporter
{
    /// <summary>
    /// Keeps validated document bytes on disk while retaining only their offsets in memory.
    /// </summary>
    internal sealed class ExportStaging : IDisposable
    {
        /// <summary>
        /// Gets the temporary directory owned by this invocation.
        /// </summary>
        internal string DirectoryPath { get; } = Directory.CreateTempSubdirectory("opcua-wot-export-").FullName;

        /// <summary>
        /// Checks whether a source has a complete validated document set.
        /// </summary>
        public bool Contains(string source)
        {
            return m_sources.ContainsKey(source);
        }

        /// <summary>
        /// Stages a complete source without keeping its document buffers alive.
        /// </summary>
        public async Task AddAsync(
            string source, WotDocumentSet documents, CancellationToken cancellationToken)
        {
            string fileName = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N"));
            using var stream = new FileStream(
                fileName, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var entries = new List<Entry>(documents.Entries.Count);
            for (int index = 0; index < documents.Entries.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WotDocumentSetEntry entry = documents.Entries[index];
                await stream.WriteAsync(entry.Document.Utf8Json, cancellationToken).ConfigureAwait(false);
                entries.Add(new Entry(entry.Href, entry.Document.Utf8Json.Length));
            }
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            m_sources.Add(source, new StagedSet(fileName, documents.RootHref, entries.ToArrayOf()));
        }

        /// <summary>
        /// Reloads one source's exact validated bytes for metadata registration or output.
        /// </summary>
        public async Task<WotDocumentSet> ReadAsync(
            string source, WotNodeSetConverterOptions options, CancellationToken cancellationToken)
        {
            StagedSet staged = m_sources[source];
            using var stream = new FileStream(
                staged.FileName, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var entries = new List<WotDocumentSetEntry>(staged.Entries.Count);
            try
            {
                for (int index = 0; index < staged.Entries.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Entry entry = staged.Entries[index];
                    byte[] json = new byte[entry.Length];
                    await stream.ReadExactlyAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
                    entries.Add(new WotDocumentSetEntry(entry.Href, WotDocument.Parse(json, options)));
                }
                var result = new WotDocumentSet(staged.RootHref, entries.ToArrayOf());
                entries.Clear();
                return result;
            }
            finally
            {
                foreach (WotDocumentSetEntry entry in entries)
                {
                    entry.Dispose();
                }
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }

        /// <summary>
        /// Records the boundaries of one staged document.
        /// </summary>
        private sealed record Entry(string Href, int Length);

        /// <summary>
        /// Records the root and document boundaries of one staged source.
        /// </summary>
        private sealed record StagedSet(string FileName, string RootHref, ArrayOf<Entry> Entries);

        /// <summary>Indexes complete staged sources without retaining document payloads.</summary>
        private readonly Dictionary<string, StagedSet> m_sources = new(StringComparer.Ordinal);
    }
}
