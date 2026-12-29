// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Export;

namespace Opc.Ua.Wot
{
    public static partial class WotNodeSetConverter
    {
        /// <summary>
        /// Compares a reconstructed linked document set with its source,
        /// ignoring only the order of top-level Node records.
        /// </summary>
        /// <remarks>
        /// Partitioning groups each owner's Nodes together, whereas a NodeSet
        /// may interleave unrelated Nodes. Node identity, all header and node
        /// facts, Reference direction, Values and ordered definition fields are
        /// still compared by <see cref="NodeSetComparer.CompareEquivalent"/>.
        /// Neither input is modified.
        /// </remarks>
        /// <param name="source">The original NodeSet.</param>
        /// <param name="reconstructed">The reconstructed NodeSet.</param>
        /// <param name="options">Comparison bounds and alias policy.</param>
        /// <returns>The complete comparison result.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="source"/> or <paramref name="reconstructed"/> is null.
        /// </exception>
        public static NodeSetComparisonResult CompareDocumentSet(
            UANodeSet source,
            UANodeSet reconstructed,
            WotNodeSetConverterOptions? options = null)
        {
            if (source is null)
            {
                throw new ArgumentNullException(nameof(source));
            }
            if (reconstructed is null)
            {
                throw new ArgumentNullException(nameof(reconstructed));
            }
            options ??= new WotNodeSetConverterOptions();
            options.Validate();
            return NodeSetComparer.CompareEquivalent(
                OrderDocumentSetNodes(source), OrderDocumentSetNodes(reconstructed), options.ToComparisonOptions());
        }

        /// <summary>
        /// Compares source content while ignoring only additional reconstructed JSON residue.
        /// </summary>
        internal static NodeSetComparisonResult ComparePreservedDocumentSet(
            UANodeSet source,
            UANodeSet reconstructed,
            WotNodeSetConverterOptions? options = null)
        {
            UANodeSet preservedReconstructed = WithoutAdditionalJsonResidue(source, reconstructed);
            if (source.Extensions is null &&
                reconstructed.Extensions is { Length: > 0 } &&
                preservedReconstructed.Extensions is { Length: 0 })
            {
                preservedReconstructed.Extensions = null;
            }
            return CompareDocumentSet(source, preservedReconstructed, options);
        }

        /// <summary>
        /// Retains matching source residue and removes other reconstructed residue for comparison.
        /// </summary>
        private static UANodeSet WithoutAdditionalJsonResidue(UANodeSet source, UANodeSet reconstructed)
        {
            UANodeSet result = CopyDocumentSetHeader(reconstructed);
            var sourceResidue = (source.Extensions ?? [])
                .Where(WotJsonResidue.IsResidue)
                .ToList();
            if (reconstructed.Extensions is { } extensions)
            {
                var retained = new List<System.Xml.XmlElement>();
                foreach (System.Xml.XmlElement extension in extensions)
                {
                    if (!WotJsonResidue.IsResidue(extension))
                    {
                        retained.Add(extension);
                        continue;
                    }
                    int match = sourceResidue.FindIndex(
                        original => string.Equals(original.OuterXml, extension.OuterXml, StringComparison.Ordinal));
                    if (match >= 0)
                    {
                        retained.Add(extension);
                        sourceResidue.RemoveAt(match);
                    }
                }
                result.Extensions = [.. retained];
            }
            result.Items = reconstructed.Items;
            return result;
        }

        /// <summary>
        /// Compares native facts after the source residue has been applied to the emitted documents.
        /// </summary>
        private static NodeSetComparisonResult CompareDocumentSetAfterApplyingResidue(
            UANodeSet source,
            UANodeSet reconstructed,
            WotNodeSetConverterOptions options)
        {
            UANodeSet empty = new();
            UANodeSet nativeSource = WithoutAdditionalJsonResidue(empty, source);
            UANodeSet nativeReconstructed = WithoutAdditionalJsonResidue(empty, reconstructed);
            if (source.Extensions is null &&
                reconstructed.Extensions is { Length: > 0 } &&
                nativeReconstructed.Extensions is { Length: 0 })
            {
                nativeReconstructed.Extensions = null;
            }
            else if (source.Extensions is { Length: > 0 } &&
                nativeSource.Extensions is { Length: 0 } &&
                reconstructed.Extensions is null)
            {
                nativeReconstructed.Extensions = [];
            }
            return CompareDocumentSet(nativeSource, nativeReconstructed, options);
        }

        /// <summary>
        /// Merges converted NodeSets using the selected document-set mode,
        /// with the same ownership, authority and bounds as document conversion.
        /// The input NodeSets are not modified.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="InvalidOperationException"></exception>
        /// <param name="documents">The WoT document set.</param>
        /// <param name="options">The WoT node set converter options.</param>
        /// <param name="partitions">The converted NodeSet partitions to merge.</param>
        public static WotConversionResult<UANodeSet> MergeNodeSetPartitions(
            WotDocumentSet documents,
            ArrayOf<UANodeSet> partitions,
            WotNodeSetConverterOptions? options = null)
        {
            return MergeNodeSetPartitions(documents, partitions, options, CancellationToken.None);
        }

        /// <summary>
        /// Merges converted partitions with cancellation, retaining the selected
        /// document-set mode and never modifying the input NodeSets.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        /// <exception cref="ArgumentException"></exception>
        /// <exception cref="OperationCanceledException"></exception>
        /// <param name="documents">The WoT document set.</param>
        /// <param name="options">The WoT node set converter options.</param>
        /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
        /// <param name="partitions">The converted NodeSet partitions to merge.</param>
        public static WotConversionResult<UANodeSet> MergeNodeSetPartitions(
            WotDocumentSet documents,
            ArrayOf<UANodeSet> partitions,
            WotNodeSetConverterOptions? options,
            CancellationToken cancellationToken)
        {
            if (documents is null)
            {
                throw new ArgumentNullException(nameof(documents));
            }
            if (partitions.Count != documents.Entries.Count || partitions.IsEmpty)
            {
                throw new ArgumentException("Each document must have one converted partition.", nameof(partitions));
            }
            options ??= new WotNodeSetConverterOptions();
            options.Validate();
            List<WotDiagnostic> diagnostics = CreateDocumentSetDiagnostics(options);
            ValidateDocumentSetInputs(documents, options, diagnostics, cancellationToken);
            if (HasErrors(diagnostics))
            {
                return new WotConversionResult<UANodeSet>(null, diagnostics);
            }
            var copies = new List<WotConversionResult<UANodeSet>>(partitions.Count);
            long totalNodes = 0;
            long totalBytes = 0;
            for (int index = 0; index < partitions.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UANodeSet partition = partitions[index];
                if (partition is null)
                {
                    throw new ArgumentException("A converted partition is null.", nameof(partitions));
                }
                totalNodes += partition.Items?.Length ?? 0;
                if (totalNodes > options.MaxNodeCount)
                {
                    ReportDocumentSetLimit(
                        diagnostics, WotDiagnosticCode.NodeCountExceeded, documents.Entries[index].Href,
                        "The combined partitions exceed the configured Node count.");
                    return new WotConversionResult<UANodeSet>(null, diagnostics);
                }
                using var xml = new DocumentSetBuffer(
                    Math.Min(options.MaxNodeSetSize, options.MaxResolverTotalBytes - totalBytes), cancellationToken);
                if (!WriteDocumentSetXml(
                    partition, xml, documents.Entries[index].Href, options, diagnostics, cancellationToken))
                {
                    return new WotConversionResult<UANodeSet>(null, diagnostics);
                }
                totalBytes += xml.Length;
                copies.Add(new WotConversionResult<UANodeSet>(
                    UANodeSet.Read(xml) ?? throw new InvalidOperationException("A converted partition is invalid."),
                    []));
            }
            List<UANodeSet> filtered =
                FilterDocumentSetParts(documents, copies, options, diagnostics, cancellationToken);
            UANodeSet merged = MergeDocumentSetParts(documents, filtered, options, diagnostics, cancellationToken);
            ValidateDocumentSetPreservedFacts(documents, filtered, merged, options, diagnostics);
            ValidateDocumentSetOutput(merged, documents.RootHref, options, diagnostics, cancellationToken);
            return new WotConversionResult<UANodeSet>(HasErrors(diagnostics) ? null : merged, diagnostics);
        }

        private static UANodeSet OrderDocumentSetNodes(UANodeSet source)
        {
            UANodeSet result = CopyDocumentSetHeader(source);
            UANode[] nodes = source.Items is null ? [] : (UANode[])source.Items.Clone();
            Array.Sort(nodes, static (left, right) => string.CompareOrdinal(left.NodeId, right.NodeId));
            result.Items = nodes;
            return result;
        }

        private static UANodeSet CopyDocumentSetHeader(UANodeSet source, bool extensions = true)
        {
            return new UANodeSet
            {
                NamespaceUris = source.NamespaceUris,
                ServerUris = source.ServerUris,
                Models = source.Models,
                Aliases = source.Aliases,
                Extensions = extensions ? source.Extensions : null,
                LastModified = source.LastModified,
                LastModifiedSpecified = source.LastModifiedSpecified
            };
        }

        private static List<UANodeSet>? PartitionDocumentSetSource(
            UANodeSet source,
            WotDocumentSet documents,
            List<WotDiagnostic> diagnostics)
        {
            INodeSetAliasResolver aliases = NodeSetDeclaredAliases.FromNodeSet(source, WotNodeSetAliases.Instance);
            var nodes = new Dictionary<string, UANode>(StringComparer.Ordinal);
            var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (UANode node in source.Items ?? [])
            {
                string id = ResolveArchivedAlias(node.NodeId, aliases);
                if (id.Length == 0 || !nodes.TryAdd(id, node))
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.NativeProjectionConflict,
                        "Document-set partitions require unique, non-empty source NodeIds.",
                        WotLocation.FromNode(node.NodeId)));
                    return null;
                }
                if (node is UAInstance instance && instance.ParentNodeId is { Length: > 0 } parent)
                {
                    AddChild(ResolveArchivedAlias(parent, aliases), id);
                }
                foreach (Reference reference in node.References ?? [])
                {
                    if (reference.Value is null ||
                        !IsComponentReference(ResolveArchivedAlias(reference.ReferenceType, aliases)))
                    {
                        continue;
                    }
                    string target = ResolveArchivedAlias(reference.Value, aliases);
                    AddChild(reference.IsForward ? id : target, reference.IsForward ? target : id);
                }
            }

            var identities = new UANodeSet { NamespaceUris = source.NamespaceUris };
            var owners = new Dictionary<string, int>(StringComparer.Ordinal);
            var roots = new List<string>();
            for (int index = 0; index < documents.Entries.Count; index++)
            {
                string? portable = GetUavString(documents.Entries[index].Document, "id");
                string id = portable is null
                    ? string.Empty
                    : ToNodeSetNodeId(portable, identities, diagnostics);
                if (!nodes.ContainsKey(id) || !owners.TryAdd(id, index))
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.NativeProjectionConflict,
                        "A document root does not identify a unique source Node.",
                        new WotLocation(nodeId: id, reference: documents.Entries[index].Href)));
                    return null;
                }
                roots.Add(id);
            }
            foreach (KeyValuePair<string, UANode> entry in nodes)
            {
                if (owners.ContainsKey(entry.Key))
                {
                    continue;
                }
                UANode current = entry.Value;
                var visited = new HashSet<string>(StringComparer.Ordinal);
                while (current is UAInstance instance &&
                    instance.ParentNodeId is { Length: > 0 } parent &&
                    visited.Add(current.NodeId ?? string.Empty))
                {
                    string parentId = ResolveArchivedAlias(parent, aliases);
                    if (owners.TryGetValue(parentId, out int owner))
                    {
                        owners[entry.Key] = owner;
                        break;
                    }
                    if (!nodes.TryGetValue(parentId, out UANode? parentNode))
                    {
                        break;
                    }
                    current = parentNode;
                }
            }
            for (int index = 0; index < roots.Count; index++)
            {
                var pending = new Queue<string>();
                var visited = new HashSet<string>(StringComparer.Ordinal);
                pending.Enqueue(roots[index]);
                while (pending.Count > 0)
                {
                    string parent = pending.Dequeue();
                    if (!visited.Add(parent) || !children.TryGetValue(parent, out List<string>? owned))
                    {
                        continue;
                    }
                    foreach (string child in owned)
                    {
                        if (!nodes.ContainsKey(child) ||
                            (owners.TryGetValue(child, out int previous) && previous != index))
                        {
                            continue;
                        }
                        owners[child] = index;
                        pending.Enqueue(child);
                    }
                }
            }

            var partitions = new List<UANodeSet>();
            var members = new List<List<UANode>>();
            for (int index = 0; index < roots.Count; index++)
            {
                partitions.Add(CopyDocumentSetHeader(source, extensions: index == 0));
                members.Add([]);
            }
            foreach (UANode node in source.Items ?? [])
            {
                string id = ResolveArchivedAlias(node.NodeId, aliases);
                int owner = owners.TryGetValue(id, out int known) ? known : 0;
                members[owner].Add(node);
            }
            for (int index = 0; index < partitions.Count; index++)
            {
                partitions[index].Items = [.. members[index]];
            }
            return partitions;

            void AddChild(string parent, string child)
            {
                if (!children.TryGetValue(parent, out List<string>? owned))
                {
                    owned = [];
                    children.Add(parent, owned);
                }
                owned.Add(child);
            }
        }

        private static async ValueTask<WotConversionResult<WotDocumentSet>> PreserveDocumentPartitionsAsync(
            UANodeSet source,
            WotDocumentSet readable,
            WotNodeSetConverterOptions options,
            IWotNodeResolver? nodeResolver,
            CancellationToken cancellationToken)
        {
            var diagnostics = new List<WotDiagnostic>();
            List<UANodeSet>? partitions = PartitionDocumentSetSource(source, readable, diagnostics);
            if (partitions is null)
            {
                return new WotConversionResult<WotDocumentSet>(null, diagnostics);
            }
            List<WotConversionResult<UANodeSet>> reconstructions = await ReadDocumentSetPartsAsync(
                readable, options, nodeResolver, cancellationToken).ConfigureAwait(false);
            List<UANodeSet> parts = FilterDocumentSetParts(
                readable, reconstructions, options, [], cancellationToken);
            UANodeSet merged = MergeDocumentSetParts(readable, parts, options, [], cancellationToken);
            bool preserveHeader = !NodeSetComparer.CompareEquivalent(
                CopyDocumentSetHeader(source),
                CopyDocumentSetHeader(merged),
                options.ToComparisonOptions()).AreEquivalent;
            var entries = new List<WotDocumentSetEntry>();
            WotDocumentSet? preserved = null;
            long totalBytes = 0;
            try
            {
                for (int index = 0; index < partitions.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WotDocumentSetEntry original = readable.Entries[index];
                    UANodeSet partition = partitions[index];
                    NodeSetComparisonResult comparison = ComparePartitionNodes(
                        partition, parts[index], options);
                    bool native = !reconstructions[index].Success ||
                        !comparison.AreEquivalent ||
                        (index == 0 && preserveHeader);
                    byte[] json = original.Document.Utf8Json.ToArray();
                    if (native || options.PreservationMode == WotNodeSetPreservationMode.Always)
                    {
                        json = WriteDocumentPartition(
                            original.Document, partition, native, options, diagnostics);
                        if (HasErrors(diagnostics))
                        {
                            return new WotConversionResult<WotDocumentSet>(null, diagnostics);
                        }
                        if (native)
                        {
                            diagnostics.Add(new WotDiagnostic(
                                WotDiagnosticSeverity.Warning,
                                WotDiagnosticCode.NativeProjectionIncomplete,
                                $"Document '{original.Href}' retains its complete source partition in uav:nodes.",
                                new WotLocation(reference: original.Href)));
                        }
                    }
                    json = WotJsonResidue.Apply(json, partition, options, diagnostics);
                    bool exceedsBytes = json.Length > options.MaxJsonDocumentSize ||
                        json.Length > options.MaxDocumentSetBytes - totalBytes;
                    if (HasErrors(diagnostics) || exceedsBytes)
                    {
                        if (exceedsBytes)
                        {
                            diagnostics.Add(new WotDiagnostic(
                                WotDiagnosticSeverity.Error,
                                WotDiagnosticCode.JsonDocumentTooLarge,
                                $"Document '{original.Href}' exceeds the per-document or cumulative JSON byte limit.",
                                new WotLocation(reference: original.Href)));
                        }
                        return new WotConversionResult<WotDocumentSet>(null, diagnostics);
                    }
                    totalBytes += json.Length;
                    WotDocumentSetEntry? entry = null;
                    try
                    {
                        entry = CreateDocumentSetEntry(original.Href, json, options);
                        entries.Add(entry);
                        entry = null;
                    }
                    finally
                    {
                        entry?.Dispose();
                    }
                }
                preserved = new WotDocumentSet(readable.RootHref, entries.ToArrayOf());
                entries.Clear();
                // Apply above validates source residue against each partition's emitted JSON.
                string? difference = await DocumentSetDifferenceAsync(
                    source, preserved, options, nodeResolver, sourceResidueApplied: true, cancellationToken)
                    .ConfigureAwait(false);
                if (difference is not null)
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.NativeProjectionIncomplete,
                        "The linked source partitions did not reproduce the complete source NodeSet. " + difference));
                    return new WotConversionResult<WotDocumentSet>(null, diagnostics);
                }
                var result = new WotConversionResult<WotDocumentSet>(preserved, diagnostics);
                preserved = null;
                return result;
            }
            finally
            {
                preserved?.Dispose();
                foreach (WotDocumentSetEntry entry in entries)
                {
                    entry.Dispose();
                }
            }
        }

        private static WotDocumentSetEntry CreateDocumentSetEntry(
            string href,
            byte[] json,
            WotNodeSetConverterOptions options)
        {
            WotDocument? document = null;
            try
            {
                document = WotDocument.FromOwnedBytes(json, options);
                var entry = new WotDocumentSetEntry(href, document);
                document = null;
                return entry;
            }
            finally
            {
                document?.Dispose();
            }
        }

        private static NodeSetComparisonResult ComparePartitionNodes(
            UANodeSet expected,
            UANodeSet actual,
            WotNodeSetConverterOptions options)
        {
            return CompareDocumentSet(
                new UANodeSet
                {
                    NamespaceUris = expected.NamespaceUris,
                    Aliases = expected.Aliases,
                    Items = expected.Items
                },
                new UANodeSet
                {
                    NamespaceUris = actual.NamespaceUris,
                    Aliases = actual.Aliases,
                    Items = actual.Items
                },
                options);
        }

        private static byte[] WriteDocumentPartition(
            WotDocument readable,
            UANodeSet partition,
            bool native,
            WotNodeSetConverterOptions options,
            List<WotDiagnostic> diagnostics)
        {
            byte[]? projection = null;
            if (native)
            {
                projection = WotNativeProjection.Write(partition, options, diagnostics);
                if (HasErrors(diagnostics))
                {
                    return [];
                }
                using var encoded = JsonDocument.Parse(
                    projection, new JsonDocumentOptions { MaxDepth = options.MaxJsonDepth });
                UANodeSet? restored = WotNativeProjection.Read(encoded.RootElement, options, diagnostics);
                NodeSetComparisonResult? comparison = restored is null
                    ? null
                    : NodeSetComparer.Compare(partition, restored, options.ToComparisonOptions());
                if (restored is null ||
                    HasErrors(diagnostics) ||
                    comparison is { AreEquivalent: false })
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.NativeProjectionIncomplete,
                        "The structured partition did not reproduce its complete source." +
                        (comparison is { AreEquivalent: false } ? " " + comparison.Differences[0] : string.Empty)));
                    return [];
                }
            }
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                foreach (JsonProperty member in readable.RootElement.EnumerateObject())
                {
                    if (member.Name is not ("uav:nodes" or "uav:nodeSet"))
                    {
                        member.WriteTo(writer);
                    }
                }
                if (projection is not null)
                {
                    writer.WritePropertyName("uav:nodes");
                    writer.WriteRawValue(projection, skipInputValidation: true);
                }
                if (options.PreservationMode == WotNodeSetPreservationMode.Always)
                {
                    using var xml = new MemoryStream();
                    partition.Write(xml);
                    byte[] bytes = xml.ToArray();
                    writer.WritePropertyName("uav:nodeSet");
                    writer.WriteStartObject();
                    writer.WriteString("@type", WotVocabulary.EnvelopeType);
                    writer.WriteString("contentType", WotVocabulary.NodeSetContentType);
                    writer.WriteString("encoding", WotVocabulary.Base64Encoding);
                    writer.WriteString("sha256", CoreUtils.ToHexString(ComputeSha256(bytes)).ToLowerInvariant());
                    writer.WriteString("data", Convert.ToBase64String(bytes));
                    writer.WriteString("profileVersion", WotVocabulary.ProfileVersion);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            return output.ToArray();
        }

        private static async ValueTask<List<WotConversionResult<UANodeSet>>> ReadDocumentSetPartsAsync(
            WotDocumentSet documents,
            WotNodeSetConverterOptions options,
            IWotNodeResolver? nodeResolver,
            CancellationToken cancellationToken,
            WotResolutionContext? resolution = null,
            IWotThingResolver? fallback = null,
            WotExternalSchemaResolver? schemaResolver = null)
        {
            var resolver = new DocumentSetThingResolver(documents, fallback) { DeferPreservedFactValidation = true };
            IWotNodeResolver context = ComposeSetLocalContext(documents, nodeResolver);
            var results = new List<WotConversionResult<UANodeSet>>();
            var archived = new List<UANode>();
            var archiveExtensions = new Dictionary<WotDocument, System.Xml.XmlElement[]?>();
            UANodeSet? archiveHeader = null;
            foreach (WotDocumentSetEntry entry in documents.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UANodeSet? part = RestoreArchivePart(entry.Document, options);
                if (part is not null)
                {
                    archiveHeader ??= part;
                    archived.AddRange(part.Items ?? []);
                    archiveExtensions.Add(entry.Document, part.Extensions);
                }
            }
            if (archiveHeader is not null)
            {
                resolver.ArchiveContext = CopyDocumentSetHeader(archiveHeader);
                resolver.ArchiveContext.Items = [.. archived];
            }
            using WotDocument? nativeTypes = CreateDocumentSetNativeDataTypes(resolver.ArchiveContext, options);
            resolver.NativeDataTypeDocument = nativeTypes;
            if (nativeTypes is not null)
            {
                resolver.DataTypeDefinitions = ReadDataTypeDefinitions(nativeTypes).ToArrayOf(source =>
                    new WotDataTypeDefinitionSource(source.Document, source.Definition) { ProjectedSeparately = true });
            }
            for (int index = 0; index < documents.Entries.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(await ToNodeSetResultAsync(
                    documents.Entries[index].Document, options, resolver, resolution, context,
                    schemaResolver, cancellationToken).ConfigureAwait(false));
            }
            if (resolver.ArchiveContext is not null)
            {
                UANodeSet scalarContext = CreateDocumentSetScalarContext(results, resolver.ArchiveContext);
                for (int index = 0; index < results.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WotConversionResult<UANodeSet> result = results[index];
                    if (result.Success &&
                        result.Value is { } part &&
                        archiveExtensions.TryGetValue(
                            documents.Entries[index].Document, out System.Xml.XmlElement[]? extensions))
                    {
                        var diagnostics = result.Diagnostics.ToList();
                        part.Extensions = extensions;
                        WotJsonResidue.Replace(
                            part, documents.Entries[index].Document, options, diagnostics, schemaContext: scalarContext);
                        results[index] = new WotConversionResult<UANodeSet>(part, diagnostics);
                    }
                }
            }
            for (int index = 0; index < results.Count; index++)
            {
                if (results[index] is { Success: true, Value: { } part })
                {
                    string? ancestor = await ResolveDocumentEventAncestorAsync(
                        part, documents.Entries[index].Document, context, cancellationToken).ConfigureAwait(false);
                    if (ancestor is not null)
                    {
                        var diagnostics = results[index].Diagnostics.ToList();
                        WotJsonResidue.RemoveDocumentSetLinks(
                            part, documents.Entries[index].Document, documents, options, diagnostics,
                            resolvedEventAncestor: ancestor);
                        results[index] = new WotConversionResult<UANodeSet>(part, diagnostics);
                    }
                }
            }
            return results;
        }

        /// <summary>
        /// Combines reconstructed value declarations and metadata across readable and native partitions for residue checks.
        /// </summary>
        private static UANodeSet CreateDocumentSetScalarContext(
            List<WotConversionResult<UANodeSet>> results,
            UANodeSet archive)
        {
            UANodeSet context = CopyDocumentSetHeader(archive, extensions: false);
            var types = new List<UANode>();
            foreach (WotConversionResult<UANodeSet> result in results)
            {
                if (result.Value is not { } part)
                {
                    continue;
                }
                INodeSetAliasResolver aliases = NodeSetDeclaredAliases.FromNodeSet(part, WotNodeSetAliases.Instance);
                foreach (UANode node in part.Items ?? [])
                {
                    if (node is UADataType type)
                    {
                        types.Add(new UADataType
                        {
                            NodeId = ConvertIdentity(type.NodeId),
                            DisplayName = type.DisplayName,
                            Description = type.Description,
                            Definition = type.Definition,
                            References = (type.References ?? []).Select(reference => new Reference
                            {
                                ReferenceType = ConvertIdentity(reference.ReferenceType),
                                IsForward = reference.IsForward,
                                Value = ConvertIdentity(reference.Value)
                            }).ToArray()
                        });
                    }
                }

                string ConvertIdentity(string? identity)
                {
                    string resolved = ResolveArchivedAlias(identity, aliases);
                    return ToNodeSetNodeId(ToPortableNodeId(resolved, part.NamespaceUris) ?? resolved, context, []);
                }
            }
            context.Items = [.. types];
            return context;
        }

        /// <summary>
        /// Supplies authoritative native definitions to readable sibling partitions without emitting their nodes again.
        /// </summary>
        private static WotDocument? CreateDocumentSetNativeDataTypes(
            UANodeSet? context,
            WotNodeSetConverterOptions options)
        {
            if (context is null)
            {
                return null;
            }
            var types = new List<UADataType>();
            foreach (UANode node in context.Items ?? [])
            {
                if (node is UADataType { Definition: not null } dataType)
                {
                    types.Add(dataType);
                }
            }
            if (types.Count == 0)
            {
                return null;
            }
            Dictionary<string, UANode> index = BuildIndex(context);
            var referenceTypes = WotReferenceTypeNames.Build(context);
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                WriteContext(writer, context, null, null);
                writer.WritePropertyName("uav:dataTypeDefinitions");
                writer.WriteStartArray();
                foreach (UADataType dataType in types)
                {
                    WriteDataTypeDefinition(writer, dataType, context, referenceTypes, string.Empty, index);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            return WotDocument.FromOwnedBytes(output.ToArray(), options);
        }

        private static void ValidateDocumentSetPreservedFacts(
            WotDocumentSet documents,
            List<UANodeSet> partitions,
            UANodeSet merged,
            WotNodeSetConverterOptions options,
            List<WotDiagnostic> diagnostics,
            IReadOnlyDictionary<string, WotArgumentProperty>? resolvedArgumentProperties = null)
        {
            if (HasErrors(diagnostics))
            {
                return;
            }
            var derivations = new ArchiveDerivations(merged);
            for (int index = 0; index < documents.Entries.Count; index++)
            {
                WotDocument document = documents.Entries[index].Document;
                if (TakesRestorePath(document))
                {
                    if (document.TryGetNativeProjection(out JsonElement projection) &&
                        !WotNativeProjection.HasUnsupportedProfile(projection))
                    {
                        ValidateNativeAffordanceCoverage(document, merged, diagnostics, derivations);
                    }
                    ValidatePreservedReadableFacts(
                        document, partitions[index], options, diagnostics, merged,
                        derivations: derivations, resolvedArgumentProperties: resolvedArgumentProperties);
                }
            }
            ApplyIdentifierLeniency(diagnostics, options);
        }

        private static List<UANodeSet> FilterDocumentSetParts(
            WotDocumentSet documents,
            List<WotConversionResult<UANodeSet>> results,
            WotNodeSetConverterOptions options,
            List<WotDiagnostic> diagnostics,
            CancellationToken cancellationToken = default)
        {
            var parts = new List<UANodeSet>(results.Count);
            foreach (WotConversionResult<UANodeSet> result in results)
            {
                parts.Add(result.Value ?? new UANodeSet());
            }
            bool independent = ImportsIndependentReadableModels(documents, options);
            if (independent)
            {
                NormalizeIndependentModelParts(documents, parts, options, diagnostics, cancellationToken);
                if (HasErrors(diagnostics))
                {
                    return parts;
                }
            }
            var owners = new Dictionary<string, int>(StringComparer.Ordinal);
            var nativeNodes = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < documents.Entries.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UANodeSet part = parts[index];
                string? root = GetUavString(documents.Entries[index].Document, "id");
                if (root is not null)
                {
                    owners[root] = index;
                }
                if (TakesRestorePath(documents.Entries[index].Document))
                {
                    foreach (UANode node in part.Items ?? [])
                    {
                        string id = ToPortableNodeId(node.NodeId, part.NamespaceUris) ?? string.Empty;
                        if (owners.TryGetValue(id, out int previous) && previous != index)
                        {
                            diagnostics.Add(new WotDiagnostic(
                                WotDiagnosticSeverity.Error,
                                WotDiagnosticCode.NativeProjectionConflict,
                                "Two document partitions own the same Node.",
                                WotLocation.FromNode(id)));
                        }
                        owners[id] = index;
                        nativeNodes.Add(id);
                    }
                }
            }
            for (int index = 0; index < parts.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                UANodeSet part = parts[index];
                // Independent context copies must reach the semantic conflict check.
                if (independent || TakesRestorePath(documents.Entries[index].Document))
                {
                    continue;
                }
                INodeSetAliasResolver aliases = NodeSetDeclaredAliases.FromNodeSet(part, WotNodeSetAliases.Instance);
                var nodes = new Dictionary<string, UANode>(StringComparer.Ordinal);
                foreach (UANode node in part.Items ?? [])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    nodes[ResolveArchivedAlias(node.NodeId, aliases)] = node;
                }
                var owned = new List<UANode>();
                foreach (UANode node in part.Items ?? [])
                {
                    var visited = new HashSet<string>(StringComparer.Ordinal);
                    UANode? current = node;
                    bool external = false;
                    while (current is not null && visited.Add(current.NodeId ?? string.Empty))
                    {
                        string id = ToPortableNodeId(current.NodeId, part.NamespaceUris) ?? string.Empty;
                        if (owners.TryGetValue(id, out int owner))
                        {
                            external = owner != index;
                            if (external &&
                                TakesRestorePath(documents.Entries[owner].Document) &&
                                !nativeNodes.Contains(
                                    ToPortableNodeId(node.NodeId, part.NamespaceUris) ?? string.Empty) &&
                                IsDocumentSetAffordance(documents.Entries[index].Document, node, part))
                            {
                                ReportPartitionOverlay(node, documents.Entries[index].Href, diagnostics);
                            }
                            break;
                        }
                        string? parent = (current as UAInstance)?.ParentNodeId;
                        foreach (Reference reference in current.References ?? [])
                        {
                            if (parent is null &&
                                !reference.IsForward &&
                                IsComponentReference(ResolveArchivedAlias(reference.ReferenceType, aliases)))
                            {
                                parent = reference.Value;
                            }
                        }
                        if (parent is not null &&
                            nodes.TryGetValue(ResolveArchivedAlias(parent, aliases), out UANode? found))
                        {
                            current = found;
                        }
                        else
                        {
                            string parentId = ToPortableNodeId(parent, part.NamespaceUris) ?? string.Empty;
                            if (owners.TryGetValue(parentId, out int parentOwner) &&
                                parentOwner != index &&
                                TakesRestorePath(documents.Entries[parentOwner].Document))
                            {
                                external = true;
                                ReportPartitionOverlay(node, documents.Entries[index].Href, diagnostics);
                            }
                            current = null;
                        }
                    }
                    if (!external)
                    {
                        owned.Add(node);
                    }
                }
                part.Items = [.. owned];
            }
            var contextNodes = new List<UANode>();
            foreach (UANodeSet part in parts)
            {
                contextNodes.AddRange(part.Items ?? []);
            }
            UANodeSet residueContext = CopyDocumentSetHeader(parts.Count == 0 ? new UANodeSet() : parts[0]);
            residueContext.Items = [.. contextNodes];
            for (int index = 0; index < parts.Count; index++)
            {
                WotJsonResidue.RemoveDocumentSetLinks(
                    parts[index], documents.Entries[index].Document, documents, options, diagnostics, residueContext);
            }
            return parts;
        }

        private static bool IsDocumentSetAffordance(WotDocument document, UANode node, UANodeSet context)
        {
            string id = ToPortableNodeId(node.NodeId, context.NamespaceUris) ?? string.Empty;
            return Contains(document.Properties) || Contains(document.Actions);

            bool Contains(IReadOnlyDictionary<string, JsonElement> affordances)
            {
                foreach (KeyValuePair<string, JsonElement> affordance in affordances)
                {
                    string? declared = GetElementString(affordance.Value, "uav:id");
                    if (declared == id ||
                        (declared is null &&
                            (LocalName(GetElementString(affordance.Value, "uav:browseName")) ?? affordance.Key) ==
                                LocalName(node.BrowseName)))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        private static void ReportPartitionOverlay(UANode node, string href, List<WotDiagnostic> diagnostics)
        {
            diagnostics.Add(new WotDiagnostic(
                WotDiagnosticSeverity.Error,
                WotDiagnosticCode.NativeProjectionConflict,
                "A readable document cannot add a Node to another document's authoritative native partition.",
                new WotLocation(nodeId: node.NodeId, reference: href)));
        }

        private static UANodeSet MergeDocumentSetParts(
            WotDocumentSet documents,
            List<UANodeSet> parts,
            WotNodeSetConverterOptions options,
            List<WotDiagnostic> diagnostics,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasErrors(diagnostics))
            {
                return new UANodeSet();
            }
            if (ImportsIndependentReadableModels(documents, options))
            {
                return MergeIndependentModelParts(documents, parts, options, diagnostics, cancellationToken);
            }
            int headerIndex = 0;
            for (int index = 0; index < parts.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TakesRestorePath(documents.Entries[index].Document))
                {
                    headerIndex = index;
                    break;
                }
            }
            UANodeSet result = CopyDocumentSetHeader(parts.Count == 0 ? new UANodeSet() : parts[headerIndex]);
            var nodes = new List<UANode>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var extensions = new List<System.Xml.XmlElement>();
            for (int index = 0; index < parts.Count; index++)
            {
                UANodeSet part = parts[index];
                if (!EqualDocumentSetNamespaces(result.NamespaceUris, part.NamespaceUris))
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.NativeProjectionConflict,
                        "Document-set partitions do not share a coherent namespace table.",
                        new WotLocation(reference: documents.Entries[index].Href)));
                }
                if (index != headerIndex &&
                    TakesRestorePath(documents.Entries[index].Document) &&
                    !NodeSetComparer.CompareEquivalent(
                        CopyDocumentSetHeader(result, extensions: false),
                        CopyDocumentSetHeader(part, extensions: false),
                        options.ToComparisonOptions()).AreEquivalent)
                {
                    diagnostics.Add(new WotDiagnostic(
                        WotDiagnosticSeverity.Error,
                        WotDiagnosticCode.NativeProjectionConflict,
                        "Authoritative document-set headers disagree.",
                        new WotLocation(reference: documents.Entries[index].Href)));
                }
                INodeSetAliasResolver aliases = NodeSetDeclaredAliases.FromNodeSet(part, WotNodeSetAliases.Instance);
                foreach (UANode node in part.Items ?? [])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!seen.Add(node.NodeId ?? string.Empty))
                    {
                        diagnostics.Add(new WotDiagnostic(
                            WotDiagnosticSeverity.Error,
                            WotDiagnosticCode.NativeProjectionConflict,
                            "Document-set conversion produced duplicate owned Nodes.",
                            WotLocation.FromNode(node.NodeId)));
                        continue;
                    }
                    ResolveDocumentSetNodeAliases(node, aliases);
                    nodes.Add(node);
                }
                extensions.AddRange(part.Extensions ?? []);
            }
            result.Items = [.. nodes];
            result.Extensions = extensions.Count == 0 && result.Extensions is null ? null : [.. extensions];
            return NodeSetAliasCompleter.Complete(result, WotNodeSetAliases.Instance)!;
        }

        private static bool EqualDocumentSetNamespaces(string[]? first, string[]? second)
        {
            if ((first?.Length ?? 0) != (second?.Length ?? 0))
            {
                return false;
            }
            for (int index = 0; index < (first?.Length ?? 0); index++)
            {
                if (first![index] != second![index])
                {
                    return false;
                }
            }
            return true;
        }

        private static void ResolveDocumentSetNodeAliases(UANode node, INodeSetAliasResolver aliases)
        {
            foreach (Reference reference in node.References ?? [])
            {
                reference.ReferenceType = ResolveArchivedAlias(reference.ReferenceType, aliases);
                if (reference.Value is not null)
                {
                    reference.Value = ResolveArchivedAlias(reference.Value, aliases);
                }
            }
            if (node is UAVariable variable)
            {
                if (variable.DataType is not null)
                {
                    variable.DataType = ResolveArchivedAlias(variable.DataType, aliases);
                }
            }
            else if (node is UAVariableType variableType)
            {
                if (variableType.DataType is not null)
                {
                    variableType.DataType = ResolveArchivedAlias(variableType.DataType, aliases);
                }
            }
            else if (node is UADataType dataType)
            {
                foreach (DataTypeField field in dataType.Definition?.Field ?? [])
                {
                    if (field.DataType is not null)
                    {
                        field.DataType = ResolveArchivedAlias(field.DataType, aliases);
                    }
                }
            }
        }

        /// <summary>
        /// Determines whether a definition is generated event definition data.
        /// </summary>
        /// <param name="document">The WoT document.</param>
        /// <param name="nodeSet">The node set.</param>
        /// <param name="data">The JSON element.</param>
        /// <param name="maxDepth">The max depth.</param>
        /// <param name="resolvedEventAncestor">The standard event ancestor resolved from the local context.</param>
        internal static bool IsGeneratedEventDefinitionData(
            WotDocument document,
            UANodeSet nodeSet,
            JsonElement data,
            int maxDepth,
            string? resolvedEventAncestor = null)
        {
            if (!HasEventTypeAnnotation(document))
            {
                return false;
            }
            UANode? root = null;
            string? identity = GetUavString(document, "id");
            foreach (UANode node in nodeSet.Items ?? [])
            {
                if (identity is not null && ToPortableNodeId(node.NodeId, nodeSet.NamespaceUris) == identity)
                {
                    root = node;
                    break;
                }
            }
            if (root is null)
            {
                return false;
            }
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                WriteEventTypeDefinitionData(
                    writer, root, nodeSet.NamespaceUris, nodeSet, BuildIndex(nodeSet), GetDocumentLocale(document),
                    resolvedEventAncestor);
                writer.WriteEndObject();
            }
            using var expected = JsonDocument.Parse(
                output.ToArray(), new JsonDocumentOptions { MaxDepth = maxDepth });
            return expected.RootElement.TryGetProperty(DataMember, out JsonElement generated) &&
                IsArchivedJsonSubset(data, generated) &&
                IsArchivedJsonSubset(generated, data);
        }
    }
}
