// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// Discovers the configured deployment and model without relying on their instance identifiers.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Base-02")]
        [Category("CTT-AI-Base-03")]
        [Category("CTT-AiModelManagement-DataTypes-04")]
        [Category("CTT-AiModelManagement-ReferenceTypes-02")]
        public Task ConfiguredDeploymentReferencesTheAdvertisedModelAsync()
        {
            return WithReadOnlyAiSessionAsync(VerifyDeploymentDiscoveryAsync);
        }

        private static async Task VerifyDeploymentDiscoveryAsync(ISession session, CancellationToken ct)
        {
            NodeId root = await BrowseAiRootAsync(session, ct).ConfigureAwait(false);
            ushort ns = checked((ushort)session.NamespaceUris.GetIndex(Namespaces.AI));
            await AssertTypeAsync(root, new NodeId(55, ns)).ConfigureAwait(false);
            ArrayOf<ReferenceDescription> folders = await BrowseDiscoveryReferencesAsync(
                session, root, Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
            NodeId model = await FindInstanceAsync("Models", 61).ConfigureAwait(false);
            NodeId deployment = await FindInstanceAsync("Deployments", 85).ConfigureAwait(false);

            Dictionary<string, NodeId> modelFields = await PropertiesAsync(model).ConfigureAwait(false);
            Assert.That(await ReadAsync(modelFields["ModelId"]).ConfigureAwait(false),
                Is.EqualTo(Variant.From("test/configured:1")));
            Variant name = await ReadAsync(modelFields["Name"]).ConfigureAwait(false);
            Assert.That(name.TryGetValue(out LocalizedText display), Is.True);
            Assert.That(display.Text, Is.EqualTo("configured"));
            Assert.That(await ReadAsync(modelFields["Version"]).ConfigureAwait(false),
                Is.EqualTo(Variant.From("1")));
            Assert.That(await ReadAsync(modelFields["Publisher"], Attributes.DataType).ConfigureAwait(false),
                Is.EqualTo(Variant.From(Ua.DataTypeIds.String)));
            Assert.That(await ReadAsync(modelFields["Publisher"]).ConfigureAwait(false),
                Is.EqualTo(Variant.From("test")));
            Assert.That(await ReadAsync(modelFields["Digest"]).ConfigureAwait(false),
                Is.EqualTo(Variant.From(ByteString.Empty)));
            Assert.That(await ReadAsync(modelFields["DigestAlgorithm"]).ConfigureAwait(false),
                Is.EqualTo(Variant.From(string.Empty)));
            Assert.That(await ReadAsync(modelFields["DigestProvenance"]).ConfigureAwait(false),
                Is.EqualTo(Variant.From(0)));

            Dictionary<string, NodeId> fields = await PropertiesAsync(deployment).ConfigureAwait(false);
            Assert.That(await ReadAsync(fields["DeploymentId"]).ConfigureAwait(false),
                Is.EqualTo(Variant.From("primary")));
            Assert.That(fields.ContainsKey("AcceleratorName"), Is.False, "No accelerator was configured.");
            foreach ((string property, uint typeId, string expected) in s_deploymentEnums)
            {
                NodeId id = fields[property];
                NodeId type = new NodeId(typeId, ns);
                Assert.That(await ReadAsync(id, Attributes.DataType).ConfigureAwait(false),
                    Is.EqualTo(Variant.From(type)), property);
                Variant number = await ReadAsync(id).ConfigureAwait(false);
                Assert.That(number.TryGetValue(out int ordinal), Is.True, property);
                ArrayOf<ReferenceDescription> properties = await BrowseDiscoveryReferencesAsync(
                    session, type, Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                ReferenceDescription strings = RequireDiscoveryChild(
                    properties, new QualifiedName("EnumStrings"), NodeClass.Variable);
                Variant names = await ReadAsync(LocalDiscoveryTarget(strings.NodeId, session)).ConfigureAwait(false);
                Assert.That(names.TryGetValue(out ArrayOf<LocalizedText> labels), Is.True);
                Assert.That(ordinal, Is.InRange(0, labels.Count - 1), property);
                Assert.That(labels[ordinal].Text, Is.EqualTo(expected), property);
            }

            var usesModel = new NodeId(49, ns);
            ArrayOf<ReferenceDescription> targets = await BrowseDiscoveryReferencesAsync(
                session, deployment, usesModel, ct).ConfigureAwait(false);
            Assert.That(targets.Count, Is.EqualTo(1));
            Assert.That(LocalDiscoveryTarget(targets[0].NodeId, session), Is.EqualTo(model));
            await AssertTypeAsync(model, new NodeId(61, ns)).ConfigureAwait(false);
            var inverse = new List<ReferenceDescription>();
            await foreach (ReferenceDescription reference in session.EnumerateReferencesAsync(
                model, usesModel, BrowseDirection.Inverse, includeSubtypes: false, ct: ct).ConfigureAwait(false))
            {
                inverse.Add(reference);
            }
            Assert.That(inverse, Has.Count.EqualTo(1));
            Assert.That(inverse[0].IsForward, Is.False);
            Assert.That(inverse[0].ReferenceTypeId, Is.EqualTo(usesModel));
            Assert.That(LocalDiscoveryTarget(inverse[0].NodeId, session), Is.EqualTo(deployment));
            Variant inverseName = await ReadAsync(inverse[0].ReferenceTypeId, Attributes.InverseName)
                .ConfigureAwait(false);
            Assert.That(inverseName.TryGetValue(out LocalizedText text), Is.True);
            Assert.That(text.Text, Is.EqualTo("IsUsedByDeployment"));
            ArrayOf<ReferenceDescription> datasets = await BrowseDiscoveryReferencesAsync(
                session, model, new NodeId(50, ns), ct).ConfigureAwait(false);
            Assert.That(datasets.IsEmpty, Is.True, "The fixture does not provide training provenance.");

            async Task<NodeId> FindInstanceAsync(string folderName, uint type)
            {
                ReferenceDescription folder = RequireDiscoveryChild(
                    folders, new QualifiedName(folderName, ns), NodeClass.Object);
                NodeId folderId = LocalDiscoveryTarget(folder.NodeId, session);
                await AssertTypeAsync(folderId, Ua.ObjectTypeIds.FolderType).ConfigureAwait(false);
                var children = new List<NodeId>();
                await foreach (ReferenceDescription child in session.EnumerateReferencesAsync(
                    folderId, Ua.ReferenceTypeIds.HierarchicalReferences, nodeClassMask: (uint)NodeClass.Object, ct: ct)
                    .ConfigureAwait(false))
                {
                    children.Add(LocalDiscoveryTarget(child.NodeId, session));
                }
                Assert.That(children, Has.Count.EqualTo(1), folderName);
                await AssertTypeAsync(children[0], new NodeId(type, ns)).ConfigureAwait(false);
                return children[0];
            }

            async Task AssertTypeAsync(NodeId instance, NodeId expected)
            {
                ArrayOf<ReferenceDescription> types = await BrowseDiscoveryReferencesAsync(
                    session, instance, Ua.ReferenceTypeIds.HasTypeDefinition, ct).ConfigureAwait(false);
                Assert.That(types.Count, Is.EqualTo(1));
                Assert.That(LocalDiscoveryTarget(types[0].NodeId, session), Is.EqualTo(expected));
            }

            async Task<Dictionary<string, NodeId>> PropertiesAsync(NodeId id)
            {
                ArrayOf<ReferenceDescription> properties = await BrowseDiscoveryReferencesAsync(
                    session, id, Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                return properties.ToList().Where(property => property.BrowseName.NamespaceIndex == ns)
                    .ToDictionary(property => property.BrowseName.Name!,
                        property => LocalDiscoveryTarget(property.NodeId, session), StringComparer.Ordinal);
            }

            async Task<Variant> ReadAsync(NodeId id, uint attribute = Attributes.Value)
            {
                ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [new ReadValueId { NodeId = id, AttributeId = attribute }], ct).ConfigureAwait(false);
                Assert.That(response.Results.Count, Is.EqualTo(1));
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good), id.ToString());
                return response.Results[0].WrappedValue;
            }
        }

        private static readonly (string Property, uint TypeId, string Expected)[] s_deploymentEnums =
        [
            ("State", 5, "Ready"),
            ("InferenceLocation", 1, "OnServer"),
            ("VersionBinding", 19, "Pinned"),
            ("FallbackPolicy", 17, "Fail")
        ];
    }
}
