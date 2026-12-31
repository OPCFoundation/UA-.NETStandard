// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.FileSystem;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.OpenUsd;
using Opc.Ua.OpenUsd.Client;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Opc.Ua.XRegistry.Server;
using SiteComposition;
using ClientSession = Opc.Ua.Client.ISession;

namespace Opc.Ua.XRegistry.RegistrationHandoff.Tests
{
    public sealed partial class XRegistryRegistrationPlacementTests
    {
        /// <summary>
        /// A hosted Stage exposes only admitted Assets, with the owner-selected exact file readable
        /// over the stack's encrypted loopback connection.
        /// </summary>
        [Test]
        [Category("Integration")]
        [NonParallelizable]
        public async Task HostedStageDeliversOnlyTheCommittedAssetAndExactBytesAsync()
        {
            using var journal = new MountedPayloadJournal();
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            await using var domain = new FixturePayloadDomain();
            await using var factory = new HostedAssetMountFactory(store, domain);
            await WithHostedAssetWireAsync(factory, async (session, telemetry, ct) =>
            {
                OpenUsdStageState stage = factory.Stage;
                NodeId assets = stage.Assets!.NodeId;
                var missingPayload = new ServedAsset(AssetRequest.SourceIdentity, OpenUsdAssetKindEnum.RootLayer,
                    default, AssetRequest.ContentType);
                XRegistryLocalPayloadResult invalid = await UsdAssetDelivery.AttachStageAssetAsync(
                    factory.Manager, stage, AssetCollection, missingPayload, ct).ConfigureAwait(false);
                Assert.That(invalid.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidArgument));
                var buffer = ByteString.Combine(ByteString.From("prefix"u8), AssetRequest.Content);
                var layer = new ServedAsset("./" + AssetRequest.SourceIdentity, OpenUsdAssetKindEnum.RootLayer,
                    buffer.Slice("prefix"u8.Length), AssetRequest.ContentType);
                var deniedLayer = new ServedAsset(layer.Identifier, OpenUsdAssetKindEnum.Reference,
                    layer.Bytes, layer.MediaType);
                XRegistryLocalPayloadResult denied = await UsdAssetDelivery.AttachStageAssetAsync(
                    factory.Manager, stage, AssetCollection, deniedLayer, ct).ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
                Assert.That(denied.Selection, Is.Null);
                var missing = XRegistryCollectionKey.ForResources(
                    XRegistryEntityKey.CreateGroup(AssetCollection.Owner.OwningCollection!, "NotAdmitted"),
                    AssetCollection.Name);
                XRegistryLocalPayloadResult missingGroup = await UsdAssetDelivery.AttachStageAssetAsync(
                    factory.Manager, stage, missing, layer, ct).ConfigureAwait(false);
                Assert.That(missingGroup.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotFound));
                Assert.That((await BrowseAssetWireAsync(session, assets, ReferenceTypeIds.Organizes, ct)
                    .ConfigureAwait(false)).IsEmpty, Is.True);
                await using (IXRegistryStateRevisionLease before = await store.CaptureAsync(AssetRegistry, ct)
                    .ConfigureAwait(false))
                {
                    Assert.That(before.Checkpoint.Revision.Number, Is.Zero);
                    Assert.That(before.Checkpoint.Payloads.IsEmpty, Is.True);
                }

                XRegistryLocalPayloadResult admitted = await UsdAssetDelivery.AttachStageAssetAsync(
                    factory.Manager, stage, AssetCollection, layer, ct).ConfigureAwait(false);
                Assert.That(admitted.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(admitted.Decision?.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                XRegistryLocalPayloadSelection receipt = admitted.Selection!;
                Assert.That(receipt.ExactVersion.Parent, Is.EqualTo(receipt.LogicalResource));
                Assert.That(receipt.VersionNodeId, Is.Not.EqualTo(receipt.ResourceNodeId));
                XRegistryLocalPayloadResult repeated = await UsdAssetDelivery.AttachStageAssetAsync(
                    factory.Manager, stage, AssetCollection, layer, ct).ConfigureAwait(false);
                Assert.That(repeated.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(repeated.Selection, Is.EqualTo(receipt));
                Assert.That(repeated.Decision, Is.Null);
                var logical = (OpenUsdAssetState)factory.Manager.Find(receipt.ResourceNodeId)!;
                var exact = (OpenUsdAssetState)factory.Manager.Find(receipt.VersionNodeId)!;

                ArrayOf<ReferenceDescription> visible = await BrowseAssetWireAsync(
                    session, assets, ReferenceTypeIds.Organizes, ct).ConfigureAwait(false);
                Assert.That(visible.Count, Is.EqualTo(1));
                Assert.That(visible[0].NodeId, Is.EqualTo(new ExpandedNodeId(receipt.ResourceNodeId)));
                Assert.That(logical.Parent, Is.TypeOf<OpenUsdAssetCollectionState>());
                Assert.That(exact.Parent, Is.SameAs(logical.Versions));
                Assert.That(exact.Digest!.Value, Is.EqualTo(receipt.Payload.Sha256));
                ArrayOf<ReferenceDescription> versions = await BrowseAssetWireAsync(
                    session, logical.Versions!.NodeId, ReferenceTypeIds.Organizes, ct).ConfigureAwait(false);
                Assert.That(versions.Count, Is.EqualTo(1));
                Assert.That(versions[0].NodeId, Is.EqualTo(new ExpandedNodeId(receipt.VersionNodeId)));
                Assert.That(await ReadAssetWireAsync(session, receipt.VersionNodeId, telemetry, ct)
                    .ConfigureAwait(false), Is.EqualTo(AssetRequest.Content));
                Assert.That((await ReadAssetWireAsync(session, factory.Registry.Model!.NodeId, telemetry, ct)
                    .ConfigureAwait(false)).IsEmpty, Is.False);
                Assert.That((await ReadAssetWireAsync(session, factory.Registry.Capabilities!.NodeId, telemetry, ct)
                    .ConfigureAwait(false)).IsEmpty, Is.False);
                await WithConnectorCacheAsync(session, telemetry, async (connector, cache) =>
                {
                    ServiceResultException? missing = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await connector.FetchServedAssetsAsync(cache, ct).ConfigureAwait(false))
                        .ConfigureAwait(false);
                    Assert.That(missing!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConfigurationError));
                    Assert.That(Directory.Exists(cache), Is.False);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// A hosted root and two same-named nested layers become one exact closure only when
        /// all explicitly configured dependency paths and committed definitions match.
        /// </summary>
        [Test]
        [Category("Integration")]
        [NonParallelizable]
        public async Task HostedStagePublishesOnlyTheCompleteAnchoredClosureAsync()
        {
            const string root = "scene/root.usda";
            const string nested = "scene/layers/Fan.usda";
            const string leaf = "scene/shared/Fan.usda";
            OpenUsdStageClosureMember[] plan =
            [
                new(AssetCollection, new ServedAsset(root, OpenUsdAssetKindEnum.Layer,
                    ByteString.From("#usda 1.0\n(\n subLayers = [@./layers/Fan.usda@]\n)\n"u8)),
                    ["./layers/Fan.usda"]),
                new(AssetCollection, new ServedAsset(nested, OpenUsdAssetKindEnum.RootLayer,
                    ByteString.From("#usda 1.0\n(\n subLayers = [@../shared/Fan.usda@]\n)\n"u8)),
                    ["../shared/Fan.usda"]),
                new(AssetCollection, new ServedAsset(leaf, OpenUsdAssetKindEnum.SubLayer,
                    ByteString.From("#usda 1.0\ndef Xform \"SharedFan\" {}\n"u8)),
                    [])
            ];
            ArrayOf<XRegistryLocalPayloadRequest> definitions = [.. plan.Select(member =>
                new XRegistryLocalPayloadRequest(member.Collection, member.Asset.Identifier, member.Asset.MediaType,
                    member.Asset.Bytes) { DomainKind = (int)member.Asset.Kind })];
            using var journal = new MountedPayloadJournal(definitions, admitInitialGroup: true);
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            await using var domain = new FixturePayloadDomain(definitions: definitions);
            var groupDomain = new FixtureGroupDomain();
            await using var factory = new HostedAssetMountFactory(store, domain, root, groupDomain);
            await WithHostedAssetWireAsync(factory, async (session, telemetry, ct) =>
            {
                OpenUsdStageState stage = factory.Stage;
                NodeId assets = stage.Assets!.NodeId;
                ushort ns = stage.BrowseName.NamespaceIndex;
                ArrayOf<ReferenceDescription> groupCollections = await BrowseAssetWireAsync(
                    session, factory.Registry.NodeId, ReferenceTypeIds.Organizes, ct)
                    .ConfigureAwait(false);
                ReferenceDescription collection = groupCollections.ToList()
                    .Single(reference => reference.BrowseName == new QualifiedName(kAssetGroups, ns));
                NodeId groupCollectionType = ExpandedNodeId.ToNodeId(
                    Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdAssetGroupCollectionType, session.NamespaceUris);
                Assert.That(collection.TypeDefinition, Is.EqualTo(new ExpandedNodeId(groupCollectionType)));
                var groups = ExpandedNodeId.ToNodeId(collection.NodeId, session.NamespaceUris);
                Assert.That((await BrowseAssetWireAsync(session, groups, ReferenceTypeIds.Organizes, ct)
                    .ConfigureAwait(false)).IsEmpty, Is.True);
                XRegistryLocalGroupResult admittedGroup = await factory.Manager.AdmitLocalGroupAsync(
                    FixtureGroupRequest, ct).ConfigureAwait(false);
                Assert.That(admittedGroup.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(admittedGroup.Decision?.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                Assert.That(groupDomain.AuthorizationChecks, Is.EqualTo(2));
                XRegistryLocalGroupSelection group = admittedGroup.Selection!;
                ArrayOf<ReferenceDescription> groupReferences = await BrowseAssetWireAsync(
                    session, groups, ReferenceTypeIds.Organizes, ct).ConfigureAwait(false);
                Assert.That(groupReferences.Count, Is.EqualTo(1));
                Assert.That(groupReferences[0].NodeId, Is.EqualTo(new ExpandedNodeId(group.GroupNodeId)));
                Assert.That(groupReferences[0].BrowseName, Is.EqualTo(new QualifiedName(group.Group.Identifier,
                    (ushort)session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri))));
                NodeId assetGroupType = ExpandedNodeId.ToNodeId(
                    Opc.Ua.OpenUsd.ObjectTypeIds.OpenUsdAssetGroupType, session.NamespaceUris);
                Assert.That(groupReferences[0].TypeDefinition, Is.EqualTo(new ExpandedNodeId(assetGroupType)));
                NodeId containerId = await FindChildAsync(group.GroupNodeId,
                    ReferenceTypeIds.HasProperty, "AssetContainerId").ConfigureAwait(false);
                Assert.That((await ReadAssetValueAsync(session, containerId, ct).ConfigureAwait(false))
                    .TryGetValue(out string source), Is.True);
                Assert.That(source, Is.EqualTo(FixtureGroupRequest.SourceIdentity));
                Assert.That(group.ResourceCollections.Count, Is.EqualTo(1));
                Assert.That(group.ResourceCollections[0], Is.EqualTo(AssetCollection));
                for (int i = 0; i < plan.Length; i++)
                {
                    plan[i] = plan[i] with { Collection = group.ResourceCollections[0] };
                }
                XRegistryLocalPayloadResult initial = await factory.Manager.AdmitLocalPayloadAsync(definitions[0], ct)
                    .ConfigureAwait(false);
                Assert.That(initial.Decision?.Disposition, Is.EqualTo(XRegistryStateDisposition.Durable));
                await AssertIncompleteAsync().ConfigureAwait(false);

                OpenUsdStageClosureResult unresolved = await UsdAssetDelivery.PublishStageClosureAsync(
                    factory.Manager, stage,
                    [plan[0], plan[1] with { Dependencies = ["../missing/Fan.usda"] }, plan[2]], ct)
                    .ConfigureAwait(false);
                Assert.That(unresolved.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNotFound));
                Assert.That(domain.AuthorizationChecks, Is.EqualTo(2),
                    "An unresolved plan must not request admission.");
                await AssertIncompleteAsync().ConfigureAwait(false);

                OpenUsdStageClosureResult disconnected = await UsdAssetDelivery.PublishStageClosureAsync(
                    factory.Manager, stage, [plan[0], plan[1] with { Dependencies = [] }, plan[2]], ct)
                    .ConfigureAwait(false);
                Assert.That(disconnected.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidArgument));
                await AssertIncompleteAsync().ConfigureAwait(false);

                var deniedLeaf = new ServedAsset(leaf, OpenUsdAssetKindEnum.Texture,
                    plan[2].Asset.Bytes, plan[2].Asset.MediaType);
                OpenUsdStageClosureResult denied = await UsdAssetDelivery.PublishStageClosureAsync(
                    factory.Manager, stage, [plan[0], plan[1], plan[2] with { Asset = deniedLeaf }], ct)
                    .ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUserAccessDenied));
                await AssertIncompleteAsync().ConfigureAwait(false);

                var changedRoot = new ServedAsset(root, OpenUsdAssetKindEnum.Layer,
                    ByteString.From("#usda 1.0\ndef Xform \"Different\" {}\n"u8));
                OpenUsdStageClosureResult mismatch = await UsdAssetDelivery.PublishStageClosureAsync(
                    factory.Manager, stage, [plan[0] with { Asset = changedRoot }, plan[1], plan[2]], ct)
                    .ConfigureAwait(false);
                Assert.That(mismatch.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNodeIdExists));
                await AssertIncompleteAsync().ConfigureAwait(false);

                OpenUsdStageClosureResult result = await UsdAssetDelivery.PublishStageClosureAsync(
                    factory.Manager, stage, plan, ct).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(result.ClosureId, Is.Not.Null.And.Not.Empty);
                NodeId closureId = await FindChildAsync(stage.NodeId, ReferenceTypeIds.HasProperty, "ClosureId")
                    .ConfigureAwait(false);
                Assert.That((await ReadAssetValueAsync(session, closureId, ct).ConfigureAwait(false))
                    .TryGetValue(out string before), Is.True);
                Assert.That(before, Is.EqualTo(result.ClosureId));
                NodeId manifest = await FindChildAsync(stage.NodeId, ReferenceTypeIds.HasComponent, "ClosureManifest")
                    .ConfigureAwait(false);
                ArrayOf<ReferenceDescription> entries = await BrowseAssetWireAsync(
                    session, manifest, ReferenceTypeIds.Organizes, ct).ConfigureAwait(false);
                ArrayOf<ReferenceDescription> view = await BrowseAssetWireAsync(
                    session, assets, ReferenceTypeIds.Organizes, ct).ConfigureAwait(false);
                Assert.That(entries.Count, Is.EqualTo(3));
                Assert.That(view.Count, Is.EqualTo(3));
                var targets = new Dictionary<string, NodeId>(StringComparer.Ordinal);
                for (int i = 0; i < view.Count; i++)
                {
                    var target = ExpandedNodeId.ToNodeId(view[i].NodeId, session.NamespaceUris);
                    NodeId identifier = await FindChildAsync(target, ReferenceTypeIds.HasProperty, "AssetIdentifier")
                        .ConfigureAwait(false);
                    Assert.That((await ReadAssetValueAsync(session, identifier, ct).ConfigureAwait(false))
                        .TryGetValue(out string path), Is.True);
                    targets.Add(path, target);
                }

                var matched = new HashSet<NodeId>();
                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = ExpandedNodeId.ToNodeId(entries[i].NodeId, session.NamespaceUris);
                    Assert.That((await ReadEntryAsync(entry, "AssetNodeId").ConfigureAwait(false))
                        .TryGetValue(out NodeId logical), Is.True);
                    Assert.That(matched.Add(logical), Is.True);
                    string identifier = targets.Single(pair => pair.Value == logical).Key;
                    string[] dependencies = identifier == root ? [nested] : identifier == nested ? [leaf] : [];
                    Assert.That((await ReadEntryAsync(entry, "DependsOn").ConfigureAwait(false))
                        .TryGetValue(out ArrayOf<string> paths), Is.True);
                    Assert.That(paths.ToArray(), Is.EqualTo(dependencies));
                    Assert.That((await ReadEntryAsync(entry, "DependencyTargets").ConfigureAwait(false))
                        .TryGetValue(out ArrayOf<NodeId> pairedTargets), Is.True);
                    Assert.That(pairedTargets.ToArray(),
                        Is.EqualTo(dependencies.Select(path => targets[path]).ToArray()));
                    ArrayOf<ReferenceDescription> fields = await BrowseAssetWireAsync(
                        session, entry, ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                    Assert.That(fields.ToList().Any(reference => reference.BrowseName.Name == "OriginResourceXid"),
                        Is.False);
                    Assert.That((await ReadEntryAsync(entry, "VersionId").ConfigureAwait(false))
                        .TryGetValue(out string version), Is.True);
                    var state = (OpenUsdAssetState)factory.Manager.Find(logical)!;
                    ArrayOf<ReferenceDescription> versions = await BrowseAssetWireAsync(
                        session, state.Versions!.NodeId, ReferenceTypeIds.Organizes, ct).ConfigureAwait(false);
                    var exact = ExpandedNodeId.ToNodeId(
                        versions.ToList().Single(reference => reference.BrowseName.Name == version).NodeId,
                        session.NamespaceUris);
                    Assert.That(exact, Is.Not.EqualTo(logical));
                    Assert.That((await ReadEntryAsync(entry, "Digest").ConfigureAwait(false))
                        .TryGetValue(out ByteString digest), Is.True);
                    NodeId exactDigest = await FindChildAsync(exact, ReferenceTypeIds.HasProperty, "Digest")
                        .ConfigureAwait(false);
                    Assert.That((await ReadAssetValueAsync(session, exactDigest, ct).ConfigureAwait(false))
                        .TryGetValue(out ByteString selectedDigest), Is.True);
                    Assert.That(digest, Is.EqualTo(selectedDigest));
                    Assert.That((await ReadEntryAsync(entry, "DigestAlgorithm").ConfigureAwait(false))
                        .TryGetValue(out int algorithm), Is.True);
                    Assert.That(algorithm, Is.EqualTo((int)OpenUsdDigestAlgorithmEnum.Sha256));
                    Assert.That(await ReadAssetWireAsync(session, exact, telemetry, ct).ConfigureAwait(false),
                        Is.EqualTo(definitions.ToList().Single(definition => definition.SourceIdentity == identifier)
                            .Content));
                    ((MethodState)state.Open!).OnCall = (_, _) =>
                        new ValueTask<ServiceResult>((ServiceResult)StatusCodes.BadNotSupported);
                }

                await WithConnectorCacheAsync(session, telemetry, async (connector, cache) =>
                {
                    List<OpenUsdConnector.FetchedAsset> fetched = await connector.FetchServedAssetsAsync(cache, ct)
                        .ConfigureAwait(false);
                    Assert.That(fetched.Select(asset => asset.Identifier),
                        Is.EquivalentTo(new[] { root, nested, leaf }));
                    foreach (OpenUsdConnector.FetchedAsset asset in fetched)
                    {
                        ServedAsset supplied = plan.Single(member => member.Asset.Identifier == asset.Identifier).Asset;
                        Assert.That(asset.DigestVerified, Is.True);
                        Assert.That(File.ReadAllBytes(asset.LocalPath), Is.EqualTo(supplied.Bytes.ToArray()));
                    }
                    OpenUsdConnector.RepresentationInfo rep =
                        (await connector.DiscoverRepresentationAsync(ct).ConfigureAwait(false))!;
                    rep.RootLayerDigest = initial.Selection!.Payload.Sha256;
                    rep.DigestAlgorithm = OpenUsdDigestAlgorithm.Sha256;
                    Assert.That(await connector.VerifyStageDigestAsync(rep, ct).ConfigureAwait(false), Is.True);
                }).ConfigureAwait(false);

                OpenUsdClosureEntryState badEntry = entries.ToList()
                    .Select(entry => (OpenUsdClosureEntryState)factory.Manager.Find(
                        ExpandedNodeId.ToNodeId(entry.NodeId, session.NamespaceUris))!)
                    .Single(entry => entry.AssetNodeId!.Value == targets[root]);
                ArrayOf<NodeId> originalTargets = badEntry.DependencyTargets!.Value;
                badEntry.DependencyTargets.Value = [targets[leaf]];
                try
                {
                    await WithConnectorCacheAsync(session, telemetry, async (connector, cache) =>
                    {
                        ServiceResultException? mismatch = await Assert.ThrowsAsync<ServiceResultException>(
                            async () => await connector.FetchServedAssetsAsync(cache, ct).ConfigureAwait(false))
                            .ConfigureAwait(false);
                        Assert.That(mismatch!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConfigurationError));
                        Assert.That(Directory.Exists(cache), Is.False);
                    }).ConfigureAwait(false);
                }
                finally
                {
                    badEntry.DependencyTargets.Value = originalTargets;
                }

                XRegistryLocalPayloadResult extra = await UsdAssetDelivery.AttachStageAssetAsync(
                    factory.Manager, stage, AssetCollection, plan[2].Asset, ct).ConfigureAwait(false);
                Assert.That(extra.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
                Assert.That((await ReadAssetValueAsync(session, closureId, ct).ConfigureAwait(false))
                    .TryGetValue(out string after), Is.True);
                Assert.That(after, Is.EqualTo(before));

                async Task AssertIncompleteAsync()
                {
                    Assert.That((await BrowseAssetWireAsync(session, assets, ReferenceTypeIds.Organizes, ct)
                        .ConfigureAwait(false)).IsEmpty, Is.True);
                    ArrayOf<ReferenceDescription> components = await BrowseAssetWireAsync(
                        session, stage.NodeId, ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                    Assert.That(components.ToList().Any(reference => reference.BrowseName.Name == "ClosureManifest"),
                        Is.False);
                    ArrayOf<ReferenceDescription> properties = await BrowseAssetWireAsync(
                        session, stage.NodeId, ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                    Assert.That(properties.ToList().Any(reference => reference.BrowseName.Name == "ClosureId"),
                        Is.False);
                }

                async Task<NodeId> FindChildAsync(NodeId parent, NodeId referenceType, string name)
                {
                    ArrayOf<ReferenceDescription> children = await BrowseAssetWireAsync(
                        session, parent, referenceType, ct).ConfigureAwait(false);
                    ReferenceDescription child = children.ToList().Single(
                        reference => reference.BrowseName == new QualifiedName(name, ns));
                    return ExpandedNodeId.ToNodeId(child.NodeId, session.NamespaceUris);
                }

                async Task<Variant> ReadEntryAsync(NodeId entry, string name)
                {
                    NodeId property = await FindChildAsync(entry, ReferenceTypeIds.HasProperty, name)
                        .ConfigureAwait(false);
                    return await ReadAssetValueAsync(session, property, ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Changes the real hosted marker during the exact Version's read, not before discovery.
        /// The connected reader must discard the downloaded bytes without publishing them to cache.
        /// </summary>
        [Test]
        [Category("Integration")]
        [NonParallelizable]
        public async Task HostedConnectorRefusesAClosureChangedDuringExactReadAsync()
        {
            using var journal = new MountedPayloadJournal();
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            await using var domain = new FixturePayloadDomain();
            await using var factory = new HostedAssetMountFactory(store, domain);
            await WithHostedAssetWireAsync(factory, async (session, telemetry, ct) =>
            {
                var asset = new ServedAsset(AssetRequest.SourceIdentity, OpenUsdAssetKindEnum.RootLayer,
                    AssetRequest.Content, AssetRequest.ContentType);
                OpenUsdStageClosureResult closure = await UsdAssetDelivery.PublishStageClosureAsync(
                    factory.Manager, factory.Stage, [new(AssetCollection, asset, [])], ct).ConfigureAwait(false);
                Assert.That(closure.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                XRegistryLocalPayloadResult selected = await factory.Manager.AdmitLocalPayloadAsync(AssetRequest, ct)
                    .ConfigureAwait(false);
                Assert.That(selected.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                var file = (OpenUsdAssetState)factory.Manager.Find(selected.Selection!.VersionNodeId)!;
                var read = (MethodState)file.Read!;
                MethodCallHandler original = read.OnCall!;
                bool changed = false;
                read.OnCall = async (context, call) =>
                {
                    ServiceResult status = await original(context, call).ConfigureAwait(false);
                    if (!changed)
                    {
                        factory.Stage.ClosureId!.Value = Guid.NewGuid().ToString("N");
                        changed = true;
                    }
                    return status;
                };
                await WithConnectorCacheAsync(session, telemetry, async (connector, cache) =>
                {
                    ServiceResultException? stale = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await connector.FetchServedAssetsAsync(cache, ct).ConfigureAwait(false))
                        .ConfigureAwait(false);
                    Assert.That(stale!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadNoMatch), stale.Message);
                    Assert.That(changed, Is.True, "The fixture must reach the exact Version's Read callback.");
                    Assert.That(Directory.Exists(cache), Is.False);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        private static async Task WithConnectorCacheAsync(
            ClientSession session, ITelemetryContext telemetry, Func<OpenUsdConnector, string, Task> exercise)
        {
            string directory = Path.Combine(Path.GetTempPath(), "openusd-cache-" + Guid.NewGuid().ToString("N"));
            await using var connector =
                new OpenUsdConnector(session, new MockUsdSink(), new OpenUsdConnectorOptions(), telemetry);
            try
            {
                await exercise(connector, directory).ConfigureAwait(false);
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        /// <summary>
        /// Starts the actual Site sample with an externally configured owner and reads its embedded shell.
        /// </summary>
        [Test]
        [Category("Integration")]
        [NonParallelizable]
        public async Task HostedSiteSamplePublishesItsEmbeddedClosureThroughTheConfiguredMountAsync()
        {
            const string root = "Site.usda";
            using Stream layer = typeof(SiteNodeManager).Assembly.GetManifestResourceStream(root)!;
            using var content = new MemoryStream();
            await layer.CopyToAsync(content).ConfigureAwait(false);
            byte[] expected = content.ToArray();
            Assert.That(expected, Is.Not.Empty);
            var definition = new XRegistryLocalPayloadRequest(
                AssetCollection, root, "model/vnd.usda", ByteString.From(expected.AsSpan()))
            {
                DomainKind = (int)OpenUsdAssetKindEnum.RootLayer
            };
            using var journal = new MountedPayloadJournal([definition], admitInitialGroup: true);
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            await using var domain = new FixturePayloadDomain(definitions: [definition]);
            var groupDomain = new FixtureGroupDomain();
            await using var factory = new HostedAssetMountFactory(store, domain, root, groupDomain, "site");
            await WithHostedAssetWireAsync(factory, async (session, telemetry, ct) =>
            {
                Assert.That(factory.Stage.ClosureId?.Value, Is.Not.Null.And.Not.Empty);
                Assert.That(groupDomain.AuthorizationChecks, Is.EqualTo(2));
                Assert.That(domain.AuthorizationChecks, Is.EqualTo(2));
                await WithConnectorCacheAsync(session, telemetry, async (connector, cache) =>
                {
                    List<OpenUsdConnector.FetchedAsset> files = await connector.FetchServedAssetsAsync(cache, ct)
                        .ConfigureAwait(false);
                    OpenUsdConnector.FetchedAsset file = files.Single();
                    Assert.That(file.Identifier, Is.EqualTo(root));
                    Assert.That(file.DigestVerified, Is.True);
                    Assert.That(File.ReadAllBytes(file.LocalPath), Is.EqualTo(expected));
                }).ConfigureAwait(false);
            }, new SiteNodeManagerFactory(options: null, openUsdMounts: factory)).ConfigureAwait(false);
        }

        private static async Task WithHostedAssetWireAsync(
            HostedAssetMountFactory factory,
            Func<ClientSession, ITelemetryContext, CancellationToken, Task> exercise,
            IAsyncNodeManagerFactory? sample = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            CancellationToken ct = timeout.Token;
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            string directory = Path.Combine(Path.GetTempPath(), "openusd-wire-" + Guid.NewGuid().ToString("N"));
            var host = new ServerFixture<StandardServer>(context =>
            {
                var server = new StandardServer(context);
                server.AddNodeManager(factory);
                if (sample is not null)
                {
                    server.AddNodeManager(sample);
                }
                return server;
            })
            {
                SecurityNone = false,
                AutoAccept = false,
                StartupCancellationToken = ct
            };
            try
            {
                await host.StartAsync(directory).ConfigureAwait(false);
                await using var client = new ClientFixture(telemetry);
                client.UseSubscriptionEngineFactory(ClassicSubscriptionEngineFactory.Instance);
                await client.LoadClientConfigurationAsync(directory).ConfigureAwait(false);
                await PinAssetPeersAsync(host.Config, client.Config, telemetry, ct).ConfigureAwait(false);
                await using ClientSession session = await client.ConnectAsync(
                    new Uri($"opc.tcp://localhost:{host.Port}"), SecurityPolicies.Basic256Sha256)
                    .ConfigureAwait(false);
                Assert.That(session.ConfiguredEndpoint.Description.SecurityMode,
                    Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                await exercise(session, telemetry, ct).ConfigureAwait(false);
            }
            finally
            {
                await host.StopAsync().ConfigureAwait(false);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
        }

        private static async Task<Variant> ReadAssetValueAsync(
            ClientSession session, NodeId node, CancellationToken ct)
        {
            ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = node, AttributeId = Attributes.Value }], ct).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
            return response.Results[0].WrappedValue;
        }

        private static async Task<ArrayOf<ReferenceDescription>> BrowseAssetWireAsync(
            ClientSession session, NodeId node, NodeId referenceType, CancellationToken ct)
        {
            BrowseResponse response = await session.BrowseAsync(
                null,
                new ViewDescription(),
                0,
                [new BrowseDescription
                {
                    NodeId = node,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = referenceType,
                    ResultMask = (uint)BrowseResultMask.All
                }],
                ct).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
            Assert.That(response.Results[0].ContinuationPoint.IsNull, Is.True);
            return response.Results[0].References;
        }

        private static async Task<ByteString> ReadAssetWireAsync(
            ClientSession session, NodeId fileId, ITelemetryContext telemetry, CancellationToken ct)
        {
            var file = new FileTypeClient(session, fileId, telemetry);
            uint handle = await file.OpenAsync((byte)UaFileMode.Read, ct).ConfigureAwait(false);
            try
            {
                return await file.ReadAsync(handle, 4096, ct).ConfigureAwait(false);
            }
            finally
            {
                await file.CloseAsync(handle, ct).ConfigureAwait(false);
            }
        }

        private static async Task PinAssetPeersAsync(
            ApplicationConfiguration server, ApplicationConfiguration client, ITelemetryContext telemetry,
            CancellationToken ct)
        {
            using Certificate serverCert = (await server.SecurityConfiguration.FindApplicationCertificateAsync(
                SecurityPolicies.Basic256Sha256, false, telemetry, ct).ConfigureAwait(false))!;
            using Certificate clientCert = (await client.SecurityConfiguration.FindApplicationCertificateAsync(
                SecurityPolicies.Basic256Sha256, false, telemetry, ct).ConfigureAwait(false))!;
            string serverPin = serverCert.Thumbprint;
            string clientPin = clientCert.Thumbprint;
            client.SecurityConfiguration.AutoAcceptUntrustedCertificates = false;
            client.CertificateManager!.AcceptError = (cert, error) =>
                error.StatusCode == StatusCodes.BadCertificateUntrusted &&
                string.Equals(cert.Thumbprint, serverPin, StringComparison.Ordinal);
            server.CertificateManager!.AcceptError = (cert, error) =>
                error.StatusCode == StatusCodes.BadCertificateUntrusted &&
                string.Equals(cert.Thumbprint, clientPin, StringComparison.Ordinal);
        }

        private sealed class HostedAssetMountFactory(
            FileXRegistryStateStore store, FixturePayloadDomain domain, string? root = null,
            FixtureGroupDomain? groupDomain = null, string? scope = null) :
            IAsyncNodeManagerFactory, IOpenUsdHostedStageProvider, IAsyncDisposable
        {
            public ArrayOf<string> NamespacesUris =>
                [OpenUsd.Namespaces.OpenUSD, XRegistryWellKnown.XRegistryNamespaceUri];

            public XRegistryRegistrationNodeManager Manager { get; private set; } = null!;
            public OpenUsdArtifactRegistryState Registry { get; private set; } = null!;
            public OpenUsdStageState Stage { get; private set; } = null!;

            public OpenUsdHostedStageMount? FindMount(string requestedScope)
            {
                return groupDomain is not null && requestedScope == scope
                    ? new OpenUsdHostedStageMount(Manager, Stage, FixtureGroupRequest)
                    : null;
            }

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server, ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                XRegistryServerOptions options = FixtureMountOptions(NodeSource.FromFactory(context =>
                    BuildFixtureFacility(context, m_files,
                        (registry, _, _) => Registry = registry, stage =>
                        {
                            stage.RootLayerIdentifier!.Value = root ?? AssetRequest.SourceIdentity;
                            Stage = stage;
                        }, seedAssetGroup: groupDomain is null, registerFixtureRepresentation: scope is null)));
                options.StateStore = store;
                options.RegistrationMount = options.RegistrationMount! with
                {
                    LocalPayloadDomain = domain,
                    LocalGroupDomain = groupDomain
                };
                Manager = new XRegistryRegistrationNodeManager(server, configuration, options);
                return new ValueTask<IAsyncNodeManager>(Manager);
            }

            public async ValueTask DisposeAsync()
            {
                foreach (IFileTypeBinding file in m_files)
                {
                    await file.DisposeAsync().ConfigureAwait(false);
                }
            }

            private readonly List<IFileTypeBinding> m_files = [];
        }
    }
}
