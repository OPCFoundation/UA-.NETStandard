// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Server.PubSub;
using DocumentPin = Opc.Ua.OpenUsd.Server.PubSub.OpenUsdCyclicProcessingDocuments.DocumentPin;
using Processing = Opc.Ua.OpenUsd.Server.PubSub.OpenUsdCyclicProcessingDocuments;

namespace Opc.Ua.OpenUsd.Tests.PubSub
{
    public sealed partial class OpenUsdCyclicNativeDeclarationTests
    {
        /// <summary>
        /// Verifies the original archive bytes against independent pins and the real native field fixture.
        /// </summary>
        [Test]
        [Explicit("Requires the approved frozen Binding archive. Set OPCUA_OPENUSD_SHAFT_VECTORS.")]
        public void CorrelatesTheExactArchivedShaftProcessingDocuments()
        {
            (Processing.Selection selection, Processing.Representation descriptor, Processing.Representation view,
                Processing.Representation schema, Processing.Representation source) = ReadShaftDocuments();
            var edition = new Processing.Edition(
                "c20a51ec2cac97f71e7024294e335587203e193f",
                "07c3c06a77b0f598d3cd5dcb1384350a64fc63f4",
                "96fc3388c62bf6d165a49ffda46b7a82fa46fe14",
                "71ff3feb715c1b4fec8ef2b7e647ae1fa4b13089",
                "81a8b5152624766aef56264dcdc5a570ca55c333",
                "b9a231e3d7018e64ddc4959694f7959f427dcd16");
            Assert.That(() => Processing.Verify(edition, new DeclarationFixture().Select(),
                selection, descriptor, view, schema, source), Throws.Nothing);
        }

        /// <summary>
        /// Proves edition, byte and interpretation mismatches fail without falling back to another document.
        /// </summary>
        [TestCase("edition", "edition")]
        [TestCase("descriptorVersion", "selected view")]
        [TestCase("descriptorBytes", "SHA-256")]
        [TestCase("ambiguousView", "selected view")]
        [TestCase("dataSchema", "selected view")]
        [TestCase("eventType", "exact cyclic")]
        [TestCase("stage", "field mapping")]
        [TestCase("thingVersion", "exact resolved TD")]
        [TestCase("location", "location or bytes")]
        [TestCase("bytes", "SHA-256")]
        [TestCase("missingSchema", "location or bytes")]
        [TestCase("duplicate", "duplicate")]
        [TestCase("wrongWriter", "writer")]
        [TestCase("wrongForm", "exact cyclic")]
        [TestCase("wrongSchema", "pinned payload schema")]
        [TestCase("wrongSource", "native declaration")]
        [TestCase("wrongField", "native declaration")]
        [TestCase("sourceBytes", "SHA-256")]
        [TestCase("sourceDigest", "pinned source")]
        [TestCase("sourceIdentity", "pinned source")]
        [TestCase("sourceAccess", "pinned source")]
        [TestCase("sourceNativeType", "pinned source")]
        [TestCase("sourceSceneType", "Scene literals")]
        [TestCase("viewSceneIsLive", "Scene literals")]
        [Explicit("Requires the approved frozen Binding archive. Set OPCUA_OPENUSD_SHAFT_VECTORS.")]
        public void RejectsMismatchedPinnedProcessingDocuments(string mismatch, string error)
        {
            (Processing.Selection selection, Processing.Representation descriptor, Processing.Representation view,
                Processing.Representation schema, Processing.Representation source) = ReadShaftDocuments();
            Processing.Edition edition = Processing.BindingEdition;
            switch (mismatch)
            {
                case "edition":
                    edition = edition with { Wot = "6d9d1af97816c60a9ddd0030afd70af4b8b42d20" };
                    break;
                case "descriptorVersion":
                    selection = selection with { DescribedBy = "https://example.org/descriptors/other/versions/2" };
                    break;
                case "descriptorBytes":
                    descriptor = Change(descriptor, "geometry", "Geometry");
                    break;
                case "ambiguousView":
                    descriptor = Change(descriptor, "\"publication\":", "\"another\":{},\"publication\":");
                    selection = selection with { Descriptor = Pin(descriptor) };
                    break;
                case "dataSchema":
                    selection = selection with { DataSchema = "https://example.org/other-schema.json" };
                    break;
                case "eventType":
                    selection = selection with { CloudEventType = "org.example.other" };
                    break;
                case "stage":
                    selection = selection with { Asset = selection.Asset! with { TargetStage = "urn:other" } };
                    break;
                case "thingVersion":
                    selection = selection with { ThingVersion = "2" };
                    break;
                case "location":
                    view = view with { Location = new Uri("urn:example:another-view") };
                    break;
                case "bytes":
                    view = Change(view, "\"readOnly\": true", "\"readOnly\": false");
                    break;
                case "missingSchema":
                    schema = default;
                    break;
                case "duplicate":
                    descriptor = Change(descriptor, "\"opcua\":", "\"opcua\":{},\"opcua\":");
                    selection = selection with { Descriptor = Pin(descriptor) };
                    break;
                case "wrongWriter":
                    descriptor = Change(descriptor, "\"opcuadatasetwriterid\": 1001", "\"opcuadatasetwriterid\": 1002");
                    selection = selection with { Descriptor = Pin(descriptor) };
                    break;
                case "wrongForm":
                    view = Change(view, "\"observeproperty\"", "\"subscribeevent\"");
                    selection = selection with { View = Pin(view) };
                    break;
                case "wrongSchema":
                    schema = Change(schema, "\"Angle\":", "\"Dial\":");
                    selection = selection with { Schema = Pin(schema) };
                    break;
                case "wrongSource":
                    view = Change(view, "\"sourceNode\": \"nsu=urn:example:openusd:shaft:;i=10\"",
                        "\"sourceNode\": \"nsu=urn:example:openusd:shaft:;i=11\"");
                    selection = selection with { View = Pin(view) };
                    break;
                case "wrongField":
                    view = Change(view, "10000000-0000-0000-0000-000000000001", "10000000-0000-0000-0000-000000000002");
                    selection = selection with { View = Pin(view) };
                    break;
                case "sourceBytes":
                    source = Change(source, "\"title\": \"ShaftEquipment\"", "\"title\": \"Changed\"");
                    break;
                case "sourceDigest":
                    source = Change(source, "\"title\": \"ShaftEquipment\"", "\"title\": \"Changed\"");
                    selection = selection with { Source = Pin(source) };
                    break;
                case "sourceIdentity":
                    selection = selection with { SourceThingId = "urn:example:other-source" };
                    break;
                case "sourceAccess":
                    SetSource("\"readOnly\": true", "\"readOnly\": false");
                    break;
                case "sourceNativeType":
                    SetSource("\"uav:dataTypeId\": \"i=11\"", "\"uav:dataTypeId\": \"i=10\"");
                    break;
                case "sourceSceneType":
                    SetSource("\"@value\": \"double\"", "\"@value\": \"float\"");
                    break;
                case "viewSceneIsLive":
                    view = Change(view, "\"@value\": true", "\"@value\": false");
                    selection = selection with { View = Pin(view) };
                    break;
            }
            Type exception = mismatch switch
            {
                "edition" => typeof(NotSupportedException),
                "duplicate" => typeof(JsonException),
                _ => typeof(InvalidOperationException)
            };
            Assert.That(() => Processing.Verify(edition, new DeclarationFixture().Select(),
                    selection, descriptor, view, schema, source),
                Throws.InstanceOf(exception).With.Message.Contains(error).IgnoreCase);

            void SetSource(string original, string replacement)
            {
                string digest = selection.Source.Sha256;
                source = Change(source, original, replacement);
                selection = selection with { Source = Pin(source) };
                view = Change(view, digest, selection.Source.Sha256);
                selection = selection with { View = Pin(view) };
            }
        }

        [Test]
        [Category("CTT-OU-WoTPubSub-Renderer-01")]
        public void RequiredAssetUsesOnlyTheExactNameOrAnUnambiguousSoleEntry()
        {
            const string entry = """
                {"url":"https://example.org/unit.usda","primpath":"/Unit",
                 "fieldmappings":[{"field":"/value","prim":"Drive"}]}
                """;
            using var target = JsonDocument.Parse("""
                {"pubsub:OriginServerUri":{"@id":"urn:plant"},
                 "pubsub:TargetStage":{"@id":"urn:stage"},
                 "pubsub:TargetPrimPath":{"@value":"/Unit/Drive"}}
                """);
            var selected = new Processing.AssetSelection(
                "unit", new Uri("https://example.org/unit.usda"), "urn:plant", "urn:stage", "/Unit/Drive");
            using var sole = JsonDocument.Parse("{\"unit\":" + entry + "}");
            Processing.VerifyAsset(sole.RootElement, selected with { Name = null }, "value", target.RootElement);
            Assert.That(() => Processing.VerifyAsset(
                sole.RootElement, selected with { Name = "Unit" }, "value", target.RootElement),
                Throws.InvalidOperationException.With.Message.Contains("required USD asset"));
            foreach (string map in new[]
            {
                "{\"unit\":" + entry + ",\"second\":{}}",
                "{\"second\":{},\"unit\":" + entry + "}"
            })
            {
                using var multiple = JsonDocument.Parse(map);
                Processing.VerifyAsset(multiple.RootElement, selected, "value", target.RootElement);
                Assert.That(() => Processing.VerifyAsset(
                    multiple.RootElement, selected with { Name = null }, "value", target.RootElement),
                    Throws.InvalidOperationException.With.Message.Contains("ambiguous"));
            }
            using var mismatched = JsonDocument.Parse(sole.RootElement.GetRawText()
                .Replace("Drive", "Elsewhere", StringComparison.Ordinal));
            Assert.That(() => Processing.VerifyAsset(mismatched.RootElement, selected, "value", target.RootElement),
                Throws.InvalidOperationException.With.Message.Contains("field mapping"));
            using var relative = JsonDocument.Parse(sole.RootElement.GetRawText()
                .Replace("https://example.org/", "./", StringComparison.Ordinal));
            Assert.That(() => Processing.VerifyAsset(relative.RootElement, selected, "value", target.RootElement),
                Throws.InvalidOperationException.With.Message.Contains("required USD asset"));
        }

        private static (Processing.Selection, Processing.Representation, Processing.Representation,
            Processing.Representation, Processing.Representation) ReadShaftDocuments()
        {
            string directory = Environment.GetEnvironmentVariable("OPCUA_OPENUSD_SHAFT_VECTORS")
                ?? throw new InvalidOperationException(
                    "OPCUA_OPENUSD_SHAFT_VECTORS must name the frozen archive folder.");
            const string root = "https://example.org/openusd/shaft/";
            var descriptor = new Processing.Representation(
                new Uri(root + "descriptors/shaft-publication-1/versions/1"),
                Read("shaft-publication-1-descriptor.json"));
            var view = new Processing.Representation(new Uri(root + "views/shaft-publication-1/versions/1"),
                Read("shaft-publication-1-resolved.jsonld"));
            var schema = new Processing.Representation(new Uri(root + "shaft-publication-1-schema.json"),
                Read("shaft-publication-1-schema.json"));
            var source = new Processing.Representation(new Uri(root + "shaft-source-projected.jsonld"),
                Read("shaft-source-projected.jsonld"));
            var selection = new Processing.Selection(
                new DocumentPin(
                    descriptor.Location, "dfbcaa1d29d717066b818531dcb7e70eff6a00635ca23adfcdf158991f51663e"),
                new DocumentPin(view.Location, "b8f9b9cb5fd7ab72cc5cfd756136df7372af3f553df8db2db0b920e4171ece16"),
                new DocumentPin(schema.Location, "6ecbb3a14b66d552c234c06c1bed72202d51f6a251523e207c13a5a910ab92fa"),
                new DocumentPin(source.Location, "0415e27735a2bac581dd276a9e2e0dd12be529e186699f8a3dfd7f965f5c92cb"),
                root + "descriptors/shaft-publication-1/versions/1", root + "shaft-publication-1-schema.json",
                "org.example.openusd.AngleSample.v1", "urn:example:openusd:shaft:shaft-publication-1", "1",
                "/properties/data", new ExpandedNodeId(60u, k_shaftNamespace),
                "urn:example:openusd:shaft:equipment", "#/properties/angle",
                new Processing.AssetSelection("geometry", new Uri(root + "Shaft.usda"),
                    "urn:example:openusd:publisher", "urn:example:openusd:shaft:stage", "/Machine/Shaft"));
            return (selection, descriptor, view, schema, source);

            ByteString Read(string file) => ByteString.From(File.ReadAllBytes(Path.Combine(directory, file)));
        }

        private static Processing.Representation Change(
            Processing.Representation representation, string oldValue, string newValue)
        {
            string original = Encoding.UTF8.GetString(representation.Bytes.ToArray());
            string modified = original.Replace(oldValue, newValue, StringComparison.Ordinal);
            Assert.That(modified, Is.Not.EqualTo(original));
            return representation with { Bytes = ByteString.From(Encoding.UTF8.GetBytes(modified)) };
        }

        private static DocumentPin Pin(Processing.Representation representation)
        {
            return new DocumentPin(representation.Location,
                CoreUtils.ToHexString(SHA256.HashData(representation.Bytes.ToArray())).ToLowerInvariant());
        }
    }
}
