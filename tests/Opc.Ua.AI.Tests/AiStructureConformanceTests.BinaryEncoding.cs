// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using NUnit.Framework;
using Opc.Ua.Client;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiStructureConformanceTests
    {
        /// <summary>
        /// Compares the native HasEncoding graph of the eight qualified structures with frozen XML.
        /// </summary>
        internal static async Task<(NodeId Type, NodeId Encoding)> AssertStagedBinaryEncodingsAsync(
            ISession session,
            string frozenNodeSetPath,
            CancellationToken ct)
        {
            (XElement root, NamespaceTable namespaces, Func<string, ModelId> resolve) =
                ReadFrozenNodeSet(frozenNodeSetPath);
            DataValue profileValue = await ReadAttributeAsync(session,
                Ua.VariableIds.Server_ServerCapabilities_ServerProfileArray, Attributes.Value, ct)
                .ConfigureAwait(false);
            Assert.That(profileValue.WrappedValue.TryGetValue(out ArrayOf<string> profiles), Is.True);
            TestContext.Out.WriteLine($"Advertised profiles: {string.Join(", ", profiles.ToList())}");
            Assert.That(profiles.Count, Is.EqualTo(1));
            Assert.That(profiles[0], Is.EqualTo("http://opcfoundation.org/UA-Profile/Server/StandardUA2017"));
            Shape[] shapes = LoadFrozen(root, namespaces, resolve);
            XNamespace ns = root.Name.Namespace;
            var nodes = root.Elements().Where(node => node.Attribute("NodeId") != null)
                .ToDictionary(node => resolve(Required(node, "NodeId")));
            var expected = shapes.ToDictionary(shape => shape.Id, _ => new HashSet<ModelId>());
            foreach ((ModelId owner, XElement node) in nodes)
            {
                foreach (XElement reference in node.Elements(ns + "References").Elements(ns + "Reference"))
                {
                    if (resolve(Required(reference, "ReferenceType")) != Core(38))
                    {
                        continue;
                    }
                    ModelId target = resolve(reference.Value);
                    (ModelId source, ModelId encoding) = (bool?)reference.Attribute("IsForward") == false
                        ? (target, owner)
                        : (owner, target);
                    if (expected.TryGetValue(source, out HashSet<ModelId>? edges))
                    {
                        edges.Add(encoding);
                    }
                }
            }

            var defaultBinary = new QualifiedName("Default Binary");
            int aiIndex = session.NamespaceUris.GetIndex(kAiUri);
            Assert.That(aiIndex, Is.GreaterThan(0));
            NodeId metricType = NodeId.Null;
            NodeId metricEncoding = NodeId.Null;
            foreach (Shape shape in shapes)
            {
                EncodingEdge[] xml = expected[shape.Id].Select(id =>
                {
                    XElement target = nodes[id];
                    var name = QualifiedName.Parse(Required(target, "BrowseName"));
                    string uri = namespaces.GetString(name.NamespaceIndex)
                        ?? throw new AssertionException($"Unmapped encoding BrowseName: {name}.");
                    NodeClass kind = Enum.Parse<NodeClass>(target.Name.LocalName[2..]);
                    return new EncodingEdge(id, uri, name.Name, kind);
                }).ToArray();
                Assert.That(xml.Count(edge => edge.BrowseUri == Ua.Namespaces.OpcUa &&
                    edge.BrowseName == defaultBinary.Name &&
                    edge.Kind == NodeClass.Object), Is.EqualTo(1), shape.Name);

                NodeId type = shape.Id.Id.WithNamespaceIndex((ushort)aiIndex);
                BrowseResponse response = await session.BrowseAsync(null, new ViewDescription(), 1,
                    [new BrowseDescription
                    {
                        NodeId = type,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = Ua.ReferenceTypeIds.HasEncoding,
                        IncludeSubtypes = false,
                        ResultMask = (uint)BrowseResultMask.All
                    }], ct).ConfigureAwait(false);
                Assert.That(response.Results.Count, Is.EqualTo(1));
                BrowseResult page = response.Results[0];
                var observed = new List<EncodingEdge>();
                int pages = 0;
                while (true)
                {
                    Assert.That(page.StatusCode, Is.EqualTo(StatusCodes.Good), shape.Name);
                    pages++;
                    if (!page.References.IsNull)
                    {
                        foreach (ReferenceDescription edge in page.References.ToList())
                        {
                            Assert.That(edge.ReferenceTypeId, Is.EqualTo(Ua.ReferenceTypeIds.HasEncoding));
                            Assert.That(edge.IsForward, Is.True);
                            Assert.That(edge.NodeId.ServerIndex, Is.Zero);
                            var id = ExpandedNodeId.ToNodeId(edge.NodeId, session.NamespaceUris);
                            Assert.That(id.IsNull, Is.False);
                            string uri = session.NamespaceUris.GetString(edge.BrowseName.NamespaceIndex)
                                ?? throw new AssertionException($"Unmapped wire BrowseName: {edge.BrowseName}.");
                            observed.Add(new EncodingEdge(Qualify(id, session.NamespaceUris), uri,
                                edge.BrowseName.Name, edge.NodeClass));

                            DataValue identity = await ReadAttributeAsync(session, id, Attributes.NodeId, ct)
                                .ConfigureAwait(false);
                            DataValue browseName = await ReadAttributeAsync(session, id, Attributes.BrowseName, ct)
                                .ConfigureAwait(false);
                            DataValue kind = await ReadAttributeAsync(session, id, Attributes.NodeClass, ct)
                                .ConfigureAwait(false);
                            Assert.That(identity.WrappedValue.TryGetValue(out NodeId readId) && readId == id, Is.True);
                            Assert.That(browseName.WrappedValue.TryGetValue(out QualifiedName readName) &&
                                readName == edge.BrowseName, Is.True);
                            Assert.That(kind.WrappedValue.TryGetValue(out int readKind) &&
                                (NodeClass)readKind == edge.NodeClass, Is.True);
                        }
                    }
                    if (page.ContinuationPoint.Length == 0)
                    {
                        break;
                    }
                    Assert.That(pages, Is.LessThan(256), $"{shape.Name}: HasEncoding continuation did not terminate.");
                    BrowseNextResponse next = await session.BrowseNextAsync(null, false,
                        [page.ContinuationPoint], ct).ConfigureAwait(false);
                    Assert.That(next.Results.Count, Is.EqualTo(1));
                    page = next.Results[0];
                }
                string xmlOnly = string.Join(", ", xml.Except(observed));
                string hostOnly = string.Join(", ", observed.Except(xml));
                TestContext.Out.WriteLine($"{shape.Name} ({shape.Id}); Browse pages={pages}; " +
                    $"expected: {string.Join(", ", xml.AsEnumerable())}; observed: {string.Join(", ", observed)}; " +
                    $"XML-only: {xmlOnly}; host-only: {hostOnly}");
                Assert.That(observed, Is.EquivalentTo(xml), shape.Name);
                if (shape.Name == "EvaluationMetricDataType")
                {
                    EncodingEdge binary = observed.Single(edge => edge.BrowseUri == Ua.Namespaces.OpcUa &&
                        edge.BrowseName == defaultBinary.Name &&
                        edge.Kind == NodeClass.Object);
                    Assert.That(binary.Id.NamespaceUri, Is.EqualTo(kAiUri));
                    metricType = type;
                    metricEncoding = binary.Id.Id.WithNamespaceIndex((ushort)aiIndex);
                }
            }
            Assert.That(metricType.IsNull || metricEncoding.IsNull, Is.False);
            return (metricType, metricEncoding);
        }

        /// <summary>
        /// Verifies the ordered native metric definition before it is used to read binary bodies.
        /// </summary>
        internal static async Task<StructureDefinition> ReadVerifiedMetricDefinitionAsync(
            ISession session,
            string frozenNodeSetPath,
            NodeId metricType,
            NodeId metricEncoding,
            CancellationToken ct)
        {
            Shape expected = LoadFrozen(frozenNodeSetPath).Single(shape => shape.Name == "EvaluationMetricDataType");
            Assert.That(Qualify(metricType, session.NamespaceUris), Is.EqualTo(expected.Id));
            DataValue value = await ReadAttributeAsync(session, metricType, Attributes.DataTypeDefinition, ct)
                .ConfigureAwait(false);
            if (!value.WrappedValue.TryGetValue(out ExtensionObject extension) ||
                !extension.TryGetValue(out StructureDefinition? definition, session.MessageContext))
            {
                throw new AssertionException("The native metric did not return a StructureDefinition.");
            }
            Assert.That(definition.BaseDataType, Is.EqualTo(Ua.DataTypeIds.Structure));
            Assert.That(definition.DefaultEncodingId, Is.EqualTo(metricEncoding));
            Assert.That(definition.StructureType, Is.EqualTo(StructureType.Structure));
            var fields = new Field[definition.Fields.Count];
            for (int i = 0; i < fields.Length; i++)
            {
                StructureField field = definition.Fields[i];
                Assert.That(field.IsOptional, Is.False);
                fields[i] = new Field(field.Name, Qualify(field.DataType, session.NamespaceUris), field.ValueRank);
            }
            AssertFields(expected.Name, expected.Fields, fields);
            TestContext.Out.WriteLine($"Metric definition: {metricType}; Default Binary {metricEncoding}; " +
                string.Join(", ", fields.AsEnumerable()));
            return definition;
        }

        private readonly record struct EncodingEdge(ModelId Id, string BrowseUri, string? BrowseName, NodeClass Kind);
    }
}
