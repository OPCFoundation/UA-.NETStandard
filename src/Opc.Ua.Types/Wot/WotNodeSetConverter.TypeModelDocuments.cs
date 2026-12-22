// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Export;

namespace Opc.Ua.Wot
{
    public static partial class WotNodeSetConverter
    {
        /// <summary>
        /// Exports a verified NodeSet2 document set with logical identity and revision metadata on each type TM.
        /// </summary>
        /// <remarks>
        /// Each standalone type uses its own direct Model entry. Two distinct native types cannot claim
        /// the same logical ID, even with different revisions. Documents keep their order and native references.
        /// </remarks>
        /// <param name="nodeSet">The source NodeSet2.</param>
        /// <param name="rootHref">The stable href of the root document.</param>
        /// <param name="title">An optional root document title.</param>
        /// <param name="options">The conversion limits and preservation settings.</param>
        /// <param name="legacyOwners">Explicit owning entries for a legacy source without a Models table.</param>
        /// <param name="nodeResolver">The optional local dependency context for native document export.</param>
        /// <param name="cancellationToken">A token that cancels conversion.</param>
        /// <returns>The verified document set or diagnostics without a set on identity conflict.</returns>
        public static async ValueTask<WotConversionResult<WotDocumentSet>> FromNodeSetTypeModelDocumentsAsync(
            UANodeSet nodeSet,
            string rootHref,
            string? title = null,
            WotNodeSetConverterOptions? options = null,
            ArrayOf<ModelTableEntry> legacyOwners = default,
            IWotNodeResolver? nodeResolver = null,
            CancellationToken cancellationToken = default)
        {
            options ??= new WotNodeSetConverterOptions();
            WotConversionResult<WotDocumentSet> converted = await FromNodeSetDocumentsAsync(
                nodeSet, rootHref, title, options, nodeResolver, cancellationToken).ConfigureAwait(false);
            using WotDocumentSet? verified = converted.Value;
            if (!converted.Success || verified is null)
            {
                return new WotConversionResult<WotDocumentSet>(null, converted.Diagnostics);
            }
            return AssembleTypeModelDocuments(nodeSet, verified, legacyOwners, options,
                [.. converted.Diagnostics], cancellationToken);
        }

        /// <summary>
        /// Applies standalone type metadata after the converter has restored source residue and verified native facts.
        /// </summary>
        private static WotConversionResult<WotDocumentSet> AssembleTypeModelDocuments(
            UANodeSet source,
            WotDocumentSet verified,
            ArrayOf<ModelTableEntry> legacyOwners,
            WotNodeSetConverterOptions options,
            List<WotDiagnostic> diagnostics,
            CancellationToken cancellationToken)
        {
            var roots = new Dictionary<string, UAType>(StringComparer.Ordinal);
            foreach (UANode node in SelectRootNodes(source))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (node is UAType type && ToPortableNodeId(type.NodeId, source.NamespaceUris) is { } id &&
                    !roots.TryAdd(id, type))
                {
                    diagnostics.Add(new WotDiagnostic(WotDiagnosticSeverity.Error, WotDiagnosticCode.ValidationError,
                        "Type model generation requires distinct native source roots.", WotLocation.FromNode(id)));
                    return new WotConversionResult<WotDocumentSet>(null, diagnostics);
                }
            }

            var entries = new List<WotDocumentSetEntry>(verified.Entries.Count);
            var claims = new Dictionary<string, (string NativeId, string Href)>(StringComparer.Ordinal);
            long totalBytes = 0;
            WotDocumentSet? assembled = null;
            try
            {
                foreach (WotDocumentSetEntry original in verified.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? nativeId = null;
                    byte[] json = original.Document.Utf8Json.ToArray();
                    if (original.Document.Kind == WotDocumentKind.ThingModel)
                    {
                        nativeId = GetUavString(original.Document, "id");
                        if (nativeId is null || !roots.TryGetValue(nativeId, out UAType? root))
                        {
                            diagnostics.Add(new WotDiagnostic(
                                WotDiagnosticSeverity.Error, WotDiagnosticCode.InvalidTypeBinding,
                                $"Thing Model '{original.Href}' does not identify a source type root.",
                                new WotLocation(jsonPointer: "/uav:id", reference: original.Href)));
                            return new WotConversionResult<WotDocumentSet>(null, diagnostics);
                        }
                        json = WriteStandaloneTypeMetadata(json, root, source, nodeSetBytes: null,
                            legacyOwners, options, diagnostics);
                        if (json.Length == 0)
                        {
                            return new WotConversionResult<WotDocumentSet>(null, diagnostics);
                        }
                    }
                    if (json.Length > options.MaxJsonDocumentSize ||
                        json.Length > options.MaxDocumentSetBytes - totalBytes)
                    {
                        diagnostics.Add(new WotDiagnostic(
                            WotDiagnosticSeverity.Error, WotDiagnosticCode.JsonDocumentTooLarge,
                            $"Document '{original.Href}' exceeds the per-document or cumulative JSON byte limit.",
                            new WotLocation(reference: original.Href)));
                        return new WotConversionResult<WotDocumentSet>(null, diagnostics);
                    }
                    totalBytes += json.Length;

                    WotDocumentSetEntry? entry = null;
                    try
                    {
                        entry = CreateDocumentSetEntry(original.Href, json, options);
                        if (nativeId is not null && entry.Document.Id is { } logicalId)
                        {
                            if (claims.TryGetValue(logicalId, out var previous) && previous.NativeId != nativeId)
                            {
                                diagnostics.Add(new WotDiagnostic(
                                    WotDiagnosticSeverity.Error, WotDiagnosticCode.ValidationError,
                                    $"Logical type ID '{logicalId}' identifies both '{previous.NativeId}' " +
                                    $"in '{previous.Href}' and '{nativeId}' in '{entry.Href}'.",
                                    new WotLocation(jsonPointer: "/id", nodeId: nativeId, reference: entry.Href)));
                                return new WotConversionResult<WotDocumentSet>(null, diagnostics);
                            }
                            claims[logicalId] = (nativeId, entry.Href);
                        }
                        entries.Add(entry);
                        entry = null;
                    }
                    finally
                    {
                        entry?.Dispose();
                    }
                }

                assembled = new WotDocumentSet(verified.RootHref, entries.ToArrayOf());
                entries.Clear();
                var result = new WotConversionResult<WotDocumentSet>(assembled, diagnostics);
                assembled = null;
                return result;
            }
            finally
            {
                assembled?.Dispose();
                foreach (WotDocumentSetEntry entry in entries)
                {
                    entry.Dispose();
                }
            }
        }
    }
}
