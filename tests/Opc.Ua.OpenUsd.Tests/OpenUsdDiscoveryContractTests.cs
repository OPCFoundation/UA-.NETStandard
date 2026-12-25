// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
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
            List<string> uris = namespaces.ToList();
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
                NodeId id = ExpandedNodeId.ToNodeId(child.NodeId, session.NamespaceUris);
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
    }
}
