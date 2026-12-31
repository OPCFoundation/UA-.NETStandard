// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.Server.Hosting;
using Opc.Ua.XRegistry;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.OpenUsd.Samples
{
    /// <summary>
    /// One embedded sample scene. The first layer is the root; the others are references.
    /// The same list determines both what the host authorizes and what the sample publishes.
    /// </summary>
    internal sealed class SampleOpenUsdStage
    {
        /// <summary>
        /// Loads the named layers from the sample assembly, optionally renaming the root for delivery.
        /// </summary>
        public SampleOpenUsdStage(
            string scope,
            string stageName,
            ArrayOf<(string Identifier, ArrayOf<string> Dependencies)> layers,
            string? rootResource = null)
        {
            m_scope = scope;
            m_stageName = stageName;
            m_layers = layers;
            m_registry = XRegistryEntityKey.CreateRegistry("urn:opcfoundation:samples:openusd:" + scope);
            m_groups = XRegistryCollectionKey.ForGroups(m_registry, "usdassetgroups");
            m_resources = XRegistryCollectionKey.ForResources(XRegistryEntityKey.CreateGroup(m_groups, scope),
                "usdassets");
            var assets = new ServedAsset[layers.Count];
            for (int i = 0; i < layers.Count; i++)
            {
                string identifier = layers[i].Identifier;
                string resource = i == 0 ? rootResource ?? identifier : identifier;
                using Stream layer = typeof(SampleOpenUsdStage).Assembly.GetManifestResourceStream(resource)
                    ?? throw new InvalidDataException($"Missing embedded OpenUSD layer '{resource}'.");
                using var buffer = new MemoryStream();
                layer.CopyTo(buffer);
                assets[i] = new ServedAsset(identifier,
                    i == 0 ? OpenUsdAssetKindEnum.RootLayer : OpenUsdAssetKindEnum.Reference,
                    ByteString.From(buffer.ToArray()));
            }
            m_assets = assets;
        }

        /// <summary>
        /// Registers the native Registry owner before the manager that publishes the stage.
        /// The host disposes the provider when the server stops.
        /// </summary>
        public IOpcUaServerBuilder Register(IOpcUaServerBuilder builder)
        {
            builder.Services.AddSingleton<IOpenUsdHostedStageProvider>(_ => new Provider(this));
            return builder
                .AddNodeManagers(static (services, _) =>
                    [(Provider)services.GetRequiredService<IOpenUsdHostedStageProvider>()])
                .AddStartupTask((services, _, _) =>
                {
                    IOpenUsdHostedStageProvider provider = services.GetRequiredService<IOpenUsdHostedStageProvider>();
                    if (provider.FindMount(m_scope)?.Stage.ClosureId?.Value is not { Length: > 0 })
                    {
                        throw new ServiceResultException(StatusCodes.BadConfigurationError,
                            $"The sample did not publish its OpenUSD stage '{m_stageName}'.");
                    }
                    return default;
                });
        }

        /// <summary>
        /// Publishes the complete dependency graph or fails server startup.
        /// </summary>
        public ValueTask<(OpenUsdRootState Facility, OpenUsdStageState Stage)> PublishAsync(
            IOpenUsdHostedStageProvider? provider, CancellationToken cancellationToken)
        {
            return OpenUsdHostedStageBootstrap.PublishAsync(
                provider, m_scope, m_assets[0].Identifier, m_assets, m_layers, cancellationToken);
        }

        private readonly string m_scope;
        private readonly string m_stageName;
        private readonly ArrayOf<(string Identifier, ArrayOf<string> Dependencies)> m_layers;
        private readonly ArrayOf<ServedAsset> m_assets;
        private readonly XRegistryEntityKey m_registry;
        private readonly XRegistryCollectionKey m_groups;
        private readonly XRegistryCollectionKey m_resources;

        /// <summary>
        /// An isolated, single-stage Registry. Only the configured group and exact embedded
        /// payloads can be admitted. No write or upload service is exposed.
        /// </summary>
        private sealed class Provider(SampleOpenUsdStage scene) : IOpenUsdHostedStageProvider,
            IAsyncNodeManagerFactory, IXRegistryLocalGroupDomain, IXRegistryLocalPayloadDomain, IAsyncDisposable
        {
            /// <inheritdoc/>
            public ArrayOf<string> NamespacesUris => [Namespaces.OpenUSD, XRegistryWellKnown.XRegistryNamespaceUri];

            /// <inheritdoc/>
            public OpenUsdHostedStageMount? FindMount(string scope)
            {
                return scope == scene.m_scope ? m_mount : null;
            }

            /// <inheritdoc/>
            public async ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken)
            {
                m_directory = Directory.CreateDirectory(Path.Combine(
                    AppContext.BaseDirectory, "openusd-" + Guid.NewGuid().ToString("N")));
                m_store = new FileXRegistryStateStore(scene.m_registry, Path.Combine(m_directory.FullName, "state"),
                    m_directory.FullName, ValidateCheckpoint);
                await m_store.InitializeAsync(new XRegistryStateCheckpoint(
                    new XRegistryStateRevision(scene.m_registry, 0, Guid.NewGuid()),
                    Encode(scene.m_registry.Identifier),
                    [], [new XRegistryCollectionAssignments(scene.m_groups, [])]), cancellationToken)
                    .ConfigureAwait(false);
                // The server owns the manager and invokes its node factory after CreateAsync returns.
                XRegistryRegistrationNodeManager? owner = null;
                owner = new XRegistryRegistrationNodeManager(server, configuration, new XRegistryServerOptions
                {
                    RegistryNamespaceUri = Namespaces.OpenUSD,
                    RegistryId = scene.m_registry.Identifier,
                    SpecVersion = kEdition,
                    StateStore = m_store,
                    RegistrationMount = new XRegistryRegistrationMount(
                        NodeSource.FromFactory(context => CreateFacility(context, owner!)),
                        new ExpandedNodeId(kArtifacts, Namespaces.OpenUSD), ObjectTypeIds.OpenUsdArtifactRegistryType,
                        ["usdassetgroups", "usdschemaplugingroups"])
                    {
                        LocalGroupDomain = this,
                        LocalPayloadDomain = this
                    }
                });
                return owner;
            }

            /// <inheritdoc/>
            public ValueTask<XRegistryLocalGroupGrant?> AuthorizeAsync(
                XRegistryStateRevision revision, XRegistryLocalGroupRequest request, CancellationToken ct)
            {
                return new(revision.Registry == scene.m_registry &&
                    request.Collection == scene.m_groups &&
                    request.SourceIdentity == scene.m_scope
                    ? new XRegistryLocalGroupGrant(scene.m_scope, scene.m_registry.Identifier) : null);
            }

            /// <inheritdoc/>
            public ValueTask<XRegistryLocalPayloadGrant?> AuthorizeAsync(
                XRegistryStateRevision revision, XRegistryLocalPayloadRequest request, CancellationToken ct)
            {
                if (revision.Registry == scene.m_registry && request.Collection == scene.m_resources)
                {
                    foreach (ServedAsset asset in scene.m_assets)
                    {
                        if (request.SourceIdentity == asset.Identifier &&
                            request.ContentType == asset.MediaType &&
                            request.DomainKind == (int)asset.Kind &&
                            request.Content == asset.Bytes)
                        {
                            return new(new XRegistryLocalPayloadGrant(asset.Identifier, scene.m_registry.Identifier));
                        }
                    }
                }
                return new((XRegistryLocalPayloadGrant?)null);
            }

            /// <inheritdoc/>
            public ByteString ComposeManifest(
                XRegistryStateCheckpoint current, XRegistryLocalGroupRequest request, XRegistryEntityKey group)
            {
                return Append(current, group);
            }

            /// <inheritdoc/>
            public ByteString ComposeManifest(
                XRegistryStateCheckpoint current, XRegistryLocalPayloadRequest request,
                XRegistryPayloadReference payload)
            {
                return Append(current, payload.Version);
            }

            /// <inheritdoc/>
            public bool MatchesManifest(
                XRegistryStateCheckpoint current, XRegistryLocalGroupRequest request, XRegistryEntityKey group)
            {
                return Contains(current, group);
            }

            /// <inheritdoc/>
            public bool MatchesManifest(
                XRegistryStateCheckpoint current, XRegistryLocalPayloadRequest request,
                XRegistryPayloadReference payload)
            {
                return Contains(current, payload.Version);
            }

            /// <inheritdoc/>
            XRegistryLocalGroupPlacement IXRegistryLocalGroupDomain.GetPlacement(XRegistryCollectionKey groups)
            {
                return new(
                    ObjectTypeIds.OpenUsdAssetGroupType, [("usdassets", ObjectTypeIds.OpenUsdAssetCollectionType)]);
            }

            /// <inheritdoc/>
            XRegistryResourcePlacement IXRegistryLocalPayloadDomain.GetPlacement(XRegistryCollectionKey collection)
            {
                return XRegistryResourcePlacement.ForPayload(
                    collection, ObjectTypeIds.OpenUsdAssetType, ObjectTypeIds.OpenUsdAssetVersionsType);
            }

            /// <inheritdoc/>
            public GroupState CreateGroup(
                ISystemContext context, GroupCollectionState parent, XRegistryLocalGroupRequest request)
            {
                OpenUsdAssetGroupState group = context.CreateInstanceOfOpenUsdAssetGroupType(parent);
                group.AssetContainerId!.Value = request.SourceIdentity;
                return group;
            }

            /// <inheritdoc/>
            public ResourceState CreateResource(
                ISystemContext context, NodeState parent, XRegistryLocalPayloadRequest request,
                XRegistryPayloadReference payload, ByteString committedBytes)
            {
                OpenUsdAssetState asset = context.CreateInstanceOfOpenUsdAssetType(parent);
                m_files.Add(UsdAssetDelivery.BindRegistryAssetFile(
                    context, asset, request, payload, committedBytes, m_binder));
                AllowViewerReads(asset);
                return asset;
            }

            /// <inheritdoc/>
            public ResourceVersionsState CreateVersions(ISystemContext context, ResourceState logical)
            {
                var asset = (OpenUsdAssetState)logical;
                return asset.CreateOrReplaceVersions(context, context.CreateInstanceOfOpenUsdAssetVersionsType(asset));
            }

            /// <inheritdoc/>
            public async ValueTask DisposeAsync()
            {
                foreach (IFileTypeBinding file in m_files)
                {
                    await file.DisposeAsync().ConfigureAwait(false);
                }
                m_store?.Dispose();
                m_directory?.Delete(recursive: true);
            }

            private NodeStateCollection CreateFacility(ISystemContext context, XRegistryRegistrationNodeManager owner)
            {
                ushort ns = context.NamespaceUris.GetIndexOrAppend(Namespaces.OpenUSD);
                NodeStateCollection nodes = new NodeStateCollection().AddOpcUaOpenUsd(context);
                OpenUsdRootState root = context.CreateInstanceOfOpenUsdRootType(
                    null!, new QualifiedName("OpenUSD", ns));
                root.NodeId = new NodeId("OpenUSD", ns);
                root.AddReference(ReferenceTypeIds.HasComponent, true, Opc.Ua.ObjectIds.Server);
                OpenUsdArtifactRegistryState registry = root.CreateOrReplaceArtifacts(context,
                    context.CreateInstanceOfOpenUsdArtifactRegistryType(root, new QualifiedName("Artifacts", ns)));
                registry.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                registry.RegistryId!.Value = scene.m_registry.Identifier;
                registry.SpecVersion!.Value = kEdition;
                registry.Epoch!.Value = 1u;
                registry.Xid!.Value = "/";
                m_files.Add(m_binder.Bind(registry.Capabilities!, context,
                    Encode("""{"specversions":["1.0.0"],"mutable":[]}""")));
                m_files.Add(m_binder.Bind(registry.Model!, context,
                    Encode("""{"groups":{"usdassetgroups":{},"usdschemaplugingroups":{}}}""")));
                AllowViewerReads(registry.Capabilities!);
                AllowViewerReads(registry.Model!);

                FolderState stages = root.Stages!;
                OpenUsdStageState stage = context.CreateInstanceOfOpenUsdStageType(
                    stages, new QualifiedName(scene.m_stageName, ns));
                stage.ReferenceTypeId = ReferenceTypeIds.Organizes;
                stages.AddChild(stage);
                ServedAsset layer = scene.m_assets[0];
                stage.RootLayerIdentifier!.Value = layer.Identifier;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hash.AppendData(layer.Bytes.ToArray());
                stage.AddRootLayerDigest(context).RootLayerDigest!.Value = ByteString.From(hash.GetHashAndReset());
                stage.AddRootLayerDigestAlgorithm(context).RootLayerDigestAlgorithm!.Value =
                    OpenUsdDigestAlgorithmEnum.Sha256;
                FolderState view = context.CreateInstanceOfFolderType(stage, new QualifiedName("Assets", ns));
                view.ReferenceTypeId = ReferenceTypeIds.HasComponent;
                stage.CreateOrReplaceAssets(context, view);
                context.AssignInstanceChildNodeIds(root);
                NodeId previous = registry.NodeId;
                registry.NodeId = new NodeId(kArtifacts, ns);
                context.AssignInstanceChildNodeIds(registry, previous, root);
                nodes.Add(root);
                m_mount = new OpenUsdHostedStageMount(owner, stage,
                    new XRegistryLocalGroupRequest(scene.m_groups, scene.m_scope));
                return nodes;
            }

            private static void AllowViewerReads(FileState file)
            {
                ArrayOf<RolePermissionType> permissions = ServerDefaultRolePermissions.AnonymousReadOnly;
                foreach (RolePermissionType permission in permissions)
                {
                    if (permission.RoleId == Opc.Ua.ObjectIds.WellKnownRole_Anonymous)
                    {
                        permission.Permissions |= (uint)PermissionType.Call;
                    }
                }
                file.RolePermissions = permissions;
                file.Open!.RolePermissions = permissions;
                file.Read!.RolePermissions = permissions;
                file.Close!.RolePermissions = permissions;
            }

            private void ValidateCheckpoint(XRegistryStateCheckpoint checkpoint)
            {
                var expected = new HashSet<string>(StringComparer.Ordinal) { scene.m_registry.Identifier };
                foreach (XRegistryCollectionAssignments table in checkpoint.AllocationCollections)
                {
                    foreach (XRegistrySourceAssignment row in table.Assignments)
                    {
                        if (table.Collection == scene.m_groups &&
                            row.AuthorityKey == scene.m_scope &&
                            row.Identifier == scene.m_scope)
                        {
                            expected.Add(scene.m_resources.Owner.Xid);
                        }
                        else if (table.Collection != scene.m_resources ||
                            !scene.m_assets.ToList().Exists(asset => asset.Identifier == row.AuthorityKey))
                        {
                            throw new InvalidDataException("Unexpected OpenUSD sample assignment.");
                        }
                    }
                }
                foreach (XRegistryPayloadReference payload in checkpoint.Payloads)
                {
                    expected.Add(payload.Version.Xid);
                }
                string[] records = Records(checkpoint);
                if (records.Length != expected.Count || !expected.SetEquals(records))
                {
                    throw new InvalidDataException("The sample manifest does not match the admitted entities.");
                }
            }

            private static ByteString Encode(string text)
            {
                return ByteString.From(Encoding.UTF8.GetBytes(text));
            }

            private static string[] Records(XRegistryStateCheckpoint checkpoint)
            {
                return Encoding.UTF8.GetString(checkpoint.Manifest.ToArray()).Split('\n');
            }

            private static ByteString Append(XRegistryStateCheckpoint checkpoint, XRegistryEntityKey key)
            {
                return Encode(Encoding.UTF8.GetString(checkpoint.Manifest.ToArray()) + "\n" + key.Xid);
            }

            private static bool Contains(XRegistryStateCheckpoint checkpoint, XRegistryEntityKey key)
            {
                return Array.IndexOf(Records(checkpoint), key.Xid) >= 0;
            }

            private const string kArtifacts = "OpenUSD.Artifacts";
            private const string kEdition = "1.0.0";
            private readonly FileTypeBinder m_binder = new();
            private readonly List<IFileTypeBinding> m_files = [];
            private DirectoryInfo? m_directory;
            private FileXRegistryStateStore? m_store;
            private OpenUsdHostedStageMount? m_mount;
        }
    }
}
