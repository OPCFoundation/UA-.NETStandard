// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Opc.Ua.XRegistry;

namespace Opc.Ua.AI.ModelHandoff
{
    /// <summary>
    /// Checks the exact staged model and the contracts emitted by the SDK generator.
    /// </summary>
    [TestFixture]
    public sealed class GeneratedAiContractTests
    {
        /// <summary>
        /// Verifies the source allocation table against the declarations.
        /// </summary>
        [Test]
        public void NodeSetAndCsvAllocateTheSameNodes()
        {
            XElement model = Read("NodeSet2.xml");
            string[] namespaceUris = [.. model.Element(s_nodes + "NamespaceUris")!.Elements().Select(n => n.Value)];
            string[] required = [.. model.Descendants(s_nodes + "RequiredModel").Select(n => Attr(n, "ModelUri"))];
            var declarations = model.Elements()
                .Where(e => e.Attribute("NodeId") != null)
                .Select(e => (Id: AiId(Attr(e, "NodeId")), Class: e.Name.LocalName[2..]));
            var allocations = File.ReadLines(Path.Combine(ModelDirectory(), k_model + "NodeIds.csv"))
                .Select(line => line.Split(','))
                .Select(row => (Id: uint.Parse(row[1], CultureInfo.InvariantCulture), Class: row[2]));

            Assert.That(namespaceUris, Is.EqualTo(new[] { k_cloudUri, k_aiUri }));
            Assert.That(required, Is.EqualTo(new[] { Opc.Ua.Namespaces.OpcUa, k_cloudUri }));
            Assert.That(declarations, Is.EquivalentTo(allocations));
        }

        /// <summary>
        /// Checks the generated hierarchy where AI directly extends Cloud declarations.
        /// </summary>
        [TestCase(typeof(ModelRegistryState), typeof(RegistryState), false)]
        [TestCase(typeof(ModelPublisherState), typeof(GroupState), false)]
        [TestCase(typeof(AiResourceState), typeof(ResourceState), true)]
        [TestCase(typeof(ModelVersionsState), typeof(ResourceVersionsState), false)]
        [TestCase(typeof(DatasetVersionsState), typeof(ResourceVersionsState), false)]
        [TestCase(typeof(ModelPublisherCollectionState), typeof(GroupCollectionState), false)]
        [TestCase(typeof(AiResourceCollectionState), typeof(ResourceCollectionState), false)]
        [Category("CTT-AiModelManagement-01")]
        public void GeneratedTypesUseExactCloudBaseTypes(Type type, Type baseType, bool abstractInNodeSet)
        {
            string browseName = type.Name[..^"State".Length] + "Type";
            XElement node = Read("NodeSet2.xml").Elements(s_nodes + "UAObjectType")
                .Single(x => Attr(x, "BrowseName") == "2:" + browseName);
            Assert.That(type.BaseType, Is.EqualTo(baseType));
            Assert.That((bool?)node.Attribute("IsAbstract") ?? false, Is.EqualTo(abstractInNodeSet));
        }

        /// <summary>
        /// Verifies the input and output metadata of every generated AI method declaration.
        /// </summary>
        [Test]
        [Category("CTT-AiModelManagement-03")]
        public void GeneratedMethodArgumentsMatchTheSourceDeclarations()
        {
            XElement model = Read("NodeSet2.xml");
            var namespaceUris = new NamespaceTable();
            namespaceUris.GetIndexOrAppend("urn:probe:padding");
            ushort aiIndex = namespaceUris.GetIndexOrAppend(k_aiUri);
            namespaceUris.GetIndexOrAppend(k_cloudUri);
            var context = new SystemContext(new ProbeTelemetry()) { NamespaceUris = namespaceUris };
            var ownerNodes = new NodeStateCollection().AddOpcUaAI(context)
                .OfType<BaseObjectTypeState>().ToDictionary(n => n.NodeId);
            ILookup<string?, XElement> properties = model.Elements(s_nodes + "UAVariable")
                .ToLookup(n => (string?)n.Attribute("ParentNodeId"));
            foreach (IGrouping<string, XElement> methods in model.Elements(s_nodes + "UAMethod")
                .GroupBy(n => Attr(n, "ParentNodeId")))
            {
                BaseObjectTypeState owner = ownerNodes[new NodeId(AiId(methods.Key), aiIndex)];
                var children = new List<BaseInstanceState>();
                owner.GetChildren(context, children);
                foreach (XElement method in methods)
                {
                    string name = Attr(method, "BrowseName")[2..];
                    var state = children.OfType<MethodState>().Single(m => m.BrowseName.Name == name);
                    string label = $"{owner.BrowseName.Name}.{name}";
                    Assert.That(state.NodeId, Is.EqualTo(new NodeId(AiId(Attr(method, "NodeId")), aiIndex)), label);
                    Assert.That(state.BrowseName.NamespaceIndex, Is.EqualTo(aiIndex), label);
                    var declarations = properties[Attr(method, "NodeId")].ToDictionary(n => Attr(n, "BrowseName"));
                    CheckArguments(declarations, "InputArguments", state.InputArguments, aiIndex, label);
                    CheckArguments(declarations, "OutputArguments", state.OutputArguments, aiIndex, label);
                }
            }
        }

        /// <summary>
        /// Verifies enum labels and values in each declared format and in the generated assembly.
        /// </summary>
        [Test]
        [Category("CTT-AiModelManagement-DataTypes-01")]
        public void AllGeneratedEnumsMatchNodeSetBsdAndXsd()
        {
            XElement binary = Read("Types.bsd");
            XElement xml = Read("Types.xsd");
            XElement[] types = [.. Definitions().Where(d => d.Elements().All(f => f.Attribute("Value") != null))];
            Assert.That(types.Select(d => Attr(d, "Name")),
                Is.EquivalentTo(binary.Elements(s_bsd + "EnumeratedType").Select(n => Attr(n, "Name"))));

            foreach (XElement definition in types)
            {
                string name = Attr(definition, "Name");
                var fields = definition.Elements().Select(f => (Name: Attr(f, "Name"), Value: Attr(f, "Value")));
                XElement bsd = binary.Elements(s_bsd + "EnumeratedType").Single(n => Attr(n, "Name") == name);
                var bsdFields = bsd.Elements(s_bsd + "EnumeratedValue")
                    .Select(n => (Name: Attr(n, "Name"), Value: Attr(n, "Value")));
                var xsdFields = xml.Elements(s_xsd + "simpleType").Single(n => Attr(n, "name") == name)
                    .Descendants(s_xsd + "enumeration").Select(n => Attr(n, "value"));
                Type generated = typeof(ModelIdentitySnapshotDataType).Assembly
                    .GetType("Opc.Ua.AI." + name, throwOnError: true)!;
                var generatedFields = Enum.GetNames(generated).Select(n => (
                    Name: n,
                    Value: Convert.ToInt32(Enum.Parse(generated, n), CultureInfo.InvariantCulture)
                        .ToString(CultureInfo.InvariantCulture)));

                Assert.That(Attr(bsd, "LengthInBits"), Is.EqualTo("32"), name);
                Assert.That(bsdFields, Is.EqualTo(fields), name);
                Assert.That(xsdFields, Is.EqualTo(fields.Select(f => $"{f.Name}_{f.Value}")), name);
                Assert.That(generatedFields, Is.EquivalentTo(fields), name);
            }
        }

        /// <summary>
        /// Checks every staged structure's field type, order, rank and generated Binary identity.
        /// </summary>
        [Test]
        [Category("CTT-AiModelManagement-DataTypes-02")]
        [Category("CTT-AiModelManagement-DataTypes-03")]
        public void EveryStructureMatchesBothSchemasAndHasItsGeneratedBinaryId()
        {
            XElement model = Read("NodeSet2.xml");
            XElement bsd = Read("Types.bsd");
            XElement xml = Read("Types.xsd");
            var types = model.Elements(s_nodes + "UADataType").ToDictionary(n => Attr(n, "NodeId"));
            var namespaceUris = new NamespaceTable();
            namespaceUris.GetIndexOrAppend(k_cloudUri);
            ushort aiIndex = namespaceUris.GetIndexOrAppend(k_aiUri);
            var factory = EncodeableFactory.Create();
            factory.Builder.AddOpcUaAI().Commit();
            var context = new SystemContext(new ProbeTelemetry())
            {
                NamespaceUris = namespaceUris,
                EncodeableFactory = factory
            };
            var generatedTypes = new NodeStateCollection().AddOpcUaAI(context)
                .OfType<DataTypeState>().ToDictionary(n => n.NodeId);
            var structures = types.Values.Where(n => n.Element(s_nodes + "Definition")!
                .Elements().Any(f => f.Attribute("DataType") != null)).ToArray();
            Assert.That(structures.Select(n => Attr(n, "BrowseName")[2..]),
                Is.EquivalentTo(bsd.Elements(s_bsd + "StructuredType").Select(n => Attr(n, "Name"))));

            foreach (XElement structure in structures)
            {
                string name = Attr(structure, "BrowseName")[2..];
                string nodeId = Attr(structure, "NodeId");
                XElement binaryType = bsd.Elements(s_bsd + "StructuredType").Single(n => Attr(n, "Name") == name);
                XElement xmlType = xml.Elements(s_xsd + "complexType").Single(n => Attr(n, "name") == name);
                XElement[] binaryFields = [.. binaryType.Elements(s_bsd + "Field")];
                XElement[] xmlFields = [.. xmlType.Element(s_xsd + "sequence")!.Elements(s_xsd + "element")];
                XElement[] declarationFields = [.. structure.Element(s_nodes + "Definition")!.Elements()];
                var attribute = new DataValue();
                ServiceResult read = generatedTypes[new NodeId(AiId(nodeId), aiIndex)]
                    .ReadAttribute(context, Attributes.DataTypeDefinition, default, default, ref attribute);
                Assert.That(ServiceResult.IsGood(read), Is.True, name);
                Assert.That(attribute.WrappedValue.TryGetValue(out ExtensionObject body), Is.True, name);
                bool hasDefinition = body.TryGetValue(out StructureDefinition? definition);
                Assert.That(hasDefinition, Is.True, name);
                Assert.That(definition!.Fields.Count, Is.EqualTo(declarationFields.Length), name);
                var expectedBinary = new List<(string Name, string Type, string? LengthField)>();
                var expectedXml = new List<(string Name, string Type)>();
                for (int i = 0; i < declarationFields.Length; i++)
                {
                    XElement field = declarationFields[i];
                    string fieldName = Attr(field, "Name");
                    string fieldType = Attr(field, "DataType");
                    StructureField generatedField = definition.Fields[i];
                    (string Binary, string Xml) schemaTypes = fieldType switch
                    {
                        "i=1" => ("opc:Boolean", "xs:boolean"),
                        "i=6" => ("opc:Int32", "xs:int"),
                        "i=9" => ("opc:UInt64", "xs:unsignedLong"),
                        "i=11" or "i=290" => ("opc:Double", "xs:double"),
                        "i=12" => ("opc:String", "xs:string"),
                        "i=15" => ("opc:ByteString", "xs:base64Binary"),
                        "i=21" => ("ua:LocalizedText", "ua:LocalizedText"),
                        _ => ("tns:" + Attr(types[fieldType], "BrowseName")[2..],
                            "tns:" + Attr(types[fieldType], "BrowseName")[2..])
                    };
                    int rank = (int?)field.Attribute("ValueRank") ?? -1;
                    Assert.That((generatedField.Name, generatedField.DataType, generatedField.ValueRank,
                        generatedField.IsOptional), Is.EqualTo((fieldName, ParseModelNodeId(fieldType, aiIndex), rank,
                            (bool?)field.Attribute("IsOptional") ?? false)), $"{name}.{fieldName}");
                    if (rank == 1)
                    {
                        expectedBinary.Add(("NoOf" + fieldName, "opc:Int32", null));
                    }
                    Assert.That(rank, Is.AnyOf(-1, 1), $"{name}.{fieldName}");
                    expectedBinary.Add((fieldName, schemaTypes.Binary, rank == 1 ? "NoOf" + fieldName : null));
                    expectedXml.Add((fieldName, rank == 1 ? "ua:ListOf" + schemaTypes.Binary[4..] : schemaTypes.Xml));
                }

                Assert.That(binaryFields.Select(f => (Attr(f, "Name"), Attr(f, "TypeName"),
                    (string?)f.Attribute("LengthField"))), Is.EqualTo(expectedBinary), name);
                Assert.That(xmlFields.Select(f => (Attr(f, "name"), Attr(f, "type"))),
                    Is.EqualTo(expectedXml), name);

                string encoding = structure.Element(s_nodes + "References")!.Elements()
                    .Single(r => Attr(r, "ReferenceType") == "HasEncoding").Value;
                XElement encodingNode = model.Elements(s_nodes + "UAObject")
                    .Single(n => Attr(n, "NodeId") == encoding);
                Type generated = typeof(ModelIdentitySnapshotDataType).Assembly
                    .GetType("Opc.Ua.AI." + name, throwOnError: true)!;
                var value = (IEncodeable)Activator.CreateInstance(generated)!;
                Assert.That(Attr(encodingNode, "BrowseName"), Is.EqualTo("Default Binary"), name);
                Assert.That(value.TypeId, Is.EqualTo(new ExpandedNodeId(AiId(nodeId), k_aiUri)), name);
                Assert.That(value.BinaryEncodingId, Is.EqualTo(new ExpandedNodeId(AiId(encoding), k_aiUri)), name);
                Assert.That(definition.DefaultEncodingId, Is.EqualTo(new NodeId(AiId(encoding), aiIndex)), name);
            }
        }

        /// <summary>
        /// Checks the snapshot against independent Binary, Compact JSON and XML body vectors.
        /// </summary>
        [TestCase(2, false)]
        [TestCase(3, true)]
        [Category("CTT-AiModelManagement-DataTypes-03")]
        public void IdentitySnapshotMatchesIndependentWireVectors(int aiIndex, bool hasDigest)
        {
            ByteString digest = hasDigest ? ByteString.From(new byte[] { 0x81, 0x02 }) : ByteString.Empty;
            var value = new ModelIdentitySnapshotDataType
            {
                ModelId = "example",
                Version = "001a",
                Digest = digest,
                DigestAlgorithm = hasDigest ? "sha-256" : string.Empty,
                DigestProvenance = hasDigest ? DigestProvenanceEnum.VerifiedOnStage : DigestProvenanceEnum.NotAvailable
            };
            byte[] binary = Body(writer =>
            {
                WriteString(writer, "example");
                WriteString(writer, "001a");
                writer.Write(hasDigest ? 2 : 0);
                if (hasDigest)
                {
                    writer.Write((byte)0x81);
                    writer.Write((byte)0x02);
                }
                WriteString(writer, hasDigest ? "sha-256" : string.Empty);
                writer.Write(hasDigest ? 3 : 0);
            });
            string json = hasDigest
                ? """
                  {"ModelId":"example","Version":"001a","Digest":"gQI=",
                   "DigestAlgorithm":"sha-256","DigestProvenance":3}
                  """
                : """{"ModelId":"example","Version":"001a","Digest":"","DigestAlgorithm":"","DigestProvenance":0}""";
            var factory = EncodeableFactory.Create();
            factory.Builder.AddEncodeableType(ModelIdentitySnapshotDataTypeActivator.Instance).Commit();
            var context = new ServiceMessageContext(new ProbeTelemetry(), factory);
            while (context.NamespaceUris.Count < aiIndex)
            {
                context.NamespaceUris.Append("urn:probe:" + context.NamespaceUris.Count);
            }
            Assert.That(context.NamespaceUris.Append(k_aiUri), Is.EqualTo(aiIndex));

            using (var encoder = new BinaryEncoder(context))
            {
                encoder.WriteExtensionObject(null, new ExtensionObject(value));
                byte[] expected = Body(writer =>
                {
                    writer.Write((byte)1);
                    writer.Write((byte)aiIndex);
                    writer.Write((ushort)48);
                    writer.Write((byte)1);
                    writer.Write(binary.Length);
                    writer.Write(binary);
                });
                Assert.That(encoder.CloseAndReturnBuffer(), Is.EqualTo(expected));
                using var decoder = new BinaryDecoder(expected, context);
                bool decodedBody = decoder.ReadExtensionObject(null)
                    .TryGetValue(out ModelIdentitySnapshotDataType? decoded);
                Assert.That(decodedBody, Is.True);
                CheckIdentity(decoded!, value);
                Assert.That(decoder.Position, Is.EqualTo(expected.Length));
            }

            using (var encoder = new JsonEncoder(context, JsonEncoderOptions.Compact))
            {
                value.Encode(encoder);
                string encoded = encoder.CloseAndReturnText();
                Assert.That(JsonNode.DeepEquals(JsonNode.Parse(encoded), JsonNode.Parse(json)), Is.True, encoded);
            }
            using (var decoder = new JsonDecoder(json, context))
            {
                var decoded = new ModelIdentitySnapshotDataType();
                decoded.Decode(decoder);
                CheckIdentity(decoded, value);
            }
            if (hasDigest)
            {
                CheckXmlIdentity(value, context);
            }
        }

        private static IEnumerable<XElement> Definitions() =>
            Read("NodeSet2.xml").Elements(s_nodes + "UADataType").Select(n => n.Element(s_nodes + "Definition")!);

        private static XElement Read(string extension) =>
            XElement.Load(Path.Combine(ModelDirectory(), k_model + extension));

        private static string ModelDirectory() => Environment.GetEnvironmentVariable("OPCUA_AI_C1_MODEL_DIRECTORY")
            ?? throw new InvalidOperationException("Run the isolated tests via Stage-AiModelHandoff.ps1.");

        private static string Attr(XElement node, XName name) =>
            (string?)node.Attribute(name) ?? throw new InvalidDataException($"Missing {name} on {node.Name}.");

        private static uint AiId(string text)
        {
            Assert.That(text, Does.StartWith("ns=2;i="));
            return uint.Parse(text[7..], CultureInfo.InvariantCulture);
        }

        private static void CheckArguments(
            Dictionary<string, XElement> declarations,
            string direction,
            PropertyState<ArrayOf<Argument>>? actual,
            ushort aiIndex,
            string method)
        {
            string label = $"{method}.{direction}";
            if (!declarations.TryGetValue(direction, out XElement? declaration))
            {
                Assert.That(actual, Is.Null, label);
                return;
            }

            var expected = declaration.Descendants(s_uaTypes + "Argument").Select(a =>
            {
                string dataType = a.Element(s_uaTypes + "DataType")!.Element(s_uaTypes + "Identifier")!.Value;
                return (a.Element(s_uaTypes + "Name")!.Value, ParseModelNodeId(dataType, aiIndex),
                    (int)a.Element(s_uaTypes + "ValueRank")!,
                    a.Element(s_uaTypes + "ArrayDimensions")!.Elements().Select(n => (uint)n).ToArray());
            }).ToArray();

            Assert.That(actual, Is.Not.Null, label);
            Argument[] arguments = actual!.Value.ToArray() ?? throw new InvalidDataException(label);
            Assert.That(arguments.Length, Is.EqualTo(expected.Length), label);
            for (int i = 0; i < arguments.Length; i++)
            {
                Argument argument = arguments[i];
                (string name, NodeId dataType, int rank, uint[] dimensions) = expected[i];
                Assert.That((argument.Name, argument.DataType, argument.ValueRank),
                    Is.EqualTo((name, dataType, rank)), label);
                Assert.That(argument.ArrayDimensions.Span.ToArray(), Is.EqualTo(dimensions), label);
            }
        }

        private static NodeId ParseModelNodeId(string text, ushort aiIndex) =>
            text.StartsWith("ns=2;", StringComparison.Ordinal) ? new NodeId(AiId(text), aiIndex) : NodeId.Parse(text);

        private static byte[] Body(Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
            write(writer);
            writer.Flush();
            return stream.ToArray();
        }

        private static void WriteString(BinaryWriter writer, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static void CheckIdentity(ModelIdentitySnapshotDataType decoded, ModelIdentitySnapshotDataType expected)
        {
            Assert.That(decoded.ModelId, Is.EqualTo(expected.ModelId));
            Assert.That(decoded.Version, Is.EqualTo(expected.Version));
            Assert.That(decoded.Digest, Is.EqualTo(expected.Digest));
            Assert.That(decoded.DigestAlgorithm, Is.EqualTo(expected.DigestAlgorithm));
            Assert.That(decoded.DigestProvenance, Is.EqualTo(expected.DigestProvenance));
        }

        private static void CheckXmlIdentity(ModelIdentitySnapshotDataType value, IServiceMessageContext context)
        {
            XNamespace ns = k_aiUri;
            var expected = new XElement(ns + "ModelIdentitySnapshotDataType",
                new XElement(ns + "ModelId", "example"),
                new XElement(ns + "Version", "001a"),
                new XElement(ns + "Digest", "gQI="),
                new XElement(ns + "DigestAlgorithm", "sha-256"),
                new XElement(ns + "DigestProvenance", "VerifiedOnStage_3"));
            var text = new StringBuilder();
            using (var writer = XmlWriter.Create(text))
            using (var encoder = new XmlEncoder(
                new XmlQualifiedName(expected.Name.LocalName, k_aiUri), writer, context))
            {
                value.Encode(encoder);
                encoder.Close();
            }

            XElement result = XElement.Parse(text.ToString());
            Assert.That(result.Name, Is.EqualTo(expected.Name));
            Assert.That(result.Elements().Select(e => (e.Name, e.Value)),
                Is.EqualTo(expected.Elements().Select(e => (e.Name, e.Value))));

            using XmlReader reader = expected.CreateReader();
            using var decoder = new XmlDecoder(null, reader, context);
            var decoded = new ModelIdentitySnapshotDataType();
            decoded.Decode(decoder);
            CheckIdentity(decoded, value);
        }

        private sealed class ProbeTelemetry() : TelemetryContextBase(NullLoggerFactory.Instance);

        private const string k_model = "Opc.Ua.AiModelManagement.";
        private const string k_aiUri = "http://opcfoundation.org/UA/AI/";
        private const string k_cloudUri = "http://opcfoundation.org/UA/xRegistry/";
        private static readonly XNamespace s_nodes = "http://opcfoundation.org/UA/2011/03/UANodeSet.xsd";
        private static readonly XNamespace s_bsd = "http://opcfoundation.org/BinarySchema/";
        private static readonly XNamespace s_xsd = "http://www.w3.org/2001/XMLSchema";
        private static readonly XNamespace s_uaTypes = "http://opcfoundation.org/UA/2008/02/Types.xsd";
    }
}
