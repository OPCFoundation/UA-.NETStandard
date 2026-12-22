// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using NUnit.Framework;
using Opc.Ua.Client;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Independent structure-definition oracle and read-only wire assertion for DataTypes-02.
    /// </summary>
    [TestFixture]
    [Category("AIModelManagement")]
    public sealed partial class AiStructureConformanceTests
    {
        [Test]
        [Explicit("Requires the frozen normative NodeSet, not the SDK's generated model input.")]
        public void FrozenOracleResolvesAllEightStructuresAndTheirFields()
        {
            string path = Environment.GetEnvironmentVariable("OPCUA_AI_FROZEN_NODESET")
                ?? throw new AssertionException("Set OPCUA_AI_FROZEN_NODESET to the frozen AI NodeSet path.");
            Shape[] structures = LoadFrozen(path);

            Assert.That(structures.Sum(shape => shape.Fields.Length), Is.EqualTo(33));
            Shape safety = structures.Single(shape => shape.Name == "SafetyAssessmentDataType");
            Assert.That(safety.Fields[0], Is.EqualTo(new Field("Category", Core(12), -1)));
            Assert.That(safety.Fields[3], Is.EqualTo(new Field("Detail", Core(21), -1)));
            Shape signature = structures.Single(shape => shape.Name == "TensorSignatureDataType");
            Assert.That(signature.Fields[2], Is.EqualTo(new Field("Shape", Core(6), 1)));
            Shape identity = structures.Single(shape => shape.Name == "ModelIdentitySnapshotDataType");
            Assert.That(identity.Fields.Select(field => field.Name), Is.EqualTo(kIdentityFields));
            Assert.That(identity.Fields[4].DataType, Is.EqualTo(new ModelId(kAiUri, new NodeId(29u))));
        }

        [Test]
        public void StructureComparisonRejectsReorderingAndTypeOrRankDrift()
        {
            Field category = new("Category", Core(12), -1);
            Field detail = new("Detail", Core(21), -1);
            Field[] expected = [category, detail];

            AssertFields("SafetyAssessmentDataType", expected, [category, detail]);
            Assert.Throws<AssertionException>(() =>
                AssertFields("SafetyAssessmentDataType", expected, [detail, category]));
            Assert.Throws<AssertionException>(() =>
                AssertFields("SafetyAssessmentDataType", expected, [category, detail with { Name = "Description" }]));
            Assert.Throws<AssertionException>(() =>
                AssertFields("SafetyAssessmentDataType", expected, [category, detail with { DataType = Core(12) }]));
            Assert.Throws<AssertionException>(() =>
                AssertFields("SafetyAssessmentDataType", expected, [category, detail with { ValueRank = 1 }]));
            Assert.Throws<AssertionException>(() =>
                AssertFields("SafetyAssessmentDataType", expected,
                    [category, detail with { DataType = new ModelId(kAiUri, new NodeId(21u)) }]));
            Assert.Throws<AssertionException>(() =>
                AssertFields("SafetyAssessmentDataType", expected, [category]));
            Assert.Throws<AssertionException>(() =>
                AssertFields("SafetyAssessmentDataType", expected, [category, detail, detail]));
        }

        /// <summary>
        /// Compares the frozen declarations with a test-owned authenticated staged loopback session.
        /// </summary>
        internal static async Task AssertStagedStructuresAsync(
            ISession session,
            string frozenNodeSetPath,
            CancellationToken ct)
        {
            EndpointDescription endpoint = session.ConfiguredEndpoint.Description;
            var url = new Uri(endpoint.EndpointUrl ?? throw new AssertionException("Missing endpoint URL."));
            Assert.That(url.IsLoopback && url.Scheme == Utils.UriSchemeOpcTcp, Is.True);
            Assert.That(session.Connected, Is.True);
            Assert.That(endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
            Assert.That(session.Identity.TokenType, Is.EqualTo(UserTokenType.UserName));

            Shape[] expected = LoadFrozen(frozenNodeSetPath);
            DataValue profileValue = await ReadAttributeAsync(session,
                Opc.Ua.VariableIds.Server_ServerCapabilities_ServerProfileArray, Attributes.Value, ct)
                .ConfigureAwait(false);
            if (!profileValue.WrappedValue.TryGetValue(out ArrayOf<string> profiles) ||
                profiles.ToArray() is not string[] advertised)
            {
                throw new AssertionException("ServerProfileArray did not return a String array.");
            }
            TestContext.Out.WriteLine($"Advertised profiles: {string.Join(", ", advertised)}");

            NamespaceTable namespaces = session.NamespaceUris;
            int aiIndex = namespaces.GetIndex(kAiUri);
            Assert.That(aiIndex, Is.GreaterThan(0));
            var direct = new Dictionary<ModelId, ReferenceDescription>();
            var visited = new HashSet<NodeId> { Opc.Ua.DataTypeIds.Structure };
            var pending = new Queue<NodeId>();
            pending.Enqueue(Opc.Ua.DataTypeIds.Structure);
            while (pending.TryDequeue(out NodeId parent))
            {
                BrowseResponse response = await session.BrowseAsync(null, new ViewDescription(), 32,
                    [new BrowseDescription
                    {
                        NodeId = parent,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = Opc.Ua.ReferenceTypeIds.HasSubtype,
                        NodeClassMask = (uint)NodeClass.DataType,
                        ResultMask = (uint)BrowseResultMask.All
                    }], ct).ConfigureAwait(false);
                Assert.That(response.Results.Count, Is.EqualTo(1));
                BrowseResult page = response.Results[0];
                while (true)
                {
                    Assert.That(page.StatusCode, Is.EqualTo(StatusCodes.Good), parent.ToString());
                    foreach (ReferenceDescription reference in page.References)
                    {
                        Assert.That(reference.ReferenceTypeId, Is.EqualTo(Opc.Ua.ReferenceTypeIds.HasSubtype));
                        Assert.That(reference.IsForward, Is.True);
                        Assert.That(reference.NodeClass, Is.EqualTo(NodeClass.DataType));
                        NodeId id = ExpandedNodeId.ToNodeId(reference.NodeId, namespaces);
                        Assert.That(id.IsNull, Is.False);
                        if (id.NamespaceIndex == aiIndex)
                        {
                            Assert.That(parent, Is.EqualTo(Opc.Ua.DataTypeIds.Structure), id.ToString());
                            direct.Add(Qualify(id, namespaces), reference);
                        }
                        if (visited.Add(id))
                        {
                            pending.Enqueue(id);
                        }
                    }
                    if (page.ContinuationPoint.Length == 0)
                    {
                        break;
                    }
                    BrowseNextResponse next = await session.BrowseNextAsync(null, false,
                        [page.ContinuationPoint], ct).ConfigureAwait(false);
                    Assert.That(next.Results.Count, Is.EqualTo(1));
                    page = next.Results[0];
                }
            }

            Assert.That(direct.Keys, Is.EquivalentTo(expected.Select(shape => shape.Id)));
            foreach (Shape shape in expected)
            {
                ReferenceDescription reference = direct[shape.Id];
                Assert.That(reference.BrowseName, Is.EqualTo(new QualifiedName(shape.Name, (ushort)aiIndex)));
                DataValue result = await ReadAttributeAsync(session,
                    ExpandedNodeId.ToNodeId(reference.NodeId, namespaces), Attributes.DataTypeDefinition, ct)
                    .ConfigureAwait(false);
                if (!result.WrappedValue.TryGetValue(out ExtensionObject extension) ||
                    !extension.TryGetValue(out StructureDefinition? definition, session.MessageContext))
                {
                    throw new AssertionException($"{shape.Name} did not return a StructureDefinition.");
                }
                Assert.That(Qualify(definition.BaseDataType, namespaces), Is.EqualTo(Core(22)), shape.Name);
                var observed = new Field[definition.Fields.Count];
                for (int i = 0; i < observed.Length; i++)
                {
                    StructureField field = definition.Fields[i];
                    observed[i] = new Field(field.Name, Qualify(field.DataType, namespaces), field.ValueRank);
                    string? frozen = shape.ArrayDimensions.ElementAtOrDefault(i);
                    string? actual = field.ArrayDimensions.ToArray() is uint[] dimensions
                        ? string.Join(",", dimensions)
                        : null;
                    if (actual != frozen)
                    {
                        TestContext.Out.WriteLine($"{shape.Name}.{field.Name} ArrayDimensions: " +
                            $"NodeSet [{frozen ?? "omitted"}], wire [{actual ?? "omitted"}]");
                    }
                }
                AssertFields(shape.Name, shape.Fields, observed);
            }
        }

        private static async Task<DataValue> ReadAttributeAsync(
            ISession session, NodeId node, uint attribute, CancellationToken ct)
        {
            ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = node, AttributeId = attribute }], ct).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            DataValue result = response.Results[0];
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), $"{node} attribute {attribute}");
            return result;
        }

        private static Shape[] LoadFrozen(string path)
        {
            (XElement root, NamespaceTable namespaces, Func<string, ModelId> resolve) = ReadFrozenNodeSet(path);
            return LoadFrozen(root, namespaces, resolve);
        }

        private static Shape[] LoadFrozen(XElement root, NamespaceTable namespaces, Func<string, ModelId> resolve)
        {
            XNamespace ns = root.Name.Namespace;
            Shape[] shapes = root.Elements(ns + "UADataType")
                .Where(type => type.Elements(ns + "References").Elements(ns + "Reference").Any(reference =>
                    (bool?)reference.Attribute("IsForward") == false &&
                    resolve(Required(reference, "ReferenceType")) == Core(45) &&
                    resolve(reference.Value) == Core(22)))
                .Select(type =>
                {
                    ModelId id = resolve(Required(type, "NodeId"));
                    QualifiedName name = QualifiedName.Parse(Required(type, "BrowseName"));
                    Assert.That(namespaces.GetString(name.NamespaceIndex), Is.EqualTo(id.NamespaceUri));
                    XElement[] members = type.Elements(ns + "Definition").Single().Elements(ns + "Field").ToArray();
                    Field[] fields = members
                        .Select(field => new Field(Required(field, "Name"), resolve(Required(field, "DataType")),
                            int.Parse((string?)field.Attribute("ValueRank") ?? "-1", CultureInfo.InvariantCulture)))
                        .ToArray();
                    return new Shape(id, name.Name ?? throw new AssertionException($"Missing BrowseName for {id}."),
                        fields, members.Select(field => (string?)field.Attribute("ArrayDimensions")).ToArray());
                })
                .ToArray();
            Assert.That(shapes.Select(shape => shape.Name), Is.EquivalentTo(kStructureNames));
            Assert.That(shapes.Select(shape => shape.Id.NamespaceUri), Is.All.EqualTo(kAiUri));
            return shapes;
        }

        private static (XElement Root, NamespaceTable Namespaces, Func<string, ModelId> Resolve) ReadFrozenNodeSet(
            string path)
        {
            byte[] xml = File.ReadAllBytes(path);
            Assert.That(Convert.ToHexString(SHA256.HashData(xml)), Is.EqualTo(kFrozenSha256),
                "Expected the normative AI NodeSet pinned by OPC12000-Metaverse ae2cf440.");
            using var stream = new MemoryStream(xml, writable: false);
            XElement root = XDocument.Load(stream).Root
                ?? throw new AssertionException("Missing NodeSet document root.");
            XNamespace ns = root.Name.Namespace;
            var namespaces = new NamespaceTable();
            XElement namespaceUris = root.Element(ns + "NamespaceUris")
                ?? throw new AssertionException("Missing NodeSet NamespaceUris.");
            foreach (XElement uri in namespaceUris.Elements(ns + "Uri"))
            {
                namespaces.GetIndexOrAppend(uri.Value);
            }
            Dictionary<string, string> aliases = root.Elements(ns + "Aliases").Elements(ns + "Alias")
                .ToDictionary(alias => Required(alias, "Alias"), alias => alias.Value, StringComparer.Ordinal);
            ModelId Resolve(string id) =>
                Qualify(NodeId.Parse(aliases.TryGetValue(id, out string? target) ? target : id), namespaces);

            return (root, namespaces, Resolve);
        }

        private static void AssertFields(string name, Field[] expected, Field[] observed)
        {
            Assert.That(observed, Is.EqualTo(expected), name);
        }

        private static string Required(XElement element, string attribute)
        {
            return (string?)element.Attribute(attribute)
                ?? throw new AssertionException($"{element.Name.LocalName} is missing {attribute}.");
        }

        private static ModelId Qualify(NodeId id, NamespaceTable namespaces)
        {
            string uri = namespaces.GetString(id.NamespaceIndex)
                ?? throw new AssertionException($"Unmapped namespace index in {id}.");
            return new ModelId(uri, id.WithNamespaceIndex(0));
        }

        private static ModelId Core(uint id) => new(Opc.Ua.Namespaces.OpcUa, new NodeId(id));

        private const string kAiUri = "http://opcfoundation.org/UA/AI/";
        private const string kFrozenSha256 = "BEF02D5ED158E10D03D92E9F27961169A2DC08E2C0314918D17ED0DC9393E6A4";
        private static readonly string[] kIdentityFields =
            ["ModelId", "Version", "Digest", "DigestAlgorithm", "DigestProvenance"];
        private static readonly string[] kStructureNames =
        [
            "TensorSignatureDataType", "ModelReferenceDataType", "UsageDataType", "CapabilityDataType",
            "SafetyAssessmentDataType", "EvaluationMetricDataType", "RateLimitDataType", "ModelIdentitySnapshotDataType"
        ];

        private readonly record struct ModelId(string NamespaceUri, NodeId Id);
        private readonly record struct Field(string? Name, ModelId DataType, int ValueRank);
        private sealed record Shape(ModelId Id, string Name, Field[] Fields, string?[] ArrayDimensions);
    }
}
