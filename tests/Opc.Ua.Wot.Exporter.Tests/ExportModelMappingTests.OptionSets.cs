// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Export;

namespace Opc.Ua.Wot.Exporter.Tests
{
    public sealed partial class ExportModelMappingTests
    {
        /// <summary>
        /// Maps structured OptionSets to nullable named bits without changing the native projection.
        /// </summary>
        [TestCase(-1, false)]
        [TestCase(-1, true)]
        [TestCase(1, true)]
        [TestCase(2, true)]
        public async Task StructuredOptionSetsExposeNamedBitsAndNativeMasksAsync(
            int rank, bool includeCoreDefinition)
        {
            UANodeSet source = OptionSetSource("i=12755", rank, includeCoreDefinition);
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            using WotDocumentSet documents = result.Value!;
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            Assert.That(documents.TryGetDocument(documents.RootHref, out WotDocument root), Is.True);
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            var diagnostics = new List<string>();
            AssertNoIntegerSchema(root.Properties["Flags"]);
            using var enriched = WotDocument.Parse(mapping.Apply(
                root.Utf8Json, "model", diagnostics));

            JsonElement schema = enriched.Properties["Flags"];
            AssertNoIntegerSchema(schema);
            Assert.That(schema.GetProperty("uav:mapToType").GetString(),
                Is.EqualTo("nsu=https://models.example.com/pump;i=3002"));
            for (int dimension = 0; dimension < rank; dimension++)
            {
                schema = schema.GetProperty("items");
            }
            AssertStructuredOptionSetSchema(schema);
            Assert.That(diagnostics, Is.Empty);
            Assert.That(JsonElement.DeepEquals(
                enriched.RootElement.GetProperty("uav:nodes"), root.RootElement.GetProperty("uav:nodes")), Is.True);

            using var exported = new WotDocumentSet(documents.RootHref, documents.Entries.ToList()
                .Select(entry => new WotDocumentSetEntry(entry.Href,
                    WotDocument.Parse(mapping.Apply(entry.Document.Utf8Json, entry.Href, [])))).ToArrayOf());
            WotConversionResult<UANodeSet> restored = await WotNodeSetConverter.ToNodeSetAsync(exported)
                .ConfigureAwait(false);
            Assert.That(restored.Success, Is.True, string.Join(Environment.NewLine, restored.Diagnostics));
            restored.Value!.Extensions = null;
            UANode[] restoredItems = restored.Value.Items!;
            Assert.That(restoredItems.Select(node => node.NodeId),
                Is.EquivalentTo(source.Items!.Select(node => node.NodeId)));
            // Compare native facts in source order after merging the document partitions.
            restored.Value.Items = [.. source.Items!.Select(expected =>
                restoredItems.Single(actual => actual.NodeId == expected.NodeId))];
            NodeSetComparisonResult comparison = NodeSetComparer.CompareEquivalent(source, restored.Value);
            Assert.That(comparison.AreEquivalent, Is.True, string.Join(Environment.NewLine, comparison.Differences));
        }

        /// <summary>
        /// Distinguishes null, empty masks, omitted bits and explicit false in ordinary WoT payloads.
        /// </summary>
        [TestCase("null", true)]
        [TestCase("{}", true)]
        [TestCase(/*lang=json,strict*/ """{"Active":false}""", true)]
        [TestCase(/*lang=json,strict*/ """{"Fault":true}""", true)]
        [TestCase(/*lang=json,strict*/ """{"Unknown":true}""", false)]
        [TestCase(/*lang=json,strict*/ """{"Active":0}""", false)]
        [TestCase(/*lang=json,strict*/ """{"Active":null}""", false)]
        [TestCase(/*lang=json,strict*/ """
            {"uav:optionSetNativeValue":{
              "dataTypeId":"nsu=https://models.example.com/pump;i=3002","value":"EA==","validBits":"EA=="}}
            """, true)]
        [TestCase(/*lang=json,strict*/ """{"uav:optionSetNativeValue":{"value":"EA==","validBits":"EA=="}}""", false)]
        public async Task StructuredOptionSetPayloadSchemaAcceptsNamedAndLosslessValuesAsync(
            string payload, bool accepted)
        {
            UANodeSet source = OptionSetSource("i=12755", -1, false);
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            using JsonDocument document = Apply(mapping, /*lang=json,strict*/ """
                {"properties":{"Flags":{"uav:mapToType":"nsu=https://models.example.com/pump;i=3002"}}}
                """);
            using var value = JsonDocument.Parse(payload);
            Assert.That(MatchesSchema(document.RootElement.GetProperty("properties").GetProperty("Flags"),
                value.RootElement), Is.EqualTo(accepted));
        }

        /// <summary>
        /// Resolves abstract OptionSet fields recursively and reports unavailable subtype schemas at their item path.
        /// </summary>
        [TestCase(-1, false, true, "i=12755")]
        [TestCase(-1, true, true, "i=12755")]
        [TestCase(1, false, true, "i=12755")]
        [TestCase(1, true, true, "i=12755")]
        [TestCase(-1, true, false, "i=12755")]
        [TestCase(1, true, false, "i=12755")]
        [TestCase(-1, true, true, "ns=1;i=3001")]
        [TestCase(1, true, true, "ns=1;i=3001")]
        public async Task AbstractOptionSetActionFieldsUseConcreteSubtypeSchemasAsync(
            int rank, bool knownSubtypes, bool allowSubtypes, string declaredType)
        {
            UANodeSet source = Source($$"""
                <UADataType NodeId="ns=1;i=3003" BrowseName="1:ChangeOfBitstring">
                  <References><Reference ReferenceType="i=45" IsForward="false">i=22</Reference></References>
                  <Definition Name="1:ChangeOfBitstring">
                    <Field Name="List-of-bitstring-values" DataType="{{declaredType}}"
                      ValueRank="{{rank}}" AllowSubTypes="{{allowSubtypes.ToString().ToLowerInvariant()}}" />
                  </Definition>
                </UADataType>
                <UADataType NodeId="ns=1;i=3004" BrowseName="1:EventParameters">
                  <References><Reference ReferenceType="i=45" IsForward="false">i=22</Reference></References>
                  <Definition Name="1:EventParameters">
                    <Field Name="Change-of-bitstring" DataType="ns=1;i=3003" />
                  </Definition>
                </UADataType>
                """);
            if (knownSubtypes)
            {
                source.Items = [.. source.Items!, .. OptionSetSource("i=12755", -1, false)
                    .Items!.OfType<UADataType>()];
            }
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            var diagnostics = new List<string>();
            using JsonDocument document = Apply(mapping, /*lang=json,strict*/ """
                {"actions":{"SetEventAlgorithm":{"input":{"type":"object","properties":{
                  "EventParameters":{"uav:mapToType":"nsu=https://models.example.com/pump;i=3004"}
                }}}}}
                """, diagnostics);
            JsonElement schema = document.RootElement.GetProperty("actions").GetProperty("SetEventAlgorithm")
                .GetProperty("input").GetProperty("properties").GetProperty("EventParameters")
                .GetProperty("properties").GetProperty("Change-of-bitstring")
                .GetProperty("properties").GetProperty("List-of-bitstring-values");
            const string pointer = "model#/actions/SetEventAlgorithm/input/properties/EventParameters/" +
                "properties/Change-of-bitstring/properties/List-of-bitstring-values";
            if (rank == 1)
            {
                schema = schema.GetProperty("items");
            }
            if (knownSubtypes && allowSubtypes)
            {
                Assert.That(diagnostics, Is.Empty);
                JsonElement alternatives = schema.GetProperty("oneOf");
                Assert.That(alternatives.GetArrayLength(), Is.EqualTo(3));
                Assert.That(alternatives[2].GetProperty("type").GetString(), Is.EqualTo("null"));
                foreach (JsonElement branch in alternatives.EnumerateArray().Take(2))
                {
                    Assert.That(branch.GetProperty("required")[0].GetString(),
                        Is.EqualTo("uav:optionSetNativeValue"));
                }
                Assert.That(alternatives.EnumerateArray().Take(2).Select(branch => branch
                    .GetProperty("properties").GetProperty("uav:optionSetNativeValue")
                    .GetProperty("properties").GetProperty("dataTypeId").GetProperty("const").GetString()),
                    Is.EquivalentTo([
                        "nsu=https://models.example.com/pump;i=3001",
                        "nsu=https://models.example.com/pump;i=3002"
                    ]));
                using var value = JsonDocument.Parse(/*lang=json,strict*/ """
                    {"Active":false,"uav:optionSetNativeValue":{
                      "dataTypeId":"nsu=https://models.example.com/pump;i=3002",
                      "value":"AA==","validBits":"AQ=="}}
                    """);
                Assert.That(MatchesSchema(schema, value.RootElement), Is.True,
                    "The concrete subtype discriminator must select exactly one schema branch.");
                using var unidentified = JsonDocument.Parse(/*lang=json,strict*/ """{"Active":false}""");
                Assert.That(MatchesSchema(schema, unidentified.RootElement), Is.False);
            }
            else
            {
                Assert.That(schema.TryGetProperty("type", out _), Is.False);
                Assert.That(diagnostics, Has.Some.Contains("Incomplete generic WoT schema")
                    .And.Contains(pointer + (rank == 1 ? "/items" : string.Empty)));
            }
        }

        /// <summary>
        /// Includes inherited bits and field labels and rejects names reserved for native mask preservation.
        /// </summary>
        [TestCase("Later", false)]
        [TestCase("uav:optionSetNativeValue", true)]
        public async Task StructuredOptionSetSubtypesRetainInheritedBitsAndLabelsAsync(string bitName, bool invalid)
        {
            UANodeSet source = OptionSetSource("i=12755", -1, false);
            UANodeSet child = Source($$"""
                <UADataType NodeId="ns=1;i=3002" BrowseName="1:DerivedFlags">
                  <References><Reference ReferenceType="i=45" IsForward="false">ns=1;i=3001</Reference></References>
                  <Definition Name="1:DerivedFlags" IsOptionSet="true">
                    <Field Name="{{bitName}}" Value="31">
                      <DisplayName>Later status</DisplayName>
                      <Description>The later status bit.</Description>
                    </Field>
                  </Definition>
                </UADataType>
                <UAVariable NodeId="ns=1;i=4001" BrowseName="OptionSetLength" DataType="i=7">
                  <References><Reference ReferenceType="i=46" IsForward="false">ns=1;i=3001</Reference></References>
                  <Value><UInt32 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">4</UInt32></Value>
                </UAVariable>
                """);
            source.Items = [.. source.Items!.Where(node => node.NodeId != "ns=1;i=3002"),
                .. child.Items!.Where(node => node is UADataType or UAVariable)];
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            const string json = /*lang=json,strict*/ """
                {"properties":{"Flags":{"uav:mapToType":"nsu=https://models.example.com/pump;i=3002"}}}
                """;
            if (invalid)
            {
                Assert.That(() => mapping.Apply(Encoding.UTF8.GetBytes(json), "model", []),
                    Throws.TypeOf<FormatException>().With.Message.Contains(bitName));
                return;
            }
            using JsonDocument document = Apply(mapping, json);
            JsonElement properties = document.RootElement.GetProperty("properties").GetProperty("Flags")
                .GetProperty("oneOf")[0].GetProperty("properties");
            Assert.That(properties.GetProperty("Active").GetProperty("type").GetString(), Is.EqualTo("boolean"));
            Assert.That(properties.GetProperty("Fault").GetProperty("type").GetString(), Is.EqualTo("boolean"));
            Assert.That(properties.GetProperty("Later").GetProperty("title").GetString(), Is.EqualTo("Later status"));
            Assert.That(properties.GetProperty("Later").GetProperty("description").GetString(),
                Is.EqualTo("The later status bit."));
            Assert.That(properties.GetProperty("uav:optionSetNativeValue").GetProperty("properties")
                .GetProperty("validBits").GetProperty("maxLength").GetInt64(), Is.EqualTo(8));
        }

        /// <summary>
        /// Inherits the fixed native byte length and records it in the readable definition.
        /// </summary>
        [TestCase(4u, false)]
        [TestCase(4u, true)]
        [TestCase(0u, false)]
        public async Task StructuredOptionSetLengthsAreInheritedAndValidatedAsync(uint length, bool overrideLength)
        {
            UANodeSet source = OptionSetSource("i=12755", -1, false);
            UANodeSet properties = Source($$"""
                <UAVariable NodeId="ns=1;i=4001" BrowseName="OptionSetLength" DataType="i=7">
                  <References><Reference ReferenceType="i=46" IsForward="false">ns=1;i=3001</Reference></References>
                  <Value><UInt32 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">{{length}}</UInt32></Value>
                </UAVariable>
                """);
            source.Items = [.. source.Items!, .. properties.Items!.OfType<UAVariable>()];
            if (overrideLength)
            {
                UANodeSet changed = Source("""
                    <UAVariable NodeId="ns=1;i=4002" BrowseName="OptionSetLength" DataType="i=7">
                      <References>
                        <Reference ReferenceType="i=46" IsForward="false">ns=1;i=3002</Reference>
                      </References>
                      <Value><UInt32 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">2</UInt32></Value>
                    </UAVariable>
                    """);
                source.Items = [.. source.Items, .. changed.Items!.OfType<UAVariable>()];
            }
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            const string json = /*lang=json,strict*/ """
                {"properties":{"Flags":{"uav:mapToType":"nsu=https://models.example.com/pump;i=3002"}}}
                """;
            if (length == 0 || overrideLength)
            {
                Assert.That(() => mapping.Apply(Encoding.UTF8.GetBytes(json), "model", []),
                    Throws.TypeOf<FormatException>().With.Message.Contains("OptionSetLength"));
                return;
            }
            using JsonDocument document = Apply(mapping, json);
            JsonElement raw = document.RootElement.GetProperty("properties").GetProperty("Flags")
                .GetProperty("oneOf")[0].GetProperty("properties").GetProperty("uav:optionSetNativeValue");
            Assert.That(raw.GetProperty("properties").GetProperty("value").GetProperty("maxLength").GetInt64(),
                Is.EqualTo(8));
            foreach (WotDocumentSetEntry entry in documents.Entries)
            {
                using var enriched = JsonDocument.Parse(mapping.Apply(entry.Document.Utf8Json,
                    entry.Href, []));
                if (enriched.RootElement.TryGetProperty("uav:dataTypeDefinitions", out JsonElement definitions))
                {
                    foreach (JsonElement definition in definitions.EnumerateArray())
                    {
                        Assert.That(definition.GetProperty("uav:optionSetLength").GetUInt32(), Is.EqualTo(4));
                    }
                }
            }
        }

        /// <summary>
        /// Keeps the complete unsigned storage domain for integer-backed OptionSets.
        /// </summary>
        [TestCase("i=3", "255")]
        [TestCase("i=7", "4294967295")]
        [TestCase("i=9", "18446744073709551615")]
        public async Task IntegerBackedOptionSetsKeepUnsignedBoundsAsync(string baseType, string maximum)
        {
            UANodeSet source = OptionSetSource(baseType, -1, false);
            source.Items = [.. source.Items!.Where(node => node.NodeId != "ns=1;i=3002")];
            source.Items.OfType<UAVariable>().Single().DataType = "ns=1;i=3001";
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            using WotDocumentSet documents = result.Value!;
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            Assert.That(documents.TryGetDocument(documents.RootHref, out WotDocument root), Is.True);
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            var diagnostics = new List<string>();
            using var enriched = JsonDocument.Parse(mapping.Apply(
                root.Utf8Json, "model", diagnostics));

            JsonElement schema = enriched.RootElement.GetProperty("properties").GetProperty("Flags");
            Assert.That(schema.GetProperty("type").GetString(), Is.EqualTo("integer"));
            Assert.That(schema.GetProperty("minimum").GetInt32(), Is.Zero);
            Assert.That(schema.GetProperty("maximum").GetRawText(), Is.EqualTo(maximum));
            Assert.That(diagnostics, Is.Empty);
        }

        /// <summary>
        /// Checks the ordinary object and null alternatives, including the lossless native mask member.
        /// </summary>
        private static void AssertStructuredOptionSetSchema(JsonElement schema)
        {
            JsonElement alternatives = schema.GetProperty("oneOf");
            Assert.That(alternatives.GetArrayLength(), Is.EqualTo(2));
            Assert.That(alternatives[1].GetProperty("type").GetString(), Is.EqualTo("null"));
            JsonElement body = alternatives[0];
            Assert.That(body.GetProperty("type").GetString(), Is.EqualTo("object"));
            Assert.That(body.GetProperty("additionalProperties").GetBoolean(), Is.False);
            Assert.That(body.TryGetProperty("required", out _), Is.False);
            JsonElement properties = body.GetProperty("properties");
            Assert.That(properties.GetProperty("Active").GetProperty("type").GetString(), Is.EqualTo("boolean"));
            Assert.That(properties.GetProperty("Fault").GetProperty("type").GetString(), Is.EqualTo("boolean"));
            JsonElement raw = properties.GetProperty("uav:optionSetNativeValue");
            Assert.That(raw.GetProperty("additionalProperties").GetBoolean(), Is.False);
            Assert.That(raw.GetProperty("required").EnumerateArray().Select(member => member.GetString()),
                Is.EqualTo(["dataTypeId", "value", "validBits"]));
            foreach (string member in (string[])["value", "validBits"])
            {
                JsonElement mask = raw.GetProperty("properties").GetProperty(member);
                Assert.That(mask.GetProperty("contentEncoding").GetString(), Is.EqualTo("base64"));
                Assert.That(mask.GetProperty("minLength").GetInt64(), Is.EqualTo(4));
                Assert.That(mask.GetProperty("maxLength").GetInt64(), Is.EqualTo(4));
            }
        }

        /// <summary>
        /// Checks every rank alternative without depending on schema member order.
        /// </summary>
        private static void AssertNoIntegerSchema(JsonElement schema)
        {
            if (schema.ValueKind == JsonValueKind.Object)
            {
                Assert.That(schema.TryGetProperty("type", out JsonElement type) && type.GetString() == "integer",
                    Is.False, schema.GetRawText());
                Assert.That(schema.TryGetProperty("minimum", out _), Is.False);
                Assert.That(schema.TryGetProperty("maximum", out _), Is.False);
                foreach (JsonProperty property in schema.EnumerateObject())
                {
                    AssertNoIntegerSchema(property.Value);
                }
            }
            else if (schema.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement element in schema.EnumerateArray())
                {
                    AssertNoIntegerSchema(element);
                }
            }
        }

        /// <summary>
        /// Models a companion OptionSet and a definition-less subtype used by a property.
        /// </summary>
        private static UANodeSet OptionSetSource(string baseType, int rank, bool includeCoreDefinition)
        {
            UANodeSet source = Source($$"""
                <UADataType NodeId="ns=1;i=3001" BrowseName="1:StatusFlags">
                  <References><Reference ReferenceType="i=45" IsForward="false">{{baseType}}</Reference></References>
                  <Definition Name="1:StatusFlags" IsOptionSet="true">
                    <Field Name="Active" Value="0" />
                    <Field Name="Fault" Value="7" />
                  </Definition>
                </UADataType>
                <UADataType NodeId="ns=1;i=3002" BrowseName="1:DerivedFlags">
                  <References><Reference ReferenceType="i=45" IsForward="false">ns=1;i=3001</Reference></References>
                </UADataType>
                <UAVariable NodeId="ns=1;i=10" BrowseName="1:Flags" DataType="ns=1;i=3002" ValueRank="{{rank}}">
                  <References>
                    <Reference ReferenceType="i=46" IsForward="false">ns=1;i=1</Reference>
                    <Reference ReferenceType="i=40">i=68</Reference>
                    <Reference ReferenceType="i=37">i=78</Reference>
                  </References>
                </UAVariable>
                """);
            if (includeCoreDefinition)
            {
                source.Items =
                [
                    .. source.Items!,
                    new UADataType
                    {
                        NodeId = "i=12755",
                        BrowseName = "OptionSet",
                        IsAbstract = true,
                        References =
                        [
                            new Reference { ReferenceType = "i=45", IsForward = false, Value = "i=22" }
                        ],
                        Definition = new Export.DataTypeDefinition
                        {
                            Name = "OptionSet",
                            Field =
                            [
                                new DataTypeField { Name = "Value", DataType = "i=15" },
                                new DataTypeField { Name = "ValidBits", DataType = "i=15" }
                            ]
                        }
                    }
                ];
            }
            return source;
        }
    }
}
