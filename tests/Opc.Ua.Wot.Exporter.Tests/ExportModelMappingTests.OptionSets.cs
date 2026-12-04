// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Export;

namespace Opc.Ua.Wot.Exporter.Tests
{
    public sealed partial class ExportModelMappingTests
    {
        /// <summary>
        /// Does not turn a structured OptionSet or its inherited definition into an integer bitmask.
        /// </summary>
        [TestCase(-1, false)]
        [TestCase(-1, true)]
        [TestCase(1, true)]
        [TestCase(2, true)]
        [TestCase(-2, true)]
        public async Task StructuredOptionSetsRetainNativeSchemasAndReportIncompleteValuesAsync(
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
            Assert.That(diagnostics, Has.Some.Contains("Incomplete generic WoT schema")
                .And.Contains("model#/properties/Flags")
                .And.Contains("structured OptionSet"));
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
