// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Export;

namespace Opc.Ua.Wot.Exporter.Tests
{
    public sealed partial class ExportModelMappingTests
    {
        /// <summary>
        /// Replaces the converter's abstract native shape without discarding authored bit constraints.
        /// </summary>
        [TestCase(-1)]
        [TestCase(1)]
        public async Task AbstractOptionSetConverterShapeAcceptsProjectedPayloadsAsync(int rank)
        {
            UANodeSet source = OptionSetSource("i=12755", rank, true);
            source.Items!.OfType<UAVariable>().Single().DataType = "i=12755";
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            Assert.That(documents.TryGetDocument(documents.RootHref, out WotDocument root), Is.True);
            JsonObject authored = JsonNode.Parse(root.Utf8Json.Span)!.AsObject();
            JsonObject leaf = authored["properties"]!["Flags"]!.AsObject();
            if (rank == 1)
            {
                leaf = leaf["items"]!.AsObject();
            }
            leaf["properties"]!["Active"] = new JsonObject { ["const"] = false };
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            using var enriched = JsonDocument.Parse(mapping.Apply(
                Encoding.UTF8.GetBytes(authored.ToJsonString()), "model", []));
            JsonElement schema = enriched.RootElement.GetProperty("properties").GetProperty("Flags");
            if (rank == 1)
            {
                schema = schema.GetProperty("items");
            }
            using var empty = JsonDocument.Parse("null");
            using var accepted = JsonDocument.Parse(/*lang=json,strict*/ """
                {"Active":false,"uav:optionSetNativeValue":{
                  "dataTypeId":"nsu=https://models.example.com/pump;i=3002","value":"AA==","validBits":"AQ=="}}
                """);
            using var rejected = JsonDocument.Parse(accepted.RootElement.GetRawText().Replace(
                "\"Active\":false", "\"Active\":true", StringComparison.Ordinal));
            Assert.That(MatchesSchema(schema, empty.RootElement), Is.True);
            Assert.That(MatchesSchema(schema, accepted.RootElement), Is.True);
            Assert.That(MatchesSchema(schema, rejected.RootElement), Is.False);
        }

        /// <summary>
        /// Retains Structure field subtype policies when visiting converter and previously enriched schemas.
        /// </summary>
        [TestCase(false, -1)]
        [TestCase(true, -1)]
        [TestCase(false, 1)]
        [TestCase(true, 1)]
        [TestCase(false, 2)]
        [TestCase(true, 2)]
        public async Task OptionSetStructureFieldPolicySurvivesRepeatedEnrichmentAsync(bool allowSubtypes, int rank)
        {
            UANodeSet source = OptionSetSource("i=12755", -1, false);
            source.Items!.OfType<UADataType>().Single(node => node.NodeId == "ns=1;i=3002").Definition =
                new Export.DataTypeDefinition
                {
                    Name = "1:DerivedFlags",
                    IsOptionSet = true,
                    Field = [new DataTypeField { Name = "Later", Value = 6 }]
                };
            UANodeSet structure = Source($$"""
                <UADataType NodeId="ns=1;i=3003" BrowseName="1:Settings">
                  <References><Reference ReferenceType="i=45" IsForward="false">i=22</Reference></References>
                  <Definition Name="1:Settings">
                    <Field Name="Bits" DataType="ns=1;i=3001"
                      AllowSubTypes="{{allowSubtypes.ToString().ToLowerInvariant()}}" />
                  </Definition>
                </UADataType>
                """);
            source.Items = [.. source.Items!, .. structure.Items!.OfType<UADataType>()];
            source.Items.OfType<UAVariable>().Single().DataType = "ns=1;i=3003";
            source.Items.OfType<UAVariable>().Single().ValueRank = rank;
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            Assert.That(documents.TryGetDocument(documents.RootHref, out WotDocument root), Is.True);
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            ReadOnlyMemory<byte> json = root.Utf8Json;
            using var derived = JsonDocument.Parse(/*lang=json,strict*/ """
                {"Later":true,"uav:optionSetNativeValue":{
                  "dataTypeId":"nsu=https://models.example.com/pump;i=3002","value":"QA==","validBits":"QA=="}}
                """);
            using var forbiddenIdentity = JsonDocument.Parse(/*lang=json,strict*/ """
                {"Active":true,"uav:optionSetNativeValue":{
                  "dataTypeId":"nsu=https://models.example.com/pump;i=3002","value":"AQ==","validBits":"AQ=="}}
                """);
            using var unrelated = JsonDocument.Parse(forbiddenIdentity.RootElement.GetRawText().Replace(
                ";i=3002", ";i=9999", StringComparison.Ordinal));
            string prefix = new string('[', Math.Max(rank, 0)) + "{\"Bits\":";
            string suffix = "}" + new string(']', Math.Max(rank, 0));
            using var derivedValue = JsonDocument.Parse(prefix + derived.RootElement.GetRawText() + suffix);
            using var forbiddenValue = JsonDocument.Parse(prefix + forbiddenIdentity.RootElement.GetRawText() + suffix);
            using var unrelatedValue = JsonDocument.Parse(prefix + unrelated.RootElement.GetRawText() + suffix);
            for (int pass = 0; pass < 2; pass++)
            {
                json = mapping.Apply(json, "model", []);
                using var enriched = JsonDocument.Parse(json);
                JsonElement schema = enriched.RootElement.GetProperty("properties").GetProperty("Flags");
                Assert.That(MatchesSchema(schema, derivedValue.RootElement), Is.EqualTo(allowSubtypes), $"Pass {pass}");
                Assert.That(MatchesSchema(schema, forbiddenValue.RootElement), Is.EqualTo(allowSubtypes),
                    $"Pass {pass}");
                Assert.That(MatchesSchema(schema, unrelatedValue.RootElement), Is.False, $"Pass {pass}");
            }
        }

        /// <summary>
        /// Keeps scalar and array alternatives disjoint while retaining authored scalar bit constraints.
        /// </summary>
        [TestCase(-3)]
        [TestCase(-2)]
        public async Task OptionSetScalarOrArraySchemasKeepExclusiveBranchesAsync(int rank)
        {
            UANodeSet source = OptionSetSource("i=12755", rank, true);
            source.Items!.OfType<UAVariable>().Single().DataType = "i=12755";
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            Assert.That(documents.TryGetDocument(documents.RootHref, out WotDocument root), Is.True);
            JsonObject authored = JsonNode.Parse(root.Utf8Json.Span)!.AsObject();
            JsonObject scalar = authored["properties"]!["Flags"]!["oneOf"]!.AsArray()
                .OfType<JsonObject>().Single(branch => branch["type"]?.GetValue<string>() == "object");
            scalar["properties"]!["Active"] = new JsonObject { ["const"] = false };
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            ReadOnlyMemory<byte> json = Encoding.UTF8.GetBytes(authored.ToJsonString());
            using var emptyArray = JsonDocument.Parse("[]");
            using var nullValue = JsonDocument.Parse("null");
            using var acceptedScalar = JsonDocument.Parse(/*lang=json,strict*/ """
                {"Active":false,"uav:optionSetNativeValue":{
                  "dataTypeId":"nsu=https://models.example.com/pump;i=3002","value":"AA==","validBits":"AQ=="}}
                """);
            using var rejectedScalar = JsonDocument.Parse(acceptedScalar.RootElement.GetRawText().Replace(
                "\"Active\":false", "\"Active\":true", StringComparison.Ordinal));
            using var acceptedArray = JsonDocument.Parse("[" + rejectedScalar.RootElement.GetRawText() + "]");
            for (int pass = 0; pass < 2; pass++)
            {
                json = mapping.Apply(json, "model", []);
                using var enriched = JsonDocument.Parse(json);
                JsonElement schema = enriched.RootElement.GetProperty("properties").GetProperty("Flags");
                Assert.That(MatchesSchema(schema, emptyArray.RootElement), Is.True, $"Pass {pass}");
                Assert.That(MatchesSchema(schema, nullValue.RootElement), Is.True, $"Pass {pass}");
                Assert.That(MatchesSchema(schema, acceptedScalar.RootElement), Is.True, $"Pass {pass}");
                Assert.That(MatchesSchema(schema, rejectedScalar.RootElement), Is.False, $"Pass {pass}");
                Assert.That(MatchesSchema(schema, acceptedArray.RootElement), Is.True, $"Pass {pass}");
            }
        }

        /// <summary>
        /// Validates decoded native byte lengths and base64 syntax independently for both masks.
        /// </summary>
        [TestCase("1", "AA==", "AQ==", true)]
        [TestCase("1", "AAA=", "AQ==", false)]
        [TestCase("1", "AA==", "AAAA", false)]
        [TestCase("1", "!!!!", "AQ==", false)]
        [TestCase("1", "AB==", "AQ==", false)]
        [TestCase("2", "AAA=", "AAA=", true)]
        [TestCase("2", "AA==", "AAA=", false)]
        [TestCase("2", "AAB=", "AAA=", false)]
        [TestCase("3", "AAAA", "AAAA", true)]
        [TestCase("3", "AAA=", "AAAA", false)]
        [TestCase("4", "AAAAAA==", "AAAAAA==", true)]
        [TestCase("4", "AAAAAAAA", "AAAAAA==", false)]
        [TestCase(" +4 ", "AAAAAA==", "AAAAAA==", true)]
        public async Task OptionSetNativeMasksEnforceByteLengthAsync(
            string length, string value, string validBits, bool accepted)
        {
            UANodeSet source = OptionSetSource("i=12755", -1, false);
            UANodeSet property = Source($$"""
                <UAVariable NodeId="ns=1;i=4001" BrowseName="OptionSetLength" DataType="i=7">
                  <References><Reference ReferenceType="i=46" IsForward="false">ns=1;i=3001</Reference></References>
                  <Value><UInt32 xmlns="http://opcfoundation.org/UA/2008/02/Types.xsd">{{length}}</UInt32></Value>
                </UAVariable>
                """);
            source.Items = [.. source.Items!, .. property.Items!.OfType<UAVariable>()];
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            using JsonDocument document = Apply(mapping, /*lang=json,strict*/ """
                {"properties":{"Flags":{"uav:mapToType":"nsu=https://models.example.com/pump;i=3002"}}}
                """);
            using var payload = JsonDocument.Parse($$$"""
                {"uav:optionSetNativeValue":{"dataTypeId":"nsu=https://models.example.com/pump;i=3002",
                  "value":"{{{value}}}","validBits":"{{{validBits}}}"}}
                """);
            Assert.That(MatchesSchema(document.RootElement.GetProperty("properties").GetProperty("Flags"),
                payload.RootElement), Is.EqualTo(accepted));
        }

        /// <summary>
        /// Rejects descendants that expand a concrete ancestor's implicit fixed mask length.
        /// </summary>
        [Test]
        public async Task OptionSetSubtypeCannotExpandImplicitAncestorLengthAsync()
        {
            UANodeSet source = OptionSetSource("i=12755", -1, false);
            source.Items!.OfType<UADataType>().Single(node => node.NodeId == "ns=1;i=3002").Definition =
                new Export.DataTypeDefinition
                {
                    Name = "1:DerivedFlags",
                    IsOptionSet = true,
                    Field = [new DataTypeField { Name = "Later", Value = 31 }]
                };
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            using WotDocumentSet documents = result.Value!;
            var mapping = new ExportModelMapping([source], new ExportMetadata(), false);
            mapping.AddDefinitions(documents);
            Assert.That(() => mapping.Apply(Encoding.UTF8.GetBytes(/*lang=json,strict*/ """
                {"properties":{"Flags":{"uav:mapToType":"nsu=https://models.example.com/pump;i=3002"}}}
                """), "model", []), Throws.TypeOf<FormatException>().With.Message.Contains("OptionSetLength"));
        }
    }
}
