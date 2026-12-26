// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using NUnit.Framework;
using UaDataTypeIds = Opc.Ua.DataTypeIds;
using UaObjectIds = Opc.Ua.ObjectIds;

namespace Opc.Ua.OpenUsd.ModelHandoff
{
    public sealed partial class GeneratedOpenUsdContractTests
    {
        /// <summary>
        /// Checks the exact model namespace, schema identities and allocation table.
        /// </summary>
        [TestCase("Opc.Ua.OpenUsd", k_bindingUri, 2, 217)]
        [TestCase("Opc.Ua.OpenUsdScene", k_sceneUri, 1, 196)]
        public void ModelDeclarationsAndAllocationsAgree(string file, string uri, int sourceIndex, int count)
        {
            XElement root = ReadModel(file, "NodeSet2.xml");
            XElement model = root.Element(s_nodes + "Models")!.Element(s_nodes + "Model")!;
            Assert.That(Attr(model, "ModelUri"), Is.EqualTo(uri));
            Assert.That(Attr(model, "XmlSchemaUri"), Is.EqualTo(uri + "Types.xsd"));
            Assert.That(Attr(model, "ModelVersion"), Is.EqualTo("1.0.0-rc2"));
            Assert.That(root.Element(s_nodes + "NamespaceUris")!.Elements().ElementAt(sourceIndex - 1).Value,
                Is.EqualTo(uri));
            Assert.That(Attr(ReadModel(file, "Types.xsd"), "targetNamespace"), Is.EqualTo(uri + "Types.xsd"));
            Assert.That(Attr(ReadModel(file, "Types.bsd"), "TargetNamespace"), Is.EqualTo(uri));

            var declarations = root.Elements().Where(n => n.Attribute("NodeId") != null)
                .Select(n =>
                {
                    NodeId id = NodeId.Parse(Attr(n, "NodeId"));
                    Assert.That(id.NamespaceIndex, Is.EqualTo(sourceIndex));
                    Assert.That(id.TryGetValue(out uint numericId), Is.True);
                    return (Id: numericId, Class: n.Name.LocalName[2..]);
                }).ToArray();
            var allocations = File.ReadLines(Input("metaverse", "model", file + ".NodeIds.csv"))
                .Select(row => row.Split(','))
                .Select(row => (uint.Parse(row[1], CultureInfo.InvariantCulture), Class: row[2]));
            Assert.That(declarations.Length, Is.EqualTo(count));
            Assert.That(declarations.Select(n => n.Id).Distinct().Count(), Is.EqualTo(count));
            Assert.That(declarations, Is.EquivalentTo(allocations));
        }

        /// <summary>
        /// Checks the reciprocal source pins and the revised declaration and hosted-runtime facet separation.
        /// </summary>
        [Test]
        [Category("CTT-OU-PathInvalidation-01")]
        public void ProfilesKeepPathInvalidationOptionalAndDeclareItsRevisionProperties()
        {
            const string reciprocal = "f0a7177848049d204c2b9826b04c9d9ee26aa75a";
            const string cloudPin = "9597b7414d0ece0fd7cd7e4fe02e344b32a36e4e";
            AssertManifestReference("openusd-binding", "OPC 12000-2", reciprocal);
            AssertManifestReference("openusd-scene", "OPC 12000-1", reciprocal);
            AssertManifestReference("openusd-binding", "OPC 30460-1", cloudPin);

            JsonNode profile = JsonNode.Parse(File.ReadAllText(
                Input("metaverse", "source", "openusd-binding", "profiles.json")))!;
            Assert.That(Attr(Named(profile["conformanceUnits"]!, "OU-PathInvalidation"), "category"),
                Is.EqualTo("Server"));
            JsonNode representation = Named(profile["profiles"]!, "OpenUSD Representation Server Facet")["includes"]!;
            JsonNode hosted = Named(profile["profiles"]!, "OpenUSD Hosted Runtime Server Facet")["includes"]!;
            Assert.That((bool)Named(representation, "OU-PathInvalidation")["optional"]!, Is.True);
            Assert.That((bool)Named(hosted, "OU-PathInvalidation")["optional"]!, Is.True);
            Assert.That((bool)Named(hosted, "OU-Diagnostics")["optional"]!, Is.False);
            Assert.That(representation.AsArray().Any(n => (string?)n!["name"] == "OU-Diagnostics"), Is.False);

            SystemContext context = NewContext(cloudFirst: true);
            NodeStateCollection nodes = new NodeStateCollection().AddOpcUaOpenUsd(context);
            foreach ((uint owner, uint id, string propertyName) in new (uint, uint, string)[]
            {
                (27, 116, "CompositionRevision"), (32, 117, "CompositionRevision"),
                (7, 120, "TargetCompositionRevision")
            })
            {
                BaseObjectTypeState type = FindType(nodes, Id(context, k_bindingUri, owner));
                var property = (BaseVariableState)Child(context, type, Name(context, k_bindingUri, propertyName));
                Assert.That(property.NodeId, Is.EqualTo(Id(context, k_bindingUri, id)), propertyName);
                Assert.That(property.DataType, Is.EqualTo(UaDataTypeIds.UInt64), propertyName);
                Assert.That(property.ValueRank, Is.EqualTo(ValueRanks.Scalar), propertyName);
                Assert.That(property.ModellingRuleId, Is.EqualTo(UaObjectIds.ModellingRule_Optional), propertyName);
            }
        }

        /// <summary>
        /// Checks every Binding enum name and value against both normative schemas and generated code.
        /// </summary>
        [Test]
        [Category("CTT-OU-Namespace-05")]
        public void BindingEnumerationsMatchBothSchemas()
        {
            XElement model = ReadModel("Opc.Ua.OpenUsd", "NodeSet2.xml");
            XElement bsd = ReadModel("Opc.Ua.OpenUsd", "Types.bsd");
            XElement xsd = ReadModel("Opc.Ua.OpenUsd", "Types.xsd");
            XElement[] enums =
                [.. model.Elements(s_nodes + "UADataType").Select(n => n.Element(s_nodes + "Definition")!)];
            Assert.That(enums.Length, Is.EqualTo(9));
            foreach (XElement definition in enums)
            {
                string name = Attr(definition, "Name");
                Type generated = typeof(OpenUsdAssetKindEnum).Assembly.GetType("Opc.Ua.OpenUsd." + name, true)!;
                var fields = definition.Elements().Select(n => (Attr(n, "Name"), Attr(n, "Value")));
                XElement binary = bsd.Elements(s_bsd + "EnumeratedType").Single(n => Attr(n, "Name") == name);
                var xmlValues = xsd.Elements(s_xsd + "simpleType").Single(n => Attr(n, "name") == name)
                    .Descendants(s_xsd + "enumeration").Select(n => Attr(n, "value"));
                Assert.That(Attr(binary, "LengthInBits"), Is.EqualTo("32"), name);
                Assert.That(binary.Elements(s_bsd + "EnumeratedValue")
                    .Select(n => (Attr(n, "Name"), Attr(n, "Value"))),
                    Is.EqualTo(fields), name);
                Assert.That(xmlValues, Is.EqualTo(fields.Select(f => f.Item1 + "_" + f.Item2)), name);
                Assert.That(Enum.GetNames(generated).Select(n => (n,
                    Convert.ToInt32(Enum.Parse(generated, n), CultureInfo.InvariantCulture)
                        .ToString(CultureInfo.InvariantCulture))), Is.EquivalentTo(fields), name);
            }
        }

        private static XElement ReadModel(string name, string suffix) =>
            XElement.Load(Input("metaverse", "model", name + "." + suffix));

        private static string Input(params string[] parts)
        {
            string root = Environment.GetEnvironmentVariable("OPCUA_OPENUSD_BW1_INPUT_DIRECTORY")
                ?? throw new InvalidOperationException("Run the isolated tests via Stage-OpenUsdModelHandoff.ps1.");
            return Path.Combine([root, .. parts]);
        }

        private static string Attr(JsonNode node, string name) =>
            (string?)node[name] ?? throw new InvalidDataException($"Missing {name} in JSON input.");

        private static JsonNode Named(JsonNode nodes, string name) =>
            nodes.AsArray().Single(node => (string?)node!["name"] == name)!;

        private static void AssertManifestReference(string part, string label, string revision)
        {
            JsonNode manifest = JsonNode.Parse(File.ReadAllText(Input("metaverse", "source", part, "manifest.json")))!;
            JsonNode reference = manifest["normativeReferences"]!.AsArray()
                .Single(node => (string?)node!["label"] == label)!;
            Assert.That(Attr(reference, "url"), Does.Contain("/blob/" + revision + "/"), label);
        }

        private static readonly XNamespace s_bsd = "http://opcfoundation.org/BinarySchema/";
        private static readonly XNamespace s_xsd = "http://www.w3.org/2001/XMLSchema";
    }
}
