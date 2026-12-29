// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.WotCon.Server.Materialization;

namespace Opc.Ua.WotCon.Server.Registry
{
    /// <summary>
    /// Offline conversion of legacy file-backed WoT registry manifests.
    /// </summary>
    public sealed partial class FileWotRegistryStore
    {
        /// <summary>
        /// Exports a validated schema 8 manifest from a schema 3–7 primary manifest,
        /// without replacing any manifest, changing document bytes or authorizing a commit.
        /// </summary>
        /// <remarks>
        /// Stop all writers and work on a complete copy of the registry. Install the returned
        /// bytes as the copy's manifest.json and verify it with <see cref="LoadAsync"/> before cutover.
        /// Document references to legacy Xids must be updated by the document owner before export.
        /// </remarks>
        /// <param name="cancellationToken">Cancels reading or validating the registry.</param>
        public async ValueTask<ByteString> ExportMigratedManifestAsync(CancellationToken cancellationToken = default)
        {
            using StorageLock storageLock = await AcquireStorageLockAsync(cancellationToken).ConfigureAwait(false);
            byte[] source = await ReadAllBytesAsync(Path.Combine(m_root, ManifestFile), cancellationToken)
                .ConfigureAwait(false);
            ManifestDto manifest;
            try
            {
                manifest = JsonSerializer.Deserialize(source, s_migrationJson.ManifestDto)
                    ?? throw new JsonException("The manifest root is null.");
            }
            catch (JsonException failure)
            {
                throw new InvalidDataException("The legacy WoT manifest is corrupt or has unknown fields.", failure);
            }
            if (manifest.SchemaVersion is < 3 or > 7)
            {
                throw new NotSupportedException("Only WoT manifest schemas 3 through 7 can be exported for migration.");
            }

            MigrateLegacyManifest(manifest, cancellationToken);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, WotRegistryStoreJson.Default.ManifestDto);
            ManifestDto exported = JsonSerializer.Deserialize(bytes, WotRegistryStoreJson.Default.ManifestDto)!;
            WotRegistrySnapshot snapshot = await LoadSnapshotAsync(
                exported, "migrated manifest", suppliedBlobs: null, deferredVerifications: null, cancellationToken)
                .ConfigureAwait(false);
            if (snapshot.Generation < 0 || snapshot.Generation != manifest.Generation)
            {
                throw new InvalidDataException("The legacy generation does not cover the recorded epochs.");
            }
            await CheckDocumentReferencesAsync(snapshot, cancellationToken).ConfigureAwait(false);
            return ByteString.From(bytes);
        }

        private static void MigrateLegacyManifest(ManifestDto manifest, CancellationToken cancellationToken)
        {
            int schema = manifest.SchemaVersion;
            var xids = new Dictionary<string, string>(StringComparer.Ordinal);
            var graphs = new List<DependencyGraphDto>(manifest.DependencyGraphs ?? []);
            if (schema < 6 && graphs.Count != 0)
            {
                throw new InvalidDataException("Shared dependency graphs require at least schema 6.");
            }
            foreach (GroupDto group in manifest.Groups ?? [])
            {
                if (group is null || group.UsesCollectionQualifiedXid.HasValue)
                {
                    throw new InvalidDataException("Expected a legacy WoT Group without an Xid format declaration.");
                }
                group.UsesCollectionQualifiedXid = true;
                if (schema < 5)
                {
                    group.AuthorityEstablished ??= group.CatalogUri is not null;
                }
                foreach (ResourceDto resource in group.Resources ?? [])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    MigrateResource(resource);
                    foreach (ResourceDto input in resource.CommittedInputs ?? [])
                    {
                        MigrateResource(input);
                    }
                }
            }

            foreach (DependencyGraphDto graph in graphs)
            {
                QualifyDependencyGraph(graph, xids);
            }
            manifest.DependencyGraphs = graphs.Count == 0 ? null : [.. graphs];
            if (!string.IsNullOrEmpty(manifest.CanonicalViewGraphState))
            {
                manifest.CanonicalViewGraphState = QualifyViewGraph(manifest.CanonicalViewGraphState!, xids);
            }
            manifest.SchemaVersion = CurrentSchemaVersion;

            void MigrateResource(ResourceDto resource)
            {
                if (resource is null || resource.UsesCollectionQualifiedXid.HasValue ||
                    !WotDocumentKinds.IsDocument((WoTDocumentKindEnum)resource.Kind))
                {
                    throw new InvalidDataException("Expected a legacy WoT Resource of a known document kind.");
                }
                string previous = $"/groups/{resource.GroupId}/resources/{resource.ResourceId}";
                string qualified = WotRegistryXids.Resource(
                    resource.GroupId, resource.ResourceId, (WoTDocumentKindEnum)resource.Kind);
                if (xids.TryGetValue(previous, out string? existing) && qualified != existing)
                {
                    throw new InvalidDataException("A retained input and Resource disagree on the Xid collection.");
                }
                xids[previous] = qualified;
                resource.UsesCollectionQualifiedXid = true;
                if (schema < 5)
                {
                    resource.AuthorityEstablished ??= WotRegistryIdentity.IsAbsoluteUri(resource.ThingId);
                }
                CheckValidation(resource.Validation);
                foreach (VersionDto version in EnumerateVersionDtos(resource))
                {
                    if (version is null ||
                        (version.HasContent == false && !string.IsNullOrEmpty(version.DigestHex)) ||
                        (string.IsNullOrEmpty(version.DigestHex) && (schema == 3 || version.ContentLength != 0)))
                    {
                        throw new InvalidDataException("A legacy Version is missing or has conflicting content.");
                    }
                    CheckValidation(version.Validation);
                    if (schema == 3)
                    {
                        version.Epoch ??= 1;
                        version.HasContent ??= !string.IsNullOrEmpty(version.DigestHex);
                        version.DocumentId ??= resource.ThingId;
                        version.Title ??= resource.Title;
                        if (version.VersionId == (resource.DefaultVersionId ?? resource.DesiredVersionId))
                        {
                            version.Validation ??= resource.Validation;
                        }
                    }
                    MoveInlineGraph(version.DependencySnapshot);
                    MoveInlineGraph(version.LastDependencyAttempt);
                }
                if (schema == 3 && resource.Versions is { Length: > 0 } versions)
                {
                    resource.MetaCreatedAt ??= FormatDate(versions.Min(version => ParseDate(version.CreatedAt)));
                    resource.MetaModifiedAt ??= FormatDate(versions.Max(version => ParseDate(version.ModifiedAt)));
                }
            }

            void CheckValidation(ValidationDto? validation)
            {
                if (schema < 7 && (validation?.FormatReasonLocale is not null ||
                    validation?.CompatibilityReasonLocale is not null))
                {
                    throw new InvalidDataException("Validation reason locales require at least schema 7.");
                }
            }

            void MoveInlineGraph(DependencySnapshotDto? observation)
            {
                if (observation is null || schema >= 6)
                {
                    return;
                }
                if (observation.GraphIndex.HasValue || observation.Edges is null || observation.Targets is null)
                {
                    throw new InvalidDataException("A dependency observation has no valid graph reference.");
                }
                observation.GraphIndex = graphs.Count;
                graphs.Add(new DependencyGraphDto { Edges = observation.Edges, Targets = observation.Targets });
                observation.Edges = null;
                observation.Targets = null;
            }
        }

        private static string QualifyXid(string? xid, Dictionary<string, string> xids)
        {
            return xid is not null && xids.TryGetValue(xid, out string? qualified)
                ? qualified
                : throw new InvalidDataException($"No unambiguous legacy WoT Resource matches Xid '{xid}'.");
        }

        private static void QualifyDependencyGraph(DependencyGraphDto graph, Dictionary<string, string> xids)
        {
            if (graph?.Edges is null || graph.Targets is null)
            {
                throw new InvalidDataException("A legacy dependency graph is incomplete.");
            }
            foreach (DependencyEdgeDto edge in graph.Edges)
            {
                if (edge is null)
                {
                    throw new InvalidDataException("A legacy dependency edge is missing.");
                }
                edge.SourceXid = QualifyXid(edge.SourceXid, xids);
                if (edge.TargetXid is not null)
                {
                    edge.TargetXid = QualifyXid(edge.TargetXid, xids);
                }
                CheckDocumentLink(edge.TargetHref);
            }
            foreach (DependencyTargetDto target in graph.Targets)
            {
                if (target?.VersionXid is not { } versionXid)
                {
                    throw new InvalidDataException("A legacy dependency target is missing.");
                }
                if (versionXid.Length == 0)
                {
                    continue;
                }
                const string versions = "/versions/";
                int separator = versionXid.LastIndexOf(versions, StringComparison.Ordinal);
                if (separator < 0)
                {
                    throw new InvalidDataException("A legacy dependency pin has no exact Version Xid.");
                }
                ValidateVersionId(versionXid[(separator + versions.Length)..]);
                target.VersionXid = QualifyXid(versionXid[..separator], xids) + versionXid[separator..];
            }
        }

        private static string QualifyViewGraph(string encoded, Dictionary<string, string> xids)
        {
            try
            {
                // The draft NodeSet also used provisional IDs for these two model roles.
                // Only rebind type references, never allocated View, source or member NodeIds.
                string oldProjection = new ExpandedNodeId(64060u, Namespaces.WotCon).ToString();
                string oldGroup = new ExpandedNodeId(64053u, Namespaces.WotCon).ToString();
                JsonObject graph = JsonNode.Parse(Convert.FromBase64String(encoded),
                    documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false })?.AsObject()
                    ?? throw new InvalidDataException("The canonical WoT View graph is missing.");
                foreach (JsonObject definition in Records(graph, "definitions"))
                {
                    QualifyOwner(definition);
                    foreach (JsonObject link in Records(definition, "links"))
                    {
                        QualifyOwner(link);
                    }
                }
                foreach (JsonObject view in Records(graph, "views"))
                {
                    QualifyOwner(view);
                }
                foreach (JsonObject node in Records(graph, "nodes"))
                {
                    QualifyOwner(node);
                    if (node["typeDefinition"]?.GetValue<string>() == oldGroup)
                    {
                        node["typeDefinition"] = ObjectTypeIds.WoTProjectionGroupType.ToString();
                    }
                }
                foreach (JsonObject reference in Records(graph, "references"))
                {
                    string? type = reference["referenceTypeId"]?.GetValue<string>();
                    if (type == oldProjection)
                    {
                        reference["referenceTypeId"] = ReferenceTypeIds.HasWoTProjection.ToString();
                    }
                    else if (type == Ua.ReferenceTypeIds.HasTypeDefinition.ToString() &&
                        reference["targetId"]?.GetValue<string>() == oldGroup)
                    {
                        reference["targetId"] = ObjectTypeIds.WoTProjectionGroupType.ToString();
                    }
                }
                WotCanonicalViewState converted = WotCanonicalViewState.Parse(
                    ByteString.From(Encoding.UTF8.GetBytes(graph.ToJsonString())));
                return Convert.ToBase64String(converted.ToByteString().Span.ToArray());
            }
            catch (Exception failure) when (failure is FormatException or JsonException or InvalidOperationException)
            {
                throw new InvalidDataException("Cannot migrate the canonical WoT View graph.", failure);
            }

            void QualifyOwner(JsonObject record)
            {
                record["resourceXid"] = QualifyXid(record["resourceXid"]?.GetValue<string>(), xids);
            }

            static IEnumerable<JsonObject> Records(JsonObject record, string name)
            {
                return record[name]?.AsArray().OfType<JsonObject>() ??
                    throw new InvalidDataException($"Missing canonical WoT View '{name}' records.");
            }
        }

        private async ValueTask CheckDocumentReferencesAsync(
            WotRegistrySnapshot snapshot, CancellationToken cancellationToken)
        {
            var checkedDigests = new HashSet<string>(StringComparer.Ordinal);
            int maxDepth = new WotRegistryPersistenceBounds().MaxJsonDepth;
            foreach (WotResource resource in snapshot.AllResources())
            {
                foreach (WotResourceVersion version in resource.RetainedVersions)
                {
                    if (!version.HasContent || !checkedDigests.Add(version.DigestHex))
                    {
                        continue;
                    }
                    WotResourceDependencies? dependencies = version.Dependencies;
                    if (dependencies is null)
                    {
                        ByteString content = await ResourceStore.ReadAsync(
                            version.DigestHex, 0, checked((int)version.ContentLength), cancellationToken)
                            .ConfigureAwait(false);
                        if (content.Length != version.ContentLength)
                        {
                            throw new InvalidDataException("Could not read the legacy document to inspect its links.");
                        }
                        dependencies = WotDependencyGraph.ReadMetadata(content, maxDepth);
                    }
                    foreach (WotResourceReference reference in dependencies.References)
                    {
                        CheckDocumentLink(reference.TargetUri);
                        CheckDocumentLink(reference.LookupUri);
                    }
                }
            }
        }

        private static void CheckDocumentLink(string? href)
        {
            if (href?.StartsWith("/groups/", StringComparison.Ordinal) == true)
            {
                throw new InvalidDataException(
                    $"Legacy document link '{href}' requires an author update to a stable document URI before export.");
            }
        }

        private static readonly WotRegistryStoreJson s_migrationJson = new(new JsonSerializerOptions
        {
            AllowDuplicateProperties = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        });
    }
}
