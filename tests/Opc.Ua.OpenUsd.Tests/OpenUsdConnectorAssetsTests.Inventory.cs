// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.FileSystem;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.OpenUsd.Tests;
using Opc.Ua.XRegistry;
using Ua = Opc.Ua;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    public sealed partial class OpenUsdConnectorAssetsTests
    {
        /// <summary>
        /// Start from the two public directories, not the owner's instance IDs. The registry
        /// and the stage must lead to the very same hosted files through different references.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-OU-AssetDelivery-01")]
        [Category("CTT-OU-AssetDelivery-02")]
        [Category("CTT-OU-AssetDelivery-03")]
        [Category("CTT-OU-AssetDelivery-09")]
        [Category("CTT-OU-ArtifactRegistry-05")]
        [Category("CTT-OU-ArtifactRegistry-10")]
        [Category("CTT-OU-Integrity-02")]
        [Category("CTT-OU-Integrity-03")]
        [NonParallelizable]
        public async Task SignedInventoryResolvesEveryManifestSelectionToRegistryBytesAsync()
        {
            HostedStage definition = AssemblyStage();
            await using var host = new StagedOpenUsdHost([definition]);
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            OpenUsdStageState stage = await PublishAssemblyAsync(host, definition);
            var graph = new Inventory(session);
            NodeId facility = await graph.ComponentAsync(Ua.ObjectIds.Server, "OpenUSD");
            NodeId registry = await graph.ComponentAsync(facility, "Artifacts");
            await graph.RequireTypeAsync(registry, 97);
            NodeId directory = await graph.ComponentAsync(facility, "Stages");
            NodeId descriptor = (await graph.MembersAsync(directory)).Single();
            await graph.RequireTypeAsync(descriptor, 27);
            Assert.That(descriptor, Is.EqualTo(stage.NodeId));
            string marker = await ReadMarkerAsync(session, stage);
            Dictionary<QualifiedName, NodeId> stageFields = await graph.FieldsAsync(descriptor);
            Assert.That(stageFields.ContainsKey(graph.Binding("SessionLayerIdentifier")), Is.False);
            Assert.That(await ValueAsync(session, stageFields[graph.Binding("RootLayerIdentifier")]),
                Is.EqualTo(Variant.From("assembly.usda")));
            Assert.That(await ValueAsync(session, stageFields[graph.Binding("RootLayerDigestAlgorithm")]),
                Is.EqualTo(Variant.From(1)));
            NodeId assets = await graph.ComponentAsync(descriptor, "Assets");
            NodeId manifest = await graph.ComponentAsync(descriptor, "ClosureManifest");
            await graph.RequireTypeAsync(assets, Ua.ObjectTypeIds.FolderType);
            await graph.RequireTypeAsync(manifest, 182);

            var families = await graph.BrowseAsync(registry, Ua.ReferenceTypeIds.Organizes);
            NodeId groups = graph.Local(families.Single(r => r.BrowseName == graph.Binding("usdassetgroups")));
            await graph.RequireTypeAsync(groups, 203);
            NodeId group = (await graph.MembersAsync(groups)).Single();
            await graph.RequireTypeAsync(group, 98);
            var collections = await graph.BrowseAsync(group, Ua.ReferenceTypeIds.Organizes);
            NodeId resources = graph.Local(collections.Single(r => r.BrowseName == graph.Binding("usdassets")));
            await graph.RequireTypeAsync(resources, 207);
            var logicalFiles = await graph.BrowseAsync(resources, Ua.ReferenceTypeIds.Organizes);
            NodeId[] targets = await graph.MembersAsync(assets);
            Assert.That(targets, Has.Length.EqualTo(2).And.Unique);
            Assert.That(targets, Is.EquivalentTo(logicalFiles.Select(graph.Local)));
            var byName = new Dictionary<string, NodeId>(StringComparer.Ordinal);
            foreach (NodeId target in targets)
            {
                await graph.RequireTypeAsync(target, 88);
                byName.Add(await graph.StringAsync(target, graph.Binding("AssetIdentifier")), target);
            }
            string[] expectedPaths = ["assembly.usda", "parts/rotor.usda"];
            Assert.That(byName.Keys, Is.EquivalentTo(expectedPaths));

            NodeId[] entries = await graph.MembersAsync(manifest);
            Assert.That(entries, Has.Length.EqualTo(2));
            var resolved = new HashSet<NodeId>();
            ulong size = 0;
            foreach (NodeId entry in entries)
            {
                await graph.RequireTypeAsync(entry, 183);
                Dictionary<QualifiedName, NodeId> fields = await graph.FieldsAsync(entry);
                Assert.That(fields.ContainsKey(graph.Binding("OriginResourceXid")), Is.False);
                Variant selected = await ValueAsync(session, fields[graph.Binding("AssetNodeId")]);
                Assert.That(selected.TryGetValue(out NodeId logical), Is.True);
                Assert.That(resolved.Add(logical), Is.True);
                ServedAsset expected = definition.Assets.ToList().Single(a => byName[a.Identifier] == logical);
                bool root = logical == byName["assembly.usda"];
                Variant paths = await ValueAsync(session, fields[graph.Binding("DependsOn")]);
                Variant dependencies = await ValueAsync(session, fields[graph.Binding("DependencyTargets")]);
                Assert.That(paths.TryGetValue(out ArrayOf<string> names), Is.True);
                Assert.That(dependencies.TryGetValue(out ArrayOf<NodeId> ids), Is.True);
                Assert.That(names.IsNull || ids.IsNull, Is.False);
                string[] direct = root ? ["parts/rotor.usda"] : [];
                Assert.That(names.ToArray(), Is.EqualTo(direct));
                Assert.That(ids.ToArray(), Is.EqualTo(direct.Select(name => byName[name]).ToArray()));
                string version = await graph.StringAsync(entry, graph.Binding("VersionId"));
                ReferenceDescription resource = logicalFiles.Single(r => graph.Local(r) == logical);
                NodeId exact = await graph.ResolveVersionAsync(resource, version);
                Variant digest = await ValueAsync(session, fields[graph.Binding("Digest")]);
                Assert.That(await ValueAsync(session, fields[graph.Binding("DigestAlgorithm")]),
                    Is.EqualTo(Variant.From(1)));
                foreach (NodeId file in new[] { logical, exact })
                {
                    Dictionary<QualifiedName, NodeId> metadata = await graph.FieldsAsync(file);
                    Assert.That(await ValueAsync(session, metadata[graph.Binding("AssetIdentifier")]),
                        Is.EqualTo(Variant.From(expected.Identifier)));
                    Assert.That(await ValueAsync(session, metadata[graph.Binding("Digest")]), Is.EqualTo(digest));
                    Assert.That(await ValueAsync(session, metadata[graph.Binding("DigestAlgorithm")]),
                        Is.EqualTo(Variant.From(1)));
                    Assert.That(await ValueAsync(session, metadata[graph.Binding("MediaType")]),
                        Is.EqualTo(Variant.From(expected.MediaType)));
                    Assert.That(await ValueAsync(session, metadata[graph.Cloud("ContentType")]),
                        Is.EqualTo(Variant.From(expected.MediaType)));
                }
                Dictionary<QualifiedName, NodeId> properties = await graph.FieldsAsync(exact);
                Variant length = await ValueAsync(session, properties[new QualifiedName("Size")]);
                Assert.That(length.TryGetValue(out ulong bytes), Is.True);
                Assert.That(bytes, Is.EqualTo((ulong)expected.Bytes.Length));
                size += bytes;
                byte[] content = await ReadFileAsync(session, exact);
                Assert.That(content, Is.EqualTo(expected.Bytes.ToArray()));
                Assert.That(digest, Is.EqualTo(Variant.From(Sha256Of(content))));
                if (root)
                {
                    Assert.That(await ValueAsync(session, stageFields[graph.Binding("RootLayerDigest")]),
                        Is.EqualTo(digest));
                }
            }
            Assert.That(resolved, Is.EquivalentTo(targets));
            Assert.That(size, Is.EqualTo((ulong)definition.Assets.ToList().Sum(a => a.Bytes.Length)));
            Assert.That(await ReadMarkerAsync(session, stage), Is.EqualTo(marker));
        }

        [Test]
        [Category("Integration")]
        [Category("CTT-OU-Representation-02")]
        [Category("CTT-OU-Representation-03")]
        [Category("CTT-OU-RepresentationRegistry-02")]
        [Category("CTT-OU-RepresentationRegistry-03")]
        [NonParallelizable]
        public async Task DirectoryMembershipDoesNotReplaceTheRepresentedOwnerAsync()
        {
            await using var host = new StagedOpenUsdHost(
                [new HostedStage("west.usda", [], false), new HostedStage("east.usda", [], false)]);
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            var graph = new Inventory(session);
            NodeId facility = await graph.ComponentAsync(Ua.ObjectIds.Server, "OpenUSD");
            NodeId directory = await graph.ComponentAsync(facility, "Representations");
            NodeId[] reps = await graph.MembersAsync(directory);
            Assert.That(reps, Has.Length.EqualTo(2).And.Unique);
            var roots = new List<string>();
            foreach (NodeId rep in reps)
            {
                await graph.RequireTypeAsync(rep, 32);
                var parents = await graph.BrowseAsync(rep, Ua.ReferenceTypeIds.HierarchicalReferences,
                    BrowseDirection.Inverse, includeSubtypes: true);
                Assert.That(parents, Has.Count.EqualTo(2));
                ReferenceDescription owner = parents.Single(r => r.ReferenceTypeId == Ua.ReferenceTypeIds.HasAddIn);
                Assert.That(owner.NodeClass, Is.EqualTo(NodeClass.Object));
                Assert.That(graph.Local(owner), Is.Not.EqualTo(directory));
                Assert.That(graph.Local(parents.Single(r => r.ReferenceTypeId == Ua.ReferenceTypeIds.Organizes)),
                    Is.EqualTo(directory));
                Variant link = await ValueAsync(session, (await graph.FieldsAsync(rep))[graph.Binding("Stage")]);
                Assert.That(link.TryGetValue(out NodeId stage), Is.True);
                await graph.RequireTypeAsync(stage, 27);
                string root = await graph.StringAsync(stage, graph.Binding("RootLayerIdentifier"));
                Assert.That(owner.BrowseName, Is.EqualTo(graph.Binding(root == "west.usda" ? "Owner0" : "Owner1")));
                roots.Add(root);
            }
            string[] expectedRoots = ["west.usda", "east.usda"];
            Assert.That(roots, Is.EquivalentTo(expectedRoots));
        }

        [Test]
        [Category("Integration")]
        [Category("CTT-OU-AssetDelivery-04")]
        [Category("CTT-OU-AssetDelivery-10")]
        [NonParallelizable]
        public async Task DeliverySessionCannotChangeManifestOrEitherFileRoleAsync()
        {
            HostedStage definition = AssemblyStage();
            await using var host = new StagedOpenUsdHost([definition]);
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            OpenUsdStageState stage = await PublishAssemblyAsync(host, definition);
            string marker = await ReadMarkerAsync(session, stage);
            var graph = new Inventory(session);
            NodeId[] entries = await graph.MembersAsync(stage.ClosureManifest!.NodeId);
            Assert.That(entries, Has.Length.EqualTo(2));
            foreach (NodeId entry in entries)
            {
                Dictionary<QualifiedName, NodeId> fields = await graph.FieldsAsync(entry);
                Assert.That(fields, Has.Count.EqualTo(6));
                var writes = new List<WriteValue>();
                var original = new Dictionary<NodeId, Variant>();
                foreach (KeyValuePair<QualifiedName, NodeId> field in fields)
                {
                    Variant current = await ValueAsync(session, field.Value);
                    original.Add(field.Value, current);
                    Variant proposed = field.Key.Name switch
                    {
                        "AssetNodeId" => Variant.From(stage.NodeId),
                        "VersionId" => Variant.From("replacement"),
                        "Digest" => Variant.From(ByteString.From(new byte[32].AsSpan())),
                        "DigestAlgorithm" => Variant.From(2),
                        "DependsOn" => Variant.From((ArrayOf<string>)["replacement.usda"]),
                        "DependencyTargets" => Variant.From((ArrayOf<NodeId>)[stage.NodeId]),
                        _ => throw new AssertionException($"Unexpected manifest field {field.Key}")
                    };
                    Assert.That(proposed, Is.Not.EqualTo(current), field.Key.ToString());
                    writes.Add(new WriteValue
                    {
                        NodeId = field.Value,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(proposed)
                    });
                }
                WriteResponse response = await session.WriteAsync(null, writes.ToArrayOf(), default);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results.Count, Is.EqualTo(writes.Count));
                for (int i = 0; i < writes.Count; i++)
                {
                    Assert.That(
                        response.Results[i],
                        Is.EqualTo(StatusCodes.BadNotWritable), writes[i].NodeId.ToString());
                    Assert.That(await ValueAsync(session, writes[i].NodeId), Is.EqualTo(original[writes[i].NodeId]));
                }
            }
            foreach (ServedAsset asset in definition.Assets.ToList())
            {
                foreach (bool logical in new[] { true, false })
                {
                    OpenUsdAssetState file = await host.FindAssetAsync(0, asset, logical);
                    byte[] before = await ReadFileAsync(session, file.NodeId);
                    Assert.That(before, Is.EqualTo(asset.Bytes.ToArray()));
                    var client = new FileTypeClient(session, file.NodeId, session.MessageContext.Telemetry);
                    ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await client.OpenAsync((byte)UaFileMode.Write, default));
                    Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                    uint handle = await client.OpenAsync((byte)UaFileMode.Read, default);
                    try
                    {
                        denied = await Assert.ThrowsAsync<ServiceResultException>(
                            async () => await client.WriteAsync(handle, ByteString.From(3, 9), default));
                        Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                        Assert.That(await client.GetPositionAsync(handle, default), Is.Zero);
                    }
                    finally
                    {
                        await client.CloseAsync(handle, default);
                    }
                    Assert.That(await ReadFileAsync(session, file.NodeId), Is.EqualTo(before));
                    Assert.That(await ValueAsync(session, file.OpenCount!.NodeId), Is.EqualTo(Variant.From((ushort)0)));
                }
            }
            Assert.That(await ReadMarkerAsync(session, stage), Is.EqualTo(marker));
        }

        private static async Task<byte[]> ReadFileAsync(ISession session, NodeId id)
        {
            var client = new FileTypeClient(session, id, session.MessageContext.Telemetry);
            uint handle = await client.OpenAsync((byte)UaFileMode.Read, default);
            try
            {
                ByteString bytes = await client.ReadAsync(handle, 4096, default);
                Assert.That((await client.ReadAsync(handle, 4096, default)).IsEmpty, Is.True);
                return bytes.ToArray()!;
            }
            finally
            {
                await client.CloseAsync(handle, default);
            }
        }

        internal sealed class Inventory(ISession session)
        {
            public QualifiedName Binding(string name)
            {
                return new(name, m_binding);
            }

            public QualifiedName Cloud(string name)
            {
                return new(name, m_cloud);
            }

            public NodeId Local(ReferenceDescription reference)
            {
                Assert.That(reference.NodeId.ServerIndex, Is.Zero);
                var id = ExpandedNodeId.ToNodeId(reference.NodeId, session.NamespaceUris);
                Assert.That(id.IsNull, Is.False);
                return id;
            }

            public async Task<List<ReferenceDescription>> BrowseAsync(NodeId node, NodeId type,
                BrowseDirection direction = BrowseDirection.Forward, bool includeSubtypes = false)
            {
                var references = new List<ReferenceDescription>();
                await foreach (ReferenceDescription r in session.EnumerateReferencesAsync(
                    node, type, direction, includeSubtypes))
                {
                    Assert.That(r.IsForward, Is.EqualTo(direction == BrowseDirection.Forward));
                    references.Add(r);
                }
                return references;
            }

            public async Task<NodeId[]> MembersAsync(NodeId node)
            {
                return (await BrowseAsync(node, Ua.ReferenceTypeIds.Organizes)).Select(Local).ToArray();
            }

            public async Task<NodeId> ComponentAsync(NodeId node, string name)
            {
                return Local((await BrowseAsync(node, Ua.ReferenceTypeIds.HasComponent))
                    .Single(r => r.BrowseName == Binding(name)));
            }

            public async Task<Dictionary<QualifiedName, NodeId>> FieldsAsync(NodeId node)
            {
                return (await BrowseAsync(node, Ua.ReferenceTypeIds.HasProperty))
                    .ToDictionary(r => r.BrowseName, Local);
            }

            public async Task<string> StringAsync(NodeId node, QualifiedName name)
            {
                Variant value = await ValueAsync(session, (await FieldsAsync(node))[name]);
                Assert.That(value.TryGetValue(out string text), Is.True);
                Assert.That(text, Is.Not.Empty);
                return text;
            }

            public Task RequireTypeAsync(NodeId node, uint expected)
            {
                return RequireTypeAsync(node, new NodeId(expected, m_binding));
            }

            public async Task RequireTypeAsync(NodeId node, NodeId expected)
            {
                ReferenceDescription type = (await BrowseAsync(node, Ua.ReferenceTypeIds.HasTypeDefinition)).Single();
                Assert.That(Local(type), Is.EqualTo(expected));
            }

            public async Task<NodeId> ResolveVersionAsync(ReferenceDescription resource, string version)
            {
                NodeId logical = Local(resource);
                Assert.That(resource.BrowseName.NamespaceIndex, Is.EqualTo(m_cloud));
                string xid = await StringAsync(logical, Cloud("Xid"));
                Assert.That(xid, Does.EndWith("/usdassets/" + resource.BrowseName.Name));
                Assert.That(await StringAsync(logical, Cloud("VersionId")), Is.EqualTo(version));
                Assert.That((await FieldsAsync(logical)).ContainsKey(Cloud("ResourceId")), Is.False);
                NodeId folder = Local((await BrowseAsync(logical, Ua.ReferenceTypeIds.HasComponent))
                    .Single(r => r.BrowseName == Cloud("Versions")));
                await RequireTypeAsync(folder, 113);
                ReferenceDescription selected = (await BrowseAsync(folder, Ua.ReferenceTypeIds.Organizes)).Single();
                Assert.That(selected.BrowseName, Is.EqualTo(Cloud(version)));
                NodeId exact = Local(selected);
                Assert.That(exact, Is.Not.EqualTo(logical));
                await RequireTypeAsync(exact, 88);
                Assert.That(await StringAsync(exact, Cloud("Xid")), Is.EqualTo(xid + "/versions/" + version));
                Assert.That(Local((await BrowseAsync(exact, Ua.ReferenceTypeIds.Organizes, BrowseDirection.Inverse))
                    .Single()), Is.EqualTo(folder));
                Assert.That(Local((await BrowseAsync(folder, Ua.ReferenceTypeIds.HasComponent, BrowseDirection.Inverse))
                    .Single()), Is.EqualTo(logical));
                Dictionary<QualifiedName, NodeId> fields = await FieldsAsync(exact);
                Assert.That(fields.ContainsKey(Cloud("ResourceId")), Is.False);
                Assert.That(fields.ContainsKey(Cloud("VersionId")), Is.False);
                Assert.That((await BrowseAsync(exact, Ua.ReferenceTypeIds.HasComponent))
                    .Any(r => r.BrowseName == Cloud("Versions")), Is.False);
                return exact;
            }

            private readonly ushort m_binding = checked((ushort)session.NamespaceUris.GetIndex(Namespaces.OpenUSD));

            private readonly ushort m_cloud = checked((ushort)session.NamespaceUris.GetIndex(
                XRegistryWellKnown.XRegistryNamespaceUri));
        }
    }
}
