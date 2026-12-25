// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NUnit.Framework;

namespace Opc.Ua.AI.ModelHandoff
{
    public sealed partial class GeneratedAiContractTests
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

        private static IEnumerable<XElement> Definitions() =>
            Read("NodeSet2.xml").Elements(s_nodes + "UADataType").Select(n => n.Element(s_nodes + "Definition")!);

        private static XElement Read(string extension) =>
            XElement.Load(Path.Combine(ModelDirectory(), k_model + extension));

        private static string ModelDirectory() => Environment.GetEnvironmentVariable("OPCUA_AI_C1_MODEL_DIRECTORY")
            ?? throw new InvalidOperationException("Run the isolated tests via Stage-AiModelHandoff.ps1.");

        private const string k_model = "Opc.Ua.AiModelManagement.";

        private static readonly XNamespace s_bsd = "http://opcfoundation.org/BinarySchema/";
        private static readonly XNamespace s_xsd = "http://www.w3.org/2001/XMLSchema";
    }
}
