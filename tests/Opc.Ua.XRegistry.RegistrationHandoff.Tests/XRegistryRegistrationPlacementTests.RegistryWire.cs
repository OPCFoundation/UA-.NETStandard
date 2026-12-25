// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.FileSystem;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.RegistrationHandoff.Tests
{
    public sealed partial class XRegistryRegistrationPlacementTests
    {
        [TestCase(true)]
        [TestCase(false)]
        [NonParallelizable]
        public async Task HostedGroupLookupStaysWithinTheSelectedCollectionAsync(bool bothPopulated)
        {
            using var journal = new MountedPayloadJournal(admitInitialGroup: !bothPopulated);
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            await using var domain = new FixturePayloadDomain();
            await using var factory = new HostedAssetMountFactory(store, domain,
                groupDomain: bothPopulated ? null : new FixtureGroupDomain());
            await WithHostedAssetWireAsync(factory, async (session, _, ct) =>
            {
                ushort model = (ushort)session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
                ushort binding = (ushort)session.NamespaceUris.GetIndex(OpenUsd.Namespaces.OpenUSD);
                var sharedName = new QualifiedName(kSharedGroup, model);
                ArrayOf<ReferenceDescription> folders = await BrowseAssetWireAsync(
                    session, factory.Registry.NodeId, ReferenceTypeIds.Organizes, ct).ConfigureAwait(false);
                Assert.That(folders.Count, Is.EqualTo(2));
                NodeId plugins = Collection(kPluginGroups);
                NodeId assets = Collection(kAssetGroups);
                Assert.That(assets, Is.Not.EqualTo(plugins));
                NodeId plugin = await AssertGroupAsync(plugins, kPluginGroups).ConfigureAwait(false);
                NodeId asset = NodeId.Null;
                if (bothPopulated)
                {
                    asset = await AssertGroupAsync(assets, kAssetGroups).ConfigureAwait(false);
                    Assert.That(asset, Is.Not.EqualTo(plugin));
                }
                else
                {
                    Assert.That(await BrowseAssetWireAsync(session, assets, ReferenceTypeIds.Organizes, ct)
                        .ConfigureAwait(false), Is.Empty);
                }

                TranslateBrowsePathsToNodeIdsResponse translated = await session.TranslateBrowsePathsToNodeIdsAsync(
                    null, [From(plugins), From(assets)], ct).ConfigureAwait(false);
                Assert.That(translated.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(translated.Results.Count, Is.EqualTo(2));
                AssertResolved(translated.Results[0], plugin);
                if (bothPopulated)
                {
                    AssertResolved(translated.Results[1], asset);
                }
                else
                {
                    Assert.That(translated.Results[1].StatusCode, Is.EqualTo(StatusCodes.BadNoMatch));
                    Assert.That(translated.Results[1].Targets, Is.Empty);
                }

                NodeId Collection(string name) => ExpandedNodeId.ToNodeId(folders.ToList()
                    .Single(item => item.BrowseName == new QualifiedName(name, binding)).NodeId, session.NamespaceUris);

                async Task<NodeId> AssertGroupAsync(NodeId parent, string collection)
                {
                    ArrayOf<ReferenceDescription> groups = await BrowseAssetWireAsync(
                        session, parent, ReferenceTypeIds.Organizes, ct).ConfigureAwait(false);
                    Assert.That(groups.Count, Is.EqualTo(1));
                    Assert.That(groups[0].BrowseName, Is.EqualTo(sharedName));
                    NodeId group = ExpandedNodeId.ToNodeId(groups[0].NodeId, session.NamespaceUris);
                    ArrayOf<ReferenceDescription> properties = await BrowseAssetWireAsync(
                        session, group, ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                    ReferenceDescription xid = properties.ToList()
                        .Single(item => item.BrowseName == new QualifiedName("Xid", model));
                    ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                        [
                            new ReadValueId { NodeId = group, AttributeId = Attributes.NodeId },
                            new ReadValueId { NodeId = group, AttributeId = Attributes.BrowseName },
                            new ReadValueId
                            {
                                NodeId = ExpandedNodeId.ToNodeId(xid.NodeId, session.NamespaceUris),
                                AttributeId = Attributes.Value
                            }
                        ], ct).ConfigureAwait(false);
                    Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                    Assert.That(response.Results.Count, Is.EqualTo(3));
                    foreach (DataValue value in response.Results)
                    {
                        Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                    }
                    Assert.That(response.Results[0].WrappedValue.TryGetValue(out NodeId id), Is.True);
                    Assert.That(id, Is.EqualTo(group));
                    Assert.That(response.Results[1].WrappedValue.TryGetValue(out QualifiedName name), Is.True);
                    Assert.That(name, Is.EqualTo(sharedName));
                    Assert.That(response.Results[2].WrappedValue.TryGetValue(out string path), Is.True);
                    Assert.That(path, Is.EqualTo($"/{collection}/{kSharedGroup}"));
                    return group;
                }

                BrowsePath From(NodeId parent) => new()
                {
                    StartingNode = parent,
                    RelativePath = new RelativePath
                    {
                        Elements = [new RelativePathElement
                        {
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            IncludeSubtypes = false,
                            TargetName = sharedName
                        }]
                    }
                };

                void AssertResolved(BrowsePathResult result, NodeId expected)
                {
                    Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(result.Targets.Count, Is.EqualTo(1));
                    Assert.That(result.Targets[0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
                    Assert.That(ExpandedNodeId.ToNodeId(result.Targets[0].TargetId, session.NamespaceUris),
                        Is.EqualTo(expected));
                }
            }).ConfigureAwait(false);
        }

        [TestCase("Capabilities")]
        [TestCase("Model")]
        [NonParallelizable]
        public async Task HostedRegistryFilesExposeCompleteReadOnlyDocumentsAsync(string name)
        {
            using var journal = new MountedPayloadJournal();
            using FileXRegistryStateStore store = await journal.InitializeAsync().ConfigureAwait(false);
            await using var domain = new FixturePayloadDomain();
            await using var factory = new HostedAssetMountFactory(store, domain);
            await WithHostedAssetWireAsync(factory, async (session, telemetry, ct) =>
            {
                ushort model = (ushort)session.NamespaceUris.GetIndex(XRegistryWellKnown.XRegistryNamespaceUri);
                ArrayOf<ReferenceDescription> components = await BrowseAssetWireAsync(
                    session, factory.Registry.NodeId, ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                ReferenceDescription document = components.ToList()
                    .Single(item => item.BrowseName == new QualifiedName(name, model));
                Assert.That(ExpandedNodeId.ToNodeId(document.TypeDefinition, session.NamespaceUris),
                    Is.EqualTo(Ua.ObjectTypeIds.FileType));
                NodeId id = ExpandedNodeId.ToNodeId(document.NodeId, session.NamespaceUris);
                ArrayOf<ReferenceDescription> properties = await BrowseAssetWireAsync(
                    session, id, ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                ArrayOf<ReferenceDescription> methods = await BrowseAssetWireAsync(
                    session, id, ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                foreach (string method in s_fileMethods)
                {
                    ReferenceDescription operation = methods.ToList()
                        .Single(item => item.BrowseName == new QualifiedName(method));
                    Assert.That(operation.NodeClass, Is.EqualTo(NodeClass.Method));
                    ArrayOf<ReferenceDescription> arguments = await BrowseAssetWireAsync(session,
                        ExpandedNodeId.ToNodeId(operation.NodeId, session.NamespaceUris), ReferenceTypeIds.HasProperty,
                        ct).ConfigureAwait(false);
                    var names = arguments.ConvertAll(item => item.BrowseName).ToList();
                    Assert.That(names, Does.Contain(new QualifiedName("InputArguments")), method);
                    if (method is "Open" or "Read" or "GetPosition")
                    {
                        Assert.That(names, Does.Contain(new QualifiedName("OutputArguments")), method);
                    }
                }
                Assert.That((await PropertyAsync("Writable").ConfigureAwait(false)).TryGetValue(out bool writable),
                    Is.True);
                Assert.That(writable, Is.False);
                Assert.That((await PropertyAsync("UserWritable").ConfigureAwait(false)).TryGetValue(out bool allowed),
                    Is.True);
                Assert.That(allowed, Is.False);
                Assert.That((await PropertyAsync("Size").ConfigureAwait(false)).TryGetValue(out ulong size), Is.True);
                Assert.That(size, Is.GreaterThan(7ul));
                var file = new FileTypeClient(session, id, telemetry);
                byte[] before = await DownloadAsync().ConfigureAwait(false);
                using JsonDocument parsed = JsonDocument.Parse(before);
                JsonElement root = parsed.RootElement;
                Assert.That(root.ValueKind, Is.EqualTo(JsonValueKind.Object));
                if (name == "Model")
                {
                    Assert.That(root.GetProperty("groups").EnumerateObject().Select(member => member.Name),
                        Is.EquivalentTo([kAssetGroups, kPluginGroups]));
                }
                else
                {
                    Assert.That(root.GetProperty("specversions").EnumerateArray().Select(item => item.GetString()),
                        Is.EqualTo(["1.0.0"]));
                    Assert.That(root.GetProperty("mutable").GetArrayLength(), Is.Zero);
                    Assert.That(root.TryGetProperty("available", out _), Is.False);
                }
                ServiceResultException? denied = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await file.OpenAsync((byte)UaFileMode.Write, ct).ConfigureAwait(false))
                    .ConfigureAwait(false);
                Assert.That(denied!.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(await DownloadAsync().ConfigureAwait(false), Is.EqualTo(before));

                Task<Variant> PropertyAsync(string field)
                {
                    ReferenceDescription property = properties.ToList()
                        .Single(item => item.BrowseName == new QualifiedName(field));
                    Assert.That(property.NodeClass, Is.EqualTo(NodeClass.Variable));
                    return ReadAssetValueAsync(session, ExpandedNodeId.ToNodeId(property.NodeId, session.NamespaceUris),
                        ct);
                }

                async Task<byte[]> DownloadAsync()
                {
                    using var buffer = new MemoryStream();
                    long count = await file.DownloadToStreamAsync(buffer, 4096, 7, ct).ConfigureAwait(false);
                    Assert.That(count, Is.EqualTo((long)size));
                    Assert.That(buffer.Length, Is.EqualTo(count));
                    Variant open = await PropertyAsync("OpenCount").ConfigureAwait(false);
                    Assert.That(open.TryGetValue(out ushort handles), Is.True);
                    Assert.That(handles, Is.Zero);
                    return buffer.ToArray();
                }
            }).ConfigureAwait(false);
        }

        private static readonly string[] s_fileMethods =
            ["Open", "Close", "Read", "Write", "GetPosition", "SetPosition"];
    }
}
