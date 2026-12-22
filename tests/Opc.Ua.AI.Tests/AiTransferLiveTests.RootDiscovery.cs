// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Discovers the native AI root through the shared signed fixture.
    /// </summary>
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// CTT-AiModelManagement-04: discovers the native AI root and reads its implemented version.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task ServerExposesAiRootAndImplementedSpecificationVersionAsync()
        {
            return WithReadOnlyAiSessionAsync(VerifyAiRootAsync);
        }

        private static async Task VerifyAiRootAsync(ISession session, CancellationToken ct)
        {
            const string test = "CTT-AiModelManagement-04";
            const string aiUri = "http://opcfoundation.org/UA/AI/";
            ReadResponse identity = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [
                    new ReadValueId { NodeId = Ua.VariableIds.Server_NamespaceArray, AttributeId = Attributes.Value },
                    new ReadValueId { NodeId = Ua.ObjectIds.Server, AttributeId = Attributes.NodeClass }
                ], ct).ConfigureAwait(false);
            Assert.That(identity.Results.Count, Is.EqualTo(2));
            Assert.That(identity.Results.ToList().All(value => value.StatusCode == StatusCodes.Good), Is.True);
            Assert.That(identity.Results[1].WrappedValue, Is.EqualTo(Variant.From((int)NodeClass.Object)));
            Assert.That(identity.Results[0].WrappedValue.TryGetValue(out ArrayOf<string> namespaces), Is.True);
            var namespaceList = namespaces.ToList();
            int aiIndex = namespaceList.IndexOf(aiUri);
            Assert.That(aiIndex, Is.InRange(1, ushort.MaxValue));
            Assert.That(namespaceList.Count(uri => uri == aiUri), Is.EqualTo(1));
            ushort aiNamespace = (ushort)aiIndex;
            var rootName = new QualifiedName("AiModelManagement", aiNamespace);
            ArrayOf<ReferenceDescription> serverComponents = await BrowseDiscoveryReferencesAsync(
                session, Ua.ObjectIds.Server, Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
            ReferenceDescription root = RequireDiscoveryChild(serverComponents, rootName, NodeClass.Object);
            NodeId rootId = LocalDiscoveryTarget(root.NodeId, session);
            TestContext.Out.WriteLine($"{test}/1 endpoint={session.ConfiguredEndpoint.EndpointUrl}; " +
                $"security={session.ConfiguredEndpoint.Description.SecurityMode}; " +
                $"user={session.Identity.DisplayName}; " +
                $"NamespaceArray[{aiNamespace}]={aiUri}; Server={Ua.ObjectIds.Server}; " +
                $"edge={root.ReferenceTypeId}; qualified={root.BrowseName}; root={rootId}");

            ArrayOf<ReferenceDescription> definitions = await BrowseDiscoveryReferencesAsync(
                session, rootId, Ua.ReferenceTypeIds.HasTypeDefinition, ct).ConfigureAwait(false);
            Assert.That(definitions.Count, Is.EqualTo(1));
            ReferenceDescription definition = RequireDiscoveryChild(
                definitions, new QualifiedName("AiRootType", aiNamespace), NodeClass.ObjectType);
            NodeId typeId = LocalDiscoveryTarget(definition.NodeId, session);
            Assert.That(typeId, Is.EqualTo(new NodeId(ObjectTypes.AiRootType, aiNamespace)));
            Assert.That(LocalDiscoveryTarget(root.TypeDefinition, session), Is.EqualTo(typeId));
            TestContext.Out.WriteLine($"{test}/2 root={rootId}; edge={definition.ReferenceTypeId}; " +
                $"type={definition.BrowseName}; typeId={typeId}");

            ArrayOf<ReferenceDescription> components = await BrowseDiscoveryReferencesAsync(
                session, rootId, Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
            ArrayOf<ReferenceDescription> properties = await BrowseDiscoveryReferencesAsync(
                session, rootId, Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
            ReferenceDescription[] children =
            [
                RequireDiscoveryChild(components, new QualifiedName("Models", aiNamespace), NodeClass.Object),
                RequireDiscoveryChild(components, new QualifiedName("Deployments", aiNamespace), NodeClass.Object),
                RequireDiscoveryChild(properties, new QualifiedName("SpecificationVersion", aiNamespace),
                    NodeClass.Variable)
            ];
            ArrayOf<BrowsePath> paths = children.Select(child => new BrowsePath
            {
                StartingNode = Ua.ObjectIds.Server,
                RelativePath = new RelativePath
                {
                    Elements =
                    [
                        new RelativePathElement
                        {
                            ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent,
                            IsInverse = false,
                            IncludeSubtypes = false,
                            TargetName = rootName
                        },
                        new RelativePathElement
                        {
                            ReferenceTypeId = child.ReferenceTypeId,
                            IsInverse = false,
                            IncludeSubtypes = false,
                            TargetName = child.BrowseName
                        }
                    ]
                }
            }).ToArrayOf();
            TranslateBrowsePathsToNodeIdsResponse translated = await session
                .TranslateBrowsePathsToNodeIdsAsync(null, paths, ct).ConfigureAwait(false);
            Assert.That(translated.Results.Count, Is.EqualTo(paths.Count));
            var targets = new NodeId[children.Length];
            for (int i = 0; i < children.Length; i++)
            {
                ReferenceDescription child = children[i];
                BrowsePathResult result = translated.Results[i];
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), child.BrowseName.ToString());
                Assert.That(result.Targets.Count, Is.EqualTo(1), child.BrowseName.ToString());
                Assert.That(result.Targets[0].RemainingPathIndex, Is.EqualTo(uint.MaxValue));
                targets[i] = LocalDiscoveryTarget(result.Targets[0].TargetId, session);
                Assert.That(targets[i], Is.EqualTo(LocalDiscoveryTarget(child.NodeId, session)));
                TestContext.Out.WriteLine($"{test}/3 Server/{rootName}/{child.BrowseName}; " +
                    $"edges={root.ReferenceTypeId},{child.ReferenceTypeId}; status={result.StatusCode}; " +
                    $"remaining={result.Targets[0].RemainingPathIndex}; target={targets[i]}");
            }

            NodeId versionId = targets[2];
            ReadResponse version = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [
                    new ReadValueId { NodeId = versionId, AttributeId = Attributes.DataType },
                    new ReadValueId { NodeId = versionId, AttributeId = Attributes.ValueRank },
                    new ReadValueId { NodeId = versionId, AttributeId = Attributes.Value }
                ], ct).ConfigureAwait(false);
            Assert.That(version.Results.Count, Is.EqualTo(3));
            Assert.That(version.Results.ToList().All(value => value.StatusCode == StatusCodes.Good), Is.True);
            Assert.That(version.Results[0].WrappedValue.TryGetValue(out NodeId dataType), Is.True);
            Assert.That(dataType, Is.EqualTo(Ua.DataTypeIds.String));
            Assert.That(version.Results[1].WrappedValue.TryGetValue(out int rank), Is.True);
            Assert.That(rank, Is.EqualTo(ValueRanks.Scalar));
            Assert.That(version.Results[2].WrappedValue.TryGetValue(out string release), Is.True);
            // These are independently pinned release literals, not the generated or server version constant.
            string expected = TestContext.Parameters["PhysicalAiC1ExactModel"] == "true" ? "0.7.0" : "0.4.1";
            Assert.That(release, Is.Not.Empty);
            Assert.That(release, Is.EqualTo(expected));
            TestContext.Out.WriteLine($"{test}/4 target={versionId}; DataType={dataType}; " +
                $"ValueRank={rank}; SpecificationVersion={release}; expected={expected}; providerOperations=0");
        }

        private static async Task<ArrayOf<ReferenceDescription>> BrowseDiscoveryReferencesAsync(
            ISession session, NodeId node, NodeId referenceType, CancellationToken ct)
        {
            BrowseResponse response = await session.BrowseAsync(null, null, 0,
                [
                    new BrowseDescription
                    {
                        NodeId = node,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = referenceType,
                        IncludeSubtypes = false,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ], ct).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            BrowseResult result = response.Results[0];
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(result.ContinuationPoint.IsNull || result.ContinuationPoint.IsEmpty, Is.True,
                "The full native result is needed to check uniqueness.");
            Assert.That(result.References.ToList().All(reference =>
                reference.ReferenceTypeId == referenceType && reference.IsForward), Is.True);
            return result.References;
        }

        private static ReferenceDescription RequireDiscoveryChild(
            ArrayOf<ReferenceDescription> references, QualifiedName name, NodeClass nodeClass)
        {
            ReferenceDescription[] matches = [.. references.ToList().Where(reference => reference.BrowseName == name)];
            Assert.That(matches, Has.Length.EqualTo(1), name.ToString());
            Assert.That(matches[0].NodeClass, Is.EqualTo(nodeClass), name.ToString());
            return matches[0];
        }

        /// <summary>
        /// Converts a browsed target to a local node identifier, rejecting remote or unresolved targets.
        /// </summary>
        private static NodeId LocalDiscoveryTarget(ExpandedNodeId target, ISession session)
        {
            Assert.That(target.ServerIndex, Is.Zero);
            NodeId local = ExpandedNodeId.ToNodeId(target, session.NamespaceUris);
            Assert.That(local.IsNull, Is.False);
            return local;
        }
    }
}
