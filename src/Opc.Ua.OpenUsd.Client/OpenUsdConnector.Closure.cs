// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

extern alias OpenUsdBinding;

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;
using Opc.Ua.Client.FileSystem;
using Opc.Ua.XRegistry;
using BindingAssetKind = OpenUsdBinding::Opc.Ua.OpenUsd.OpenUsdAssetKindEnum;
using BindingDigest = OpenUsdBinding::Opc.Ua.OpenUsd.OpenUsdDigestAlgorithmEnum;
using BindingNames = OpenUsdBinding::Opc.Ua.OpenUsd.BrowseNames;
using BindingTypes = OpenUsdBinding::Opc.Ua.OpenUsd.ObjectTypeIds;
using CloudNames = Opc.Ua.XRegistry.BrowseNames;

namespace Opc.Ua.OpenUsd.Client
{
    public sealed partial class OpenUsdConnector
    {
        private async Task<List<FetchedAsset>> FetchClosureAssetsAsync(string cacheDir, CancellationToken ct)
        {
            RemotePeer peer = AdmitClosurePeer();
            HashSet<NodeId> stages = await FindClosureStagesAsync(peer, ct).ConfigureAwait(false);
            var snapshots = new List<ClosureSnapshot>();
            var files = new Dictionary<string, (ClosureAsset Asset, byte[] Bytes)>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (NodeId stage in stages)
            {
                ClosureSnapshot? snapshot = await ReadClosureAsync(peer, stage, ct).ConfigureAwait(false);
                if (snapshot is null)
                {
                    continue;
                }
                snapshots.Add(snapshot);
                foreach (ClosureAsset asset in snapshot.Assets.Values)
                {
                    long remaining = m_options.MaxTotalAssetBytes - total;
                    byte[] bytes = await ReadExactClosureFileAsync(peer, asset, remaining, ct).ConfigureAwait(false);
                    total += bytes.Length;
                    if (files.TryGetValue(asset.Identifier, out var previous))
                    {
                        if (previous.Asset.Identifier != asset.Identifier ||
                            previous.Asset.Kind != asset.Kind ||
                            !bytes.AsSpan().SequenceEqual(previous.Bytes))
                        {
                            throw ConfigurationError(
                                $"Closure asset '{asset.Identifier}' conflicts at its cache path.");
                        }
                        continue;
                    }
                    files.Add(asset.Identifier, (asset, bytes));
                }
            }
            foreach (ClosureSnapshot snapshot in snapshots)
            {
                await RequireCurrentClosureAsync(peer, snapshot, ct).ConfigureAwait(false);
            }
            peer.RequireCurrent();
            Directory.CreateDirectory(cacheDir);
            var result = new List<FetchedAsset>(files.Count);
            foreach ((ClosureAsset asset, byte[] bytes) in files.Values)
            {
                result.Add(new FetchedAsset
                {
                    Identifier = asset.Identifier,
                    Kind = asset.Kind,
                    LocalPath = WriteAssetToCache(cacheDir, asset.Identifier, bytes),
                    Length = bytes.Length,
                    DigestVerified = true
                });
            }
            return result;
        }

        private async Task<byte[]?> ReadClosureRootAsync(NodeId stage, CancellationToken ct)
        {
            if (stage.IsNull)
            {
                return null;
            }
            RemotePeer peer = AdmitClosurePeer();
            ClosureSnapshot? snapshot = await ReadClosureAsync(peer, stage, ct).ConfigureAwait(false);
            if (snapshot is null)
            {
                return null;
            }
            byte[] bytes = await ReadExactClosureFileAsync(
                peer, snapshot.Root, m_options.MaxTotalAssetBytes, ct).ConfigureAwait(false);
            await RequireCurrentClosureAsync(peer, snapshot, ct).ConfigureAwait(false);
            return bytes;
        }

        private RemotePeer AdmitClosurePeer()
        {
            return RemotePeer.Admit(m_session, m_session.ConfiguredEndpoint?.Description?.Server?.ApplicationUri ??
                throw Unresolved("A staged closure requires an authenticated Server identity."));
        }

        private async Task<HashSet<NodeId>> FindClosureStagesAsync(RemotePeer peer, CancellationToken ct)
        {
            var stages = new HashSet<NodeId>();
            ArrayOf<ReferenceDescription> server = await BrowseClosureAsync(peer, ObjectIds.Server,
                ReferenceTypeIds.HasComponent, BrowseDirection.Forward, NodeClass.Object, ct).ConfigureAwait(false);
            ReferenceDescription? root = FindClosureChild(server, new QualifiedName("OpenUSD", m_ns));
            if (root is null)
            {
                return stages;
            }
            if (LocalRemoteId(root.TypeDefinition) != LocalRemoteId(BindingTypes.OpenUsdRootType))
            {
                throw ConfigurationError("The Server's OpenUSD facility has the wrong type.");
            }
            ArrayOf<ReferenceDescription> children = await BrowseClosureAsync(peer, RequiredLocal(root.NodeId),
                ReferenceTypeIds.HasComponent, BrowseDirection.Forward, NodeClass.Object, ct).ConfigureAwait(false);
            ReferenceDescription? directory = FindClosureChild(
                children, new QualifiedName(BindingNames.Representations, m_ns));
            if (directory is null || LocalRemoteId(directory.TypeDefinition) != ObjectTypeIds.FolderType)
            {
                throw ConfigurationError("The OpenUSD facility has no typed Representations directory.");
            }
            ArrayOf<ReferenceDescription> entries = await BrowseClosureAsync(peer, RequiredLocal(directory.NodeId),
                ReferenceTypeIds.Organizes, BrowseDirection.Forward, NodeClass.Object, ct).ConfigureAwait(false);
            for (int i = 0; i < entries.Count; i++)
            {
                if (LocalRemoteId(entries[i].TypeDefinition) != m_representationTypeId)
                {
                    throw ConfigurationError("The Representations directory has an untyped entry.");
                }
                Dictionary<QualifiedName, NodeId> properties = await ClosurePropertiesAsync(
                    peer, RequiredLocal(entries[i].NodeId), ct).ConfigureAwait(false);
                NodeId stage = await ClosureValueAsync<NodeId>(
                    peer, properties, new QualifiedName(BindingNames.Stage, m_ns),
                    ReadNodeId, ct).ConfigureAwait(false);
                if (stage.IsNull)
                {
                    throw ConfigurationError("A representation does not name a Stage.");
                }
                stages.Add(stage);
            }
            return stages;
        }

        private async Task<ClosureSnapshot?> ReadClosureAsync(RemotePeer peer, NodeId stage, CancellationToken ct)
        {
            ClosureHeader? header = await ReadClosureHeaderAsync(peer, stage, ct).ConfigureAwait(false);
            if (header is null)
            {
                return null;
            }
            int cloud = m_session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
            if (cloud < 0)
            {
                throw ConfigurationError("The Stage has no native xRegistry namespace.");
            }
            ushort registryNs = (ushort)cloud;
            NodeId registry = await ReadClosureRegistryAsync(peer, stage, ct).ConfigureAwait(false);
            Dictionary<QualifiedName, NodeId> registryProperties = await ClosurePropertiesAsync(peer, registry, ct)
                .ConfigureAwait(false);
            var scope = XRegistryEntityKey.CreateRegistry(await ClosureValueAsync<string>(peer, registryProperties,
                new QualifiedName(CloudNames.RegistryId, registryNs), ReadNonemptyString, ct).ConfigureAwait(false));
            await RequireClosureXidAsync(peer, registryProperties, scope, registryNs, ct).ConfigureAwait(false);
            Dictionary<NodeId, ReferenceDescription> targets = await ReadClosureTargetsAsync(peer, header.Assets, ct)
                .ConfigureAwait(false);
            ArrayOf<ReferenceDescription> entries = await BrowseClosureAsync(
                peer, header.Manifest, ReferenceTypeIds.Organizes, BrowseDirection.Forward, NodeClass.Object, ct)
                .ConfigureAwait(false);
            if (entries.Count == 0 || entries.Count != targets.Count)
            {
                throw ConfigurationError("There must be one manifest entry for each Assets target.");
            }

            var assets = new Dictionary<NodeId, ClosureAsset>();
            var paths = new Dictionary<string, NodeId>(StringComparer.Ordinal);
            for (int i = 0; i < entries.Count; i++)
            {
                ReferenceDescription entry = entries[i];
                if (entry.BrowseName.NamespaceIndex != m_ns ||
                    LocalRemoteId(entry.TypeDefinition) !=
                        LocalRemoteId(BindingTypes.OpenUsdClosureEntryType))
                {
                    throw ConfigurationError("The ClosureManifest has an untyped or unqualified entry.");
                }
                ClosureAsset asset = await ReadClosureEntryAsync(
                    peer, RequiredLocal(entry.NodeId), targets, registry, scope, registryNs, ct).ConfigureAwait(false);
                if (!assets.TryAdd(asset.Logical, asset) || !paths.TryAdd(asset.Identifier, asset.Logical))
                {
                    throw ConfigurationError("The ClosureManifest has a duplicate logical target or identifier.");
                }
            }
            if (!paths.TryGetValue(header.Root, out NodeId root))
            {
                throw ConfigurationError("The ClosureManifest has no entry for the Stage's root identifier.");
            }
            ValidateDependencyInventory(assets, root);
            return new ClosureSnapshot(header, assets, assets[root]);
        }

        private async Task<ClosureHeader?> ReadClosureHeaderAsync(RemotePeer peer, NodeId stage, CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> children = await BrowseClosureAsync(
                peer, stage, ReferenceTypeIds.HasComponent, BrowseDirection.Forward, NodeClass.Object, ct)
                .ConfigureAwait(false);
            Dictionary<QualifiedName, NodeId> properties = await ClosurePropertiesAsync(peer, stage, ct)
                .ConfigureAwait(false);
            ReferenceDescription? assets = FindClosureChild(children, new QualifiedName(BindingNames.Assets, m_ns));
            ReferenceDescription? manifest = FindClosureChild(
                children, new QualifiedName(BindingNames.ClosureManifest, m_ns));
            var closureId = new QualifiedName(BindingNames.ClosureId, m_ns);
            if (assets is null && manifest is null && !properties.ContainsKey(closureId))
            {
                return null;
            }
            if (assets is null || LocalRemoteId(assets.TypeDefinition) != ObjectTypeIds.FolderType)
            {
                throw ConfigurationError("The advertised staged closure has no qualified Assets folder.");
            }
            if (manifest is null ||
                LocalRemoteId(manifest.TypeDefinition) !=
                    LocalRemoteId(BindingTypes.OpenUsdClosureManifestType))
            {
                throw ConfigurationError("The advertised staged Assets view has no typed ClosureManifest.");
            }
            string id = await ClosureValueAsync<string>(peer, properties, closureId, ReadNonemptyString, ct)
                .ConfigureAwait(false);
            string root = await ClosureValueAsync<string>(peer, properties,
                new QualifiedName(BindingNames.RootLayerIdentifier, m_ns), ReadNonemptyString, ct)
                .ConfigureAwait(false);
            var sessionLayerName = new QualifiedName(BindingNames.SessionLayerIdentifier, m_ns);
            if (!IsClosurePath(root) ||
                (properties.ContainsKey(sessionLayerName) &&
                    !string.IsNullOrEmpty(await ClosureValueAsync<string?>(
                        peer, properties, sessionLayerName, ReadString, ct)
                        .ConfigureAwait(false))))
            {
                throw ConfigurationError("The staged reader requires a hosted relative root without a session layer.");
            }
            var resolverName = new QualifiedName(BindingNames.ResolverContext, m_ns);
            string? resolver = properties.ContainsKey(resolverName)
                ? await ClosureValueAsync<string?>(peer, properties, resolverName, ReadString, ct).ConfigureAwait(false)
                : null;
            return new ClosureHeader(
                stage, id, RequiredLocal(assets.NodeId), RequiredLocal(manifest.NodeId), root, resolver);
        }

        private async Task<NodeId> ReadClosureRegistryAsync(RemotePeer peer, NodeId stage, CancellationToken ct)
        {
            ReferenceDescription stages = await ClosureParentAsync(peer, stage, ReferenceTypeIds.Organizes,
                r => r.BrowseName == new QualifiedName(BindingNames.Stages, m_ns) &&
                    LocalRemoteId(r.TypeDefinition) == ObjectTypeIds.FolderType, ct).ConfigureAwait(false);
            ReferenceDescription root = await ClosureParentAsync(peer, RequiredLocal(stages.NodeId),
                ReferenceTypeIds.HasComponent, r => r.BrowseName == new QualifiedName("OpenUSD", m_ns) &&
                    LocalRemoteId(r.TypeDefinition) == LocalRemoteId(BindingTypes.OpenUsdRootType), ct)
                .ConfigureAwait(false);
            ArrayOf<ReferenceDescription> children = await BrowseClosureAsync(peer, RequiredLocal(root.NodeId),
                ReferenceTypeIds.HasComponent, BrowseDirection.Forward, NodeClass.Object, ct).ConfigureAwait(false);
            ReferenceDescription? registry = FindClosureChild(
                children, new QualifiedName(BindingNames.Artifacts, m_ns));
            return registry is not null &&
                LocalRemoteId(registry.TypeDefinition) == LocalRemoteId(BindingTypes.OpenUsdArtifactRegistryType)
                ? RequiredLocal(registry.NodeId)
                : throw ConfigurationError("The Stage does not belong to a facility with a typed Artifacts Registry.");
        }

        private async Task<Dictionary<NodeId, ReferenceDescription>> ReadClosureTargetsAsync(
            RemotePeer peer, NodeId assets, CancellationToken ct)
        {
            var result = new Dictionary<NodeId, ReferenceDescription>();
            ArrayOf<ReferenceDescription> targets = await BrowseClosureAsync(
                peer, assets, ReferenceTypeIds.Organizes, BrowseDirection.Forward, NodeClass.Object, ct)
                .ConfigureAwait(false);
            for (int i = 0; i < targets.Count; i++)
            {
                ReferenceDescription target = targets[i];
                if (LocalRemoteId(target.TypeDefinition) != LocalRemoteId(BindingTypes.OpenUsdAssetType) ||
                    !result.TryAdd(RequiredLocal(target.NodeId), target))
                {
                    throw ConfigurationError("The Assets view has a duplicate or non-hosted target.");
                }
            }
            return result;
        }

        private async Task<ClosureAsset> ReadClosureEntryAsync(
            RemotePeer peer, NodeId entry, Dictionary<NodeId, ReferenceDescription> targets, NodeId registry,
            XRegistryEntityKey scope, ushort cloud, CancellationToken ct)
        {
            Dictionary<QualifiedName, NodeId> fields = await ClosurePropertiesAsync(peer, entry, ct)
                .ConfigureAwait(false);
            if (fields.ContainsKey(new QualifiedName(BindingNames.OriginResourceXid, m_ns)))
            {
                throw ConfigurationError("A federated closure entry cannot be read as a hosted file.");
            }
            NodeId logical = await ClosureValueAsync<NodeId>(
                peer, fields, new QualifiedName(BindingNames.AssetNodeId, m_ns), ReadNodeId, ct).ConfigureAwait(false);
            if (logical.IsNull || !targets.TryGetValue(logical, out ReferenceDescription? target))
            {
                throw ConfigurationError("The manifest entry does not reference an Assets view target.");
            }
            string versionId = await ClosureValueAsync<string>(peer, fields,
                new QualifiedName(BindingNames.VersionId, m_ns), ReadNonemptyString, ct).ConfigureAwait(false);
            ByteString digest = await ReadClosureDigestAsync(peer, fields, ct).ConfigureAwait(false);
            OpenUsdDigestAlgorithm algorithm = await ReadClosureAlgorithmAsync(peer, fields, ct).ConfigureAwait(false);
            if (digest.Length != DigestLength(algorithm))
            {
                throw ConfigurationError("The manifest digest has the wrong length.");
            }
            ArrayOf<string> paths = await ClosureValueAsync<ArrayOf<string>>(
                peer, fields, new QualifiedName(BindingNames.DependsOn, m_ns),
                static (Variant value, out ArrayOf<string> result) => value.TryGetValue(out result), ct)
                .ConfigureAwait(false);
            ArrayOf<NodeId> dependencies = await ClosureValueAsync<ArrayOf<NodeId>>(
                peer, fields, new QualifiedName(BindingNames.DependencyTargets, m_ns),
                static (Variant value, out ArrayOf<NodeId> result) => value.TryGetValue(out result), ct)
                .ConfigureAwait(false);
            if (paths.IsNull || dependencies.IsNull || paths.Count != dependencies.Count)
            {
                throw ConfigurationError("A closure entry has unmatched dependency arrays.");
            }

            XRegistryEntityKey resource = await ReadLogicalOwnerAsync(peer, logical, target.BrowseName,
                registry, scope, cloud, ct).ConfigureAwait(false);
            var exact = XRegistryEntityKey.CreateVersion(resource, versionId);
            Dictionary<QualifiedName, NodeId> logicalFields = await ClosurePropertiesAsync(peer, logical, ct)
                .ConfigureAwait(false);
            await RequireClosureXidAsync(peer, logicalFields, resource, cloud, ct).ConfigureAwait(false);
            string identifier = await ReadAssetIdentifierAsync(peer, logicalFields, ct).ConfigureAwait(false);
            ArrayOf<ReferenceDescription> components = await BrowseClosureAsync(peer, logical,
                ReferenceTypeIds.HasComponent, BrowseDirection.Forward, NodeClass.Object, ct).ConfigureAwait(false);
            ReferenceDescription? versions = FindClosureChild(
                components, new QualifiedName(CloudNames.Versions, cloud));
            if (versions is null ||
                LocalRemoteId(versions.TypeDefinition) !=
                    LocalRemoteId(BindingTypes.OpenUsdAssetVersionsType))
            {
                throw ConfigurationError("The logical Asset has no native Versions component.");
            }
            NodeId folder = RequiredLocal(versions.NodeId);
            ArrayOf<ReferenceDescription> exactVersions = await BrowseClosureAsync(
                peer, folder, ReferenceTypeIds.Organizes, BrowseDirection.Forward, NodeClass.Object, ct)
                .ConfigureAwait(false);
            ReferenceDescription? file =
                FindClosureChild(exactVersions, new QualifiedName(exact.Identifier, cloud));
            if (file is null || LocalRemoteId(file.TypeDefinition) != LocalRemoteId(BindingTypes.OpenUsdAssetType))
            {
                throw ConfigurationError("The manifest-selected exact Version does not exist.");
            }
            NodeId fileId = RequiredLocal(file.NodeId);
            NodeId versionsType = LocalRemoteId(BindingTypes.OpenUsdAssetVersionsType);
            ReferenceDescription parent = await ClosureParentAsync(peer, fileId, ReferenceTypeIds.Organizes,
                reference => LocalRemoteId(reference.TypeDefinition) == versionsType, ct).ConfigureAwait(false);
            if (fileId == logical || RequiredLocal(parent.NodeId) != folder)
            {
                throw ConfigurationError("The selected File is not a Version of this logical Asset.");
            }
            Dictionary<QualifiedName, NodeId> exactFields = await ClosurePropertiesAsync(peer, fileId, ct)
                .ConfigureAwait(false);
            await RequireClosureXidAsync(peer, exactFields, exact, cloud, ct).ConfigureAwait(false);
            int kind = await ClosureValueAsync<int>(peer, exactFields, new QualifiedName(BindingNames.AssetKind, m_ns),
                static (Variant value, out int result) => value.TryGetValue(out result), ct).ConfigureAwait(false);
            if (!IsClosurePath(identifier) ||
                !Enum.IsDefined(typeof(BindingAssetKind), kind) ||
                exactFields.ContainsKey(new QualifiedName(CloudNames.VersionId, cloud)) ||
                await ReadAssetIdentifierAsync(peer, exactFields, ct).ConfigureAwait(false) != identifier ||
                await ReadClosureAlgorithmAsync(peer, exactFields, ct).ConfigureAwait(false) != algorithm ||
                await ReadClosureDigestAsync(peer, exactFields, ct).ConfigureAwait(false) != digest)
            {
                throw ConfigurationError("The exact File does not match the manifest's identity or digest.");
            }
            return new ClosureAsset(logical, fileId, identifier, (OpenUsdAssetKind)kind, digest, algorithm,
                paths, dependencies);
        }

        private async Task<XRegistryEntityKey> ReadLogicalOwnerAsync(
            RemotePeer peer, NodeId logical, QualifiedName assetName, NodeId registry,
            XRegistryEntityKey scope, ushort cloud, CancellationToken ct)
        {
            ReferenceDescription resources = await ClosureParentAsync(peer, logical, ReferenceTypeIds.Organizes,
                r => LocalRemoteId(r.TypeDefinition) == LocalRemoteId(BindingTypes.OpenUsdAssetCollectionType), ct)
                .ConfigureAwait(false);
            ReferenceDescription group = await ClosureParentAsync(
                peer, RequiredLocal(resources.NodeId), ReferenceTypeIds.Organizes,
                r => LocalRemoteId(r.TypeDefinition) == LocalRemoteId(BindingTypes.OpenUsdAssetGroupType) ||
                    LocalRemoteId(r.TypeDefinition) == LocalRemoteId(BindingTypes.OpenUsdSchemaPluginGroupType), ct)
                .ConfigureAwait(false);
            bool plugin = LocalRemoteId(group.TypeDefinition) ==
                LocalRemoteId(BindingTypes.OpenUsdSchemaPluginGroupType);
            ExpandedNodeId familyType = plugin
                ? BindingTypes.OpenUsdSchemaPluginGroupCollectionType
                : BindingTypes.OpenUsdAssetGroupCollectionType;
            string familyName = plugin ? "usdschemaplugingroups" : "usdassetgroups";
            ReferenceDescription family = await ClosureParentAsync(peer, RequiredLocal(group.NodeId),
                ReferenceTypeIds.Organizes, r => LocalRemoteId(r.TypeDefinition) == LocalRemoteId(familyType), ct)
                .ConfigureAwait(false);
            ReferenceDescription owner = await ClosureParentAsync(peer, RequiredLocal(family.NodeId),
                ReferenceTypeIds.Organizes,
                r => LocalRemoteId(r.TypeDefinition) == LocalRemoteId(BindingTypes.OpenUsdArtifactRegistryType), ct)
                .ConfigureAwait(false);
            if (RequiredLocal(owner.NodeId) != registry ||
                family.BrowseName != new QualifiedName(familyName, m_ns) ||
                resources.BrowseName != new QualifiedName("usdassets", m_ns) ||
                group.BrowseName.NamespaceIndex != cloud ||
                assetName.NamespaceIndex != cloud ||
                string.IsNullOrEmpty(group.BrowseName.Name) ||
                string.IsNullOrEmpty(assetName.Name))
            {
                throw ConfigurationError("The logical Asset has the wrong qualified Registry ownership.");
            }
            await RequireCollectionNameAsync(peer, family, familyName, cloud, ct).ConfigureAwait(false);
            await RequireCollectionNameAsync(peer, resources, "usdassets", cloud, ct).ConfigureAwait(false);
            var groupKey = XRegistryEntityKey.CreateGroup(
                XRegistryCollectionKey.ForGroups(scope, familyName), group.BrowseName.Name!);
            Dictionary<QualifiedName, NodeId> groupFields = await ClosurePropertiesAsync(
                peer, RequiredLocal(group.NodeId), ct).ConfigureAwait(false);
            await RequireClosureXidAsync(peer, groupFields, groupKey, cloud, ct).ConfigureAwait(false);
            return XRegistryEntityKey.CreateResource(XRegistryCollectionKey.ForResources(groupKey, "usdassets"),
                assetName.Name!);
        }

        private async Task RequireCollectionNameAsync(
            RemotePeer peer, ReferenceDescription collection, string expected, ushort cloud, CancellationToken ct)
        {
            Dictionary<QualifiedName, NodeId> fields = await ClosurePropertiesAsync(
                peer, RequiredLocal(collection.NodeId), ct).ConfigureAwait(false);
            if (await ClosureValueAsync<string>(peer, fields, new QualifiedName(CloudNames.CollectionName, cloud),
                ReadNonemptyString, ct).ConfigureAwait(false) != expected)
            {
                throw ConfigurationError("The Registry collection name does not match its qualified ownership.");
            }
        }

        private async Task RequireClosureXidAsync(
            RemotePeer peer, Dictionary<QualifiedName, NodeId> fields, XRegistryEntityKey key,
            ushort cloud, CancellationToken ct)
        {
            if (await ClosureValueAsync<string>(
                peer, fields, new QualifiedName(CloudNames.Xid, cloud), ReadNonemptyString, ct)
                .ConfigureAwait(false) != key.Xid)
            {
                throw ConfigurationError("A Registry Xid does not match the native ownership path.");
            }
        }

        private Task<string> ReadAssetIdentifierAsync(
            RemotePeer peer, Dictionary<QualifiedName, NodeId> fields, CancellationToken ct)
        {
            return ClosureValueAsync<string>(
                peer, fields, new QualifiedName(BindingNames.AssetIdentifier, m_ns), ReadNonemptyString, ct);
        }

        private Task<ByteString> ReadClosureDigestAsync(
            RemotePeer peer, Dictionary<QualifiedName, NodeId> fields, CancellationToken ct)
        {
            return ClosureValueAsync<ByteString>(peer, fields, new QualifiedName(BindingNames.Digest, m_ns),
                static (Variant value, out ByteString digest) => value.TryGetValue(out digest) && !digest.IsNull, ct);
        }

        private async Task<OpenUsdDigestAlgorithm> ReadClosureAlgorithmAsync(
            RemotePeer peer, Dictionary<QualifiedName, NodeId> fields, CancellationToken ct)
        {
            int id = await ClosureValueAsync<int>(peer, fields, new QualifiedName(BindingNames.DigestAlgorithm, m_ns),
                static (Variant value, out int result) => value.TryGetValue(out result), ct).ConfigureAwait(false);
            return (BindingDigest)id switch
            {
                BindingDigest.Sha256 => OpenUsdDigestAlgorithm.Sha256,
                BindingDigest.Sha384 => OpenUsdDigestAlgorithm.Sha384,
                BindingDigest.Sha512 => OpenUsdDigestAlgorithm.Sha512,
                _ => throw ConfigurationError("The manifest has an unsupported digest algorithm.")
            };
        }

        private static int DigestLength(OpenUsdDigestAlgorithm algorithm)
        {
            return algorithm switch
            {
                OpenUsdDigestAlgorithm.Sha256 => 32,
                OpenUsdDigestAlgorithm.Sha384 => 48,
                OpenUsdDigestAlgorithm.Sha512 => 64,
                _ => 0
            };
        }

        private static void ValidateDependencyInventory(Dictionary<NodeId, ClosureAsset> assets, NodeId root)
        {
            var pending = new Stack<NodeId>();
            var reached = new HashSet<NodeId>();
            pending.Push(root);
            while (pending.Count != 0)
            {
                NodeId next = pending.Pop();
                if (!reached.Add(next))
                {
                    continue;
                }
                ClosureAsset source = assets[next];
                for (int i = 0; i < source.Targets.Count; i++)
                {
                    NodeId dependency = source.Targets[i];
                    if (!assets.TryGetValue(dependency, out ClosureAsset? target) ||
                        target.Identifier != source.Dependencies[i])
                    {
                        throw ConfigurationError(
                            "A manifest dependency does not resolve to its anchored Assets target.");
                    }
                    pending.Push(dependency);
                }
            }
            if (reached.Count != assets.Count)
            {
                throw ConfigurationError("The manifest contains assets outside the root's dependency closure.");
            }
        }

        private static bool IsClosurePath(string path)
        {
            if (string.IsNullOrEmpty(path) ||
                path[0] == '/' ||
                SanitizeRelativePath(path) != path.Replace('/', Path.DirectorySeparatorChar))
            {
                return false;
            }
            foreach (string part in path.Split('/'))
            {
                if (part.Length == 0 || part[^1] is '.' or ' ' || IsDevicePathComponent(part))
                {
                    return false;
                }
                foreach (char character in part)
                {
                    if (character is '\\' or ':' or '?' or '#' or '[' or ']' or '"' or '|' or '*' or '>' or '<' ||
                        char.IsControl(character))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool IsDevicePathComponent(string part)
        {
            int extension = part.AsSpan().IndexOf('.');
            string stem = (extension < 0 ? part : part[..extension]).TrimEnd().ToUpperInvariant();
            return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 &&
                    (stem.StartsWith("COM", StringComparison.Ordinal) ||
                        stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                    (stem[3] is (>= '1' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3'));
        }

        private async Task RequireCurrentClosureAsync(RemotePeer peer, ClosureSnapshot snapshot, CancellationToken ct)
        {
            Dictionary<NodeId, ReferenceDescription> targets = await ReadClosureTargetsAsync(
                peer, snapshot.Header.Assets, ct).ConfigureAwait(false);
            ClosureHeader? latest = await ReadClosureHeaderAsync(peer, snapshot.Header.Stage, ct).ConfigureAwait(false);
            if (latest != snapshot.Header ||
                targets.Count != snapshot.Assets.Count ||
                !new HashSet<NodeId>(targets.Keys).SetEquals(snapshot.Assets.Keys))
            {
                throw Unresolved("The Stage's asset closure changed during the read.");
            }
        }

        private async Task<byte[]> ReadExactClosureFileAsync(
            RemotePeer peer, ClosureAsset asset, long remaining, CancellationToken ct)
        {
            long limit = Math.Min(remaining, m_options.MaxAssetBytes);
            if (limit < 0)
            {
                throw ConfigurationError("The asset closure exceeds its byte budget.");
            }
            peer.RequireCurrent();
            var file = new FileTypeClient(m_session, asset.ExactFile, m_session.MessageContext.Telemetry);
            uint handle = await file.OpenAsync((byte)UaFileMode.Read, ct).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            try
            {
                while (true)
                {
                    peer.RequireCurrent();
                    const int length = 8192;
                    ByteString chunk = await file.ReadAsync(handle, length, ct).ConfigureAwait(false);
                    peer.RequireCurrent();
                    if (chunk.IsNull || chunk.Length > length || chunk.Length > limit - buffer.Length)
                    {
                        throw ConfigurationError("An exact Asset File returned an invalid or oversized chunk.");
                    }
                    if (chunk.IsEmpty)
                    {
                        break;
                    }
                    byte[] bytes = chunk.ToArray()!;
                    buffer.Write(bytes, 0, bytes.Length);
                }
                await file.CloseAsync(handle, CancellationToken.None).ConfigureAwait(false);
                peer.RequireCurrent();
            }
            catch
            {
                if (peer.IsCurrent)
                {
                    await file.CloseAfterFailureAsync(handle).ConfigureAwait(false);
                }
                throw;
            }
            byte[] content = buffer.ToArray();
            VerifyDeliveredAsset(asset.Identifier, content, asset.Digest, asset.Algorithm);
            return content;
        }

        private async Task<ReferenceDescription> ClosureParentAsync(
            RemotePeer peer, NodeId node, NodeId reference, Predicate<ReferenceDescription> match, CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> parents = await BrowseClosureAsync(
                peer, node, reference, BrowseDirection.Inverse, NodeClass.Object, ct).ConfigureAwait(false);
            ReferenceDescription? parent = null;
            for (int i = 0; i < parents.Count; i++)
            {
                if (!match(parents[i]))
                {
                    continue;
                }
                if (parent is not null)
                {
                    throw ConfigurationError("An OpenUSD closure node has ambiguous native ownership.");
                }
                parent = parents[i];
            }
            return parent ?? throw ConfigurationError("An OpenUSD closure node has no native owner.");
        }

        private async Task<Dictionary<QualifiedName, NodeId>> ClosurePropertiesAsync(
            RemotePeer peer, NodeId node, CancellationToken ct)
        {
            var properties = new Dictionary<QualifiedName, NodeId>();
            ArrayOf<ReferenceDescription> children = await BrowseClosureAsync(
                peer, node, ReferenceTypeIds.HasProperty, BrowseDirection.Forward, NodeClass.Variable, ct)
                .ConfigureAwait(false);
            for (int i = 0; i < children.Count; i++)
            {
                if (!properties.TryAdd(children[i].BrowseName, RequiredLocal(children[i].NodeId)))
                {
                    throw ConfigurationError("A closure property has more than one qualified occurrence.");
                }
            }
            return properties;
        }

        private async Task<T> ClosureValueAsync<T>(
            RemotePeer peer, Dictionary<QualifiedName, NodeId> properties, QualifiedName name,
            ReadScalar<T> tryRead, CancellationToken ct)
        {
            if (!properties.TryGetValue(name, out NodeId property))
            {
                throw ConfigurationError($"The required closure Property '{name}' is missing.");
            }
            peer.RequireCurrent();
            ReadResponse response = await m_session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = property, AttributeId = Attributes.Value }], ct).ConfigureAwait(false);
            peer.RequireCurrent();
            if (response.Results.Count != 1 ||
                StatusCode.IsNotGood(response.Results[0].StatusCode) ||
                !tryRead(response.Results[0].WrappedValue, out T result))
            {
                throw ConfigurationError($"Closure Property '{name}' did not return a Good typed value.");
            }
            return result;
        }

        private async Task<ArrayOf<ReferenceDescription>> BrowseClosureAsync(
            RemotePeer peer, NodeId node, NodeId reference, BrowseDirection direction, NodeClass classes,
            CancellationToken ct)
        {
            peer.RequireCurrent();
            (ArrayOf<ArrayOf<ReferenceDescription>> results, ArrayOf<ServiceResult> errors) =
                await m_session.ManagedBrowseAsync(
                    null, null, [node], 0, direction, reference, includeSubtypes: false, (uint)classes, ct)
                    .ConfigureAwait(false);
            peer.RequireCurrent();
            if (errors.Count != 1 || !ServiceResult.IsGood(errors[0]) || results.Count != 1)
            {
                throw Unresolved("The Stage did not return a complete closure Browse result.");
            }
            ArrayOf<ReferenceDescription> result = results[0];
            if (result.Count > 4096)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded, "Too many closure references.");
            }
            for (int i = 0; i < result.Count; i++)
            {
                if (result[i].ReferenceTypeId != reference ||
                    result[i].NodeClass != classes ||
                    result[i].IsForward != (direction == BrowseDirection.Forward))
                {
                    throw ConfigurationError("A closure Browse returned an unexpected reference.");
                }
            }
            return result;
        }

        private static ReferenceDescription? FindClosureChild(
            ArrayOf<ReferenceDescription> references, QualifiedName name)
        {
            ReferenceDescription? match = null;
            foreach (ReferenceDescription reference in references)
            {
                if (reference.BrowseName != name)
                {
                    continue;
                }
                if (match is not null)
                {
                    throw ConfigurationError($"Closure child '{name}' is ambiguous.");
                }
                match = reference;
            }
            return match;
        }

        private NodeId RequiredLocal(ExpandedNodeId id)
        {
            NodeId local = LocalRemoteId(id);
            return !local.IsNull ? local : throw ConfigurationError("A closure reference has no local NodeId.");
        }

        private static bool ReadNonemptyString(Variant value, out string result)
        {
            if (value.TryGetValue(out string? text) && !string.IsNullOrEmpty(text))
            {
                result = text;
                return true;
            }
            result = string.Empty;
            return false;
        }

        private sealed record ClosureHeader(
            NodeId Stage, string Id, NodeId Assets, NodeId Manifest, string Root, string? Resolver);

        private sealed record ClosureSnapshot(
            ClosureHeader Header, Dictionary<NodeId, ClosureAsset> Assets, ClosureAsset Root);

        private sealed record ClosureAsset(
            NodeId Logical,
            NodeId ExactFile,
            string Identifier,
            OpenUsdAssetKind Kind,
            ByteString Digest,
            OpenUsdDigestAlgorithm Algorithm,
            ArrayOf<string> Dependencies,
            ArrayOf<NodeId> Targets);
    }
}
