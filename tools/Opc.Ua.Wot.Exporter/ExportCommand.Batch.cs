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

namespace Opc.Ua.Wot.Exporter
{
    internal sealed partial class ExportCommand
    {
        /// <summary>
        /// Converts each source in its owning context once, then writes links within each group's context.
        /// </summary>
        private async Task<(int Failed, int Written)> ExportGroupsAsync(
            List<(string Path, UANodeSet NodeSet)> loaded,
            string[] files,
            string sourceFolder,
            string destination,
            string registryBaseUrl,
            string groupId,
            ExportMetadata metadata,
            bool identifierSafeKeys,
            string? batchPlanPath,
            bool summaryWarnings,
            CancellationToken cancellationToken)
        {
            List<ExportGroup> groups = await ReadGroupsAsync(
                files, sourceFolder, batchPlanPath, cancellationToken).ConfigureAwait(false);
            var sources = loaded.ToDictionary(
                source => source.Path, source => source.NodeSet, s_pathComparer);
            var failures = new HashSet<string>(s_pathComparer);
            WotNodeSetConverterOptions options = CreateConverterOptions();
            using ExportStaging staging = CreateStaging();
            foreach (ExportGroup group in groups)
            {
                var resolver = WotDocumentNodeResolver.FromNodeSets(
                    group.Sources.ToList().Where(sources.ContainsKey).Select(path => sources[path]).ToArrayOf(),
                    cancellationToken);
                for (int index = 0; index < group.Targets.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string path = group.Targets[index];
                    if (!sources.TryGetValue(path, out UANodeSet? source))
                    {
                        continue;
                    }
                    try
                    {
                        await m_output.WriteLineAsync(
                            $"Convert {Path.GetRelativePath(sourceFolder, path)}".AsMemory(), cancellationToken)
                            .ConfigureAwait(false);
                        using WotDocumentSet documents = await ConvertFileAsync(
                            source, resolver, options, summaryWarnings, cancellationToken).ConfigureAwait(false);
                        await staging.AddAsync(path, documents, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        await ReportFailureAsync(path, ex).ConfigureAwait(false);
                    }
                }
            }

            var claims = new RegistryModelClaims();
            var globalReferences = new RegistryModelReferences(registryBaseUrl, groupId, claims: claims);
            foreach (ExportGroup group in groups)
            {
                for (int index = 0; index < group.Targets.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string path = group.Targets[index];
                    if (!staging.Contains(path))
                    {
                        continue;
                    }
                    try
                    {
                        using WotDocumentSet documents = await staging.ReadAsync(
                            path, options, cancellationToken).ConfigureAwait(false);
                        globalReferences.Add(sources[path], documents, CreateModelIds(
                            sources[path], documents, cancellationToken));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        await ReportFailureAsync(path, ex).ConfigureAwait(false);
                    }
                }
            }

            int written = 0;
            foreach (ExportGroup group in groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var mapping = new ExportModelMapping(
                    group.Sources.ToList().Where(sources.ContainsKey).Select(path => sources[path]),
                    metadata, identifierSafeKeys);
                var references = new RegistryModelReferences(registryBaseUrl, groupId, mapping, claims);
                var registered = new HashSet<string>(s_pathComparer);
                for (int index = 0; index < group.Sources.Count; index++)
                {
                    string path = group.Sources[index];
                    if (!staging.Contains(path))
                    {
                        continue;
                    }
                    try
                    {
                        using WotDocumentSet documents = await staging.ReadAsync(
                            path, options, cancellationToken).ConfigureAwait(false);
                        references.Add(sources[path], documents, CreateModelIds(
                            sources[path], documents, cancellationToken));
                        mapping.AddDefinitions(documents);
                        registered.Add(path);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        await ReportFailureAsync(path, ex).ConfigureAwait(false);
                    }
                }
                for (int index = 0; index < group.Targets.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string path = group.Targets[index];
                    if (!registered.Contains(path) || failures.Contains(path))
                    {
                        continue;
                    }
                    try
                    {
                        written += await ExportStagedFileAsync(
                            staging, path, options, references,
                            Path.Combine(destination, Path.GetRelativePath(sourceFolder, path)),
                            summaryWarnings, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        await ReportFailureAsync(path, ex).ConfigureAwait(false);
                    }
                }
            }
            return (failures.Count, written);

            async Task ReportFailureAsync(string path, Exception exception)
            {
                if (failures.Add(path))
                {
                    string detail = IsInputError(exception)
                        ? exception.Message : $"Unexpected {exception.GetType().Name}: {exception.Message}";
                    await m_error.WriteLineAsync(
                        $"ERROR: {Path.GetRelativePath(sourceFolder, path)}: {detail}".AsMemory(), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Writes and disposes one staged source before the next source is loaded.
        /// </summary>
        private async Task<int> ExportStagedFileAsync(
            ExportStaging staging,
            string path,
            WotNodeSetConverterOptions options,
            RegistryModelReferences references,
            string destination,
            bool summaryWarnings,
            CancellationToken cancellationToken)
        {
            using WotDocumentSet documents = await staging.ReadAsync(
                path, options, cancellationToken).ConfigureAwait(false);
            return await ExportFileAsync(
                documents, destination, references, summaryWarnings, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Validates complete, single-owner group assignments before converting any source.
        /// </summary>
        private static async Task<List<ExportGroup>> ReadGroupsAsync(
            string[] files, string sourceFolder, string? batchPlanPath, CancellationToken cancellationToken)
        {
            if (batchPlanPath is null)
            {
                return [new ExportGroup(files.ToArrayOf(), files.ToArrayOf())];
            }
            using var document = JsonDocument.Parse(
                await File.ReadAllBytesAsync(batchPlanPath, cancellationToken).ConfigureAwait(false));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("groups", out JsonElement groups) ||
                groups.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("The batch plan must contain a groups array.");
            }
            var known = new HashSet<string>(files, s_pathComparer);
            var assigned = new HashSet<string>(s_pathComparer);
            var result = new List<ExportGroup>();
            foreach (JsonElement group in groups.EnumerateArray())
            {
                ArrayOf<string> sources = ReadPaths(group, "sources");
                ArrayOf<string> targets = ReadPaths(group, "targets");
                var available = new HashSet<string>(sources.ToList(), s_pathComparer);
                foreach (string target in targets)
                {
                    if (!available.Contains(target) || !assigned.Add(target))
                    {
                        throw new FormatException(
                            "Every batch target must have exactly one owner and belong to that group's sources.");
                    }
                }
                result.Add(new ExportGroup(sources, targets));
            }
            if (!assigned.SetEquals(known))
            {
                throw new FormatException("The batch plan must assign every input file to exactly one target group.");
            }
            return result;

            ArrayOf<string> ReadPaths(JsonElement group, string member)
            {
                if (group.ValueKind != JsonValueKind.Object ||
                    !group.TryGetProperty(member, out JsonElement paths) ||
                    paths.ValueKind != JsonValueKind.Array)
                {
                    throw new FormatException($"Each batch group must contain a {member} array.");
                }
                var resolved = new HashSet<string>(s_pathComparer);
                foreach (JsonElement entry in paths.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String ||
                        entry.GetString() is not { Length: > 0 } relative ||
                        Path.IsPathRooted(relative))
                    {
                        throw new FormatException("Batch paths must be nonempty paths relative to the source folder.");
                    }
                    string path = Path.GetFullPath(Path.Combine(sourceFolder, relative));
                    if (!IsWithin(path, sourceFolder) ||
                        !known.TryGetValue(path, out string? canonical) ||
                        !resolved.Add(canonical))
                    {
                        throw new FormatException($"Unknown or repeated batch source: {relative}");
                    }
                }
                return resolved.Order(StringComparer.Ordinal).ToArrayOf();
            }
        }

        /// <summary>
        /// Creates invocation-owned storage through DI or the direct-construction fallback.
        /// </summary>
        private ExportStaging CreateStaging()
        {
            if (stagingFactory is { } factory)
            {
                return factory();
            }
            return new ExportStaging();
        }

        /// <summary>
        /// Uses the same conversion and parse bounds for original and staged documents.
        /// </summary>
        private WotNodeSetConverterOptions CreateConverterOptions()
        {
            return new WotNodeSetConverterOptions
            {
                UnitMappingProvider = unitMappingProvider,
                QuantityKindMappingProvider = quantityKindMappingProvider,
                MaxDocumentSetDocuments = 100_000,
                MaxDocumentSetDepth = 128,
                MaxDocumentSetBytes = 512L * 1024 * 1024,
                MaxResolverDocuments = 100_000,
                MaxResolverDepth = 128,
                MaxResolverTotalBytes = 512L * 1024 * 1024
            };
        }

        /// <summary>
        /// Assigns one source-resolution context to a disjoint set of export targets.
        /// </summary>
        private sealed record ExportGroup(ArrayOf<string> Sources, ArrayOf<string> Targets);

        /// <summary>Compares paths using the host filesystem's case convention.</summary>
        private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }
}
