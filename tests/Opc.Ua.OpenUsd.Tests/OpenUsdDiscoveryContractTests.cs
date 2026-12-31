// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Tests;
using Ua = Opc.Ua;

namespace Opc.Ua.OpenUsd.Tests
{
    /// <summary>
    /// Checks discovery as seen by a client that knows the Binding namespace but no instance NodeIds.
    /// </summary>
    [TestFixture]
    [Category("OpenUsd")]
    [Category("Integration")]
    public sealed class OpenUsdDiscoveryContractTests
    {
        /// <summary>
        /// Compares the results of independent Browse, Read and Translate calls for an empty and a populated host.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("CTT-OU-Namespace-01")]
        [Category("CTT-OU-Discovery-01")]
        [Category("CTT-OU-Discovery-02")]
        [Category("CTT-OU-Discovery-03")]
        [Category("CTT-OU-Discovery-04")]
        [Category("CTT-OU-Discovery-05")]
        public async Task DiscoveryResolvesOnlyTheQualifiedDirectoryAsync(bool populated)
        {
            await using var host = new StagedOpenUsdHost(
                populated ? [new HostedStage("cell.usda", [], HasAssets: false)] : [])
            {
                IncludePubSubTargets = populated
            };
            await host.StartAsync().ConfigureAwait(false);
            ISession session = host.Session;
            DataValue value = await session.ReadValueAsync(Ua.VariableIds.Server_NamespaceArray).ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<string> namespaces), Is.True);
            const string uri = "http://opcfoundation.org/UA/OpenUSD/";
            var uris = namespaces.ToList();
            Assert.That(uris.Count(entry => entry == uri), Is.EqualTo(1));
            ushort ns = checked((ushort)uris.IndexOf(uri));
            Assert.That(ns, Is.Not.Zero);

            var rootName = new QualifiedName("OpenUSD", ns);
            var directoryName = new QualifiedName("Representations", ns);
            List<ReferenceDescription> components = await BrowseAsync(
                Ua.ObjectIds.Server, Ua.ReferenceTypeIds.HasComponent).ConfigureAwait(false);
            NodeId root = await RequireTypedChildAsync(components, rootName, new NodeId(37, ns)).ConfigureAwait(false);
            List<ReferenceDescription> children = await BrowseAsync(root, Ua.ReferenceTypeIds.HasComponent)
                .ConfigureAwait(false);
            NodeId stages = await RequireTypedChildAsync(
                children, new QualifiedName("Stages", ns), Ua.ObjectTypeIds.FolderType).ConfigureAwait(false);
            NodeId directory = await RequireTypedChildAsync(
                children, directoryName, Ua.ObjectTypeIds.FolderType).ConfigureAwait(false);
            await RequireTypedChildAsync(children, new QualifiedName("Artifacts", ns), new NodeId(97, ns))
                .ConfigureAwait(false);
            var targets = new QualifiedName("PubSubTargets", ns);
            Assert.That(children.Any(child => child.BrowseName == targets), Is.EqualTo(populated));
            if (populated)
            {
                await RequireTypedChildAsync(children, targets, Ua.ObjectTypeIds.FolderType).ConfigureAwait(false);
            }

            int count = populated ? 1 : 0;
            Assert.That(await BrowseAsync(stages, Ua.ReferenceTypeIds.Organizes).ConfigureAwait(false),
                Has.Count.EqualTo(count));
            Assert.That(await BrowseAsync(directory, Ua.ReferenceTypeIds.Organizes).ConfigureAwait(false),
                Has.Count.EqualTo(count));

            TranslateBrowsePathsToNodeIdsResponse response = await session.TranslateBrowsePathsToNodeIdsAsync(
                null,
                [Path(rootName), Path(rootName, directoryName), Path(rootName, new QualifiedName("Representations"))],
                default)
                .ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(3));
            AssertLocalTarget(response.Results[0], root);
            AssertLocalTarget(response.Results[1], directory);
            Assert.That(response.Results[2].StatusCode, Is.EqualTo(StatusCodes.BadNoMatch));
            Assert.That(response.Results[2].Targets.IsEmpty, Is.True);

            async Task<List<ReferenceDescription>> BrowseAsync(NodeId parent, NodeId referenceType)
            {
                var matches = new List<ReferenceDescription>();
                await foreach (ReferenceDescription reference in session.EnumerateReferencesAsync(
                    parent, referenceType, includeSubtypes: false).ConfigureAwait(false))
                {
                    Assert.That(reference.IsForward, Is.True);
                    Assert.That(reference.ReferenceTypeId, Is.EqualTo(referenceType));
                    matches.Add(reference);
                }
                return matches;
            }

            async Task<NodeId> RequireTypedChildAsync(
                List<ReferenceDescription> references, QualifiedName name, NodeId typeId)
            {
                ReferenceDescription child = references.Single(reference => reference.BrowseName == name);
                Assert.That(child.NodeClass, Is.EqualTo(NodeClass.Object), name.ToString());
                Assert.That(child.NodeId.ServerIndex, Is.Zero);
                var id = ExpandedNodeId.ToNodeId(child.NodeId, session.NamespaceUris);
                Assert.That(id.IsNull, Is.False);
                List<ReferenceDescription> types = await BrowseAsync(id, Ua.ReferenceTypeIds.HasTypeDefinition)
                    .ConfigureAwait(false);
                Assert.That(types, Has.Count.EqualTo(1));
                Assert.That(types[0].NodeId.ServerIndex, Is.Zero);
                Assert.That(ExpandedNodeId.ToNodeId(types[0].NodeId, session.NamespaceUris), Is.EqualTo(typeId));
                Assert.That(child.TypeDefinition, Is.EqualTo(types[0].NodeId));
                return id;
            }

            void AssertLocalTarget(BrowsePathResult result, NodeId expected)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.Targets.Count, Is.EqualTo(1));
                BrowsePathTarget target = result.Targets[0];
                Assert.That(target.RemainingPathIndex, Is.EqualTo(uint.MaxValue));
                Assert.That(target.TargetId.ServerIndex, Is.Zero);
                Assert.That(ExpandedNodeId.ToNodeId(target.TargetId, session.NamespaceUris), Is.EqualTo(expected));
            }
        }

        /// <summary>
        /// Compares both enumeration representations returned by the Server to the checked-in NodeSet.
        /// </summary>
        [Test]
        [Category("CTT-OU-Namespace-05")]
        public async Task EnumerationDefinitionsAndStringsAgreeWithTheBindingAsync()
        {
            await using var host = new StagedOpenUsdHost([]);
            await host.StartAsync().ConfigureAwait(false);
            await CompanionEnumContract.VerifyAsync(host.Session, ReadBinding(), 9, default).ConfigureAwait(false);
        }

        /// <summary>
        /// Compares the hosted type surface with the declared inheritance and direct members of every Binding type.
        /// </summary>
        [Test]
        [Category("CTT-OU-Namespace-04")]
        public async Task HostedTypeDefinitionsMatchTheBindingAsync()
        {
            await using var host = new StagedOpenUsdHost([]);
            await host.StartAsync().ConfigureAwait(false);
            ISession session = host.Session;
            XElement model = ReadBinding();
            ILookup<string?, XElement> members = model.Elements().ToLookup(n => (string?)n.Attribute("ParentNodeId"));
            var aliases = model.Element(s_nodes + "Aliases")!.Elements()
                .ToDictionary(n => n.Attribute("Alias")!.Value, n => n.Value, StringComparer.Ordinal);
            XElement[] types = model.Elements().Where(n => n.Name == s_nodes + "UAObjectType" ||
                n.Name == s_nodes + "UAVariableType").ToArray();
            Assert.That(types, Is.Not.Empty);
            foreach (XElement type in types)
            {
                string sourceId = type.Attribute("NodeId")!.Value;
                NodeId id = ResolveId(session, sourceId);
                string supertype = type.Element(s_nodes + "References")!.Elements().Single(
                    r => (string?)r.Attribute("ReferenceType") == "HasSubtype" &&
                        (bool?)r.Attribute("IsForward") == false).Value;
                NodeId parent = ResolveId(session, supertype);
                var subtypes = new List<ReferenceDescription>();
                await foreach (ReferenceDescription subtype in session.EnumerateReferencesAsync(
                    parent, Ua.ReferenceTypeIds.HasSubtype, includeSubtypes: false).ConfigureAwait(false))
                {
                    if (ExpandedNodeId.ToNodeId(subtype.NodeId, session.NamespaceUris) == id)
                    {
                        subtypes.Add(subtype);
                    }
                }
                Assert.That(subtypes, Has.Count.EqualTo(1), sourceId);
                Assert.That(subtypes[0].BrowseName, Is.EqualTo(ResolveName(session, type)), sourceId);
                ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = id, AttributeId = Attributes.IsAbstract }], default)
                    .ConfigureAwait(false);
                Assert.That(read.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(read.Results[0].WrappedValue,
                    Is.EqualTo(Variant.From((bool?)type.Attribute("IsAbstract") ?? false)), sourceId);
                var children = new List<ReferenceDescription>();
                await foreach (ReferenceDescription child in session.EnumerateReferencesAsync(
                    id, Ua.ReferenceTypeIds.HierarchicalReferences).ConfigureAwait(false))
                {
                    children.Add(child);
                }
                foreach (XElement member in members[sourceId])
                {
                    NodeId childId = ResolveId(session, member.Attribute("NodeId")!.Value);
                    QualifiedName name = ResolveName(session, member);
                    ReferenceDescription target = children.Single(r =>
                        ExpandedNodeId.ToNodeId(r.NodeId, session.NamespaceUris) == childId);
                    Assert.That(target.BrowseName, Is.EqualTo(name), sourceId);
                    Assert.That("UA" + target.NodeClass, Is.EqualTo(member.Name.LocalName), name.ToString());
                    var rules = new List<NodeId>();
                    await foreach (ReferenceDescription rule in session.EnumerateReferencesAsync(
                        childId, Ua.ReferenceTypeIds.HasModellingRule, includeSubtypes: false).ConfigureAwait(false))
                    {
                        rules.Add(ExpandedNodeId.ToNodeId(rule.NodeId, session.NamespaceUris));
                    }
                    IEnumerable<NodeId> expectedRules = member.Element(s_nodes + "References")!.Elements()
                        .Where(r => (string?)r.Attribute("ReferenceType") == "HasModellingRule")
                        .Select(r => ResolveId(session, r.Value));
                    Assert.That(rules, Is.EquivalentTo(expectedRules), name.ToString());
                    if (member.Attribute("DataType")?.Value is string dataType)
                    {
                        ReadResponse shape = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                            [
                                new ReadValueId { NodeId = childId, AttributeId = Attributes.DataType },
                                new ReadValueId { NodeId = childId, AttributeId = Attributes.ValueRank }
                            ], default).ConfigureAwait(false);
                        NodeId expected = ResolveId(session, aliases.TryGetValue(dataType, out string? alias)
                            ? alias : dataType);
                        Assert.That(shape.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                        Assert.That(shape.Results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                        Assert.That(shape.Results[0].WrappedValue, Is.EqualTo(Variant.From(expected)), name.ToString());
                        Assert.That(shape.Results[1].WrappedValue,
                            Is.EqualTo(Variant.From((int?)member.Attribute("ValueRank") ?? -1)), name.ToString());
                    }
                }
            }
        }

        private static XElement ReadBinding()
        {
            return XElement.Load(System.IO.Path.Combine(
                TestContext.CurrentContext.TestDirectory, "Models", "Opc.Ua.OpenUsd.NodeSet2.xml"));
        }

        private static NodeId ResolveId(ISession session, string value)
        {
            var id = NodeId.Parse(value);
            return id.WithNamespaceIndex(ResolveIndex(session, id.NamespaceIndex));
        }

        private static QualifiedName ResolveName(ISession session, XElement node)
        {
            var name = QualifiedName.Parse(node.Attribute("BrowseName")!.Value);
            return new QualifiedName(name.Name, ResolveIndex(session, name.NamespaceIndex));
        }

        private static ushort ResolveIndex(ISession session, ushort index)
        {
            return index switch
            {
                0 => 0,
                1 => checked((ushort)session.NamespaceUris.GetIndex("http://opcfoundation.org/UA/xRegistry/")),
                2 => checked((ushort)session.NamespaceUris.GetIndex("http://opcfoundation.org/UA/OpenUSD/")),
                _ => throw new InvalidDataException($"Unexpected namespace index {index} in the Binding.")
            };
        }

        private static BrowsePath Path(params QualifiedName[] names)
        {
            return new BrowsePath
            {
                StartingNode = Ua.ObjectIds.Server,
                RelativePath = new RelativePath
                {
                    Elements = names.Select(name => new RelativePathElement
                    {
                        ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent,
                        IncludeSubtypes = false,
                        TargetName = name
                    }).ToArrayOf()
                }
            };
        }

        private static readonly XNamespace s_nodes = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";
    }
}
