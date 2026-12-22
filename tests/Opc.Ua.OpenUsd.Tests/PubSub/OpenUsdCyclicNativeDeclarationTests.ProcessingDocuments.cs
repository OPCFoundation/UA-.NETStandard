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
                "ae2cf440101f16209033e82c35196edb05451e6a",
                "7c84d94d49b3fad11312734158e63504dab38e4f",
                "6ac67d40c38e63621d32f29c9f1a0d69c2d583da");
            Assert.That(() => Processing.Verify(edition, new DeclarationFixture().Select(),
                selection, descriptor, view, schema, source), Throws.Nothing);
        }

        /// <summary>
        /// Proves edition, byte and interpretation mismatches fail without falling back to another document.
        /// </summary>
        [TestCase("edition", "edition")]
        [TestCase("descriptorVersion", "selected view")]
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
                    selection = selection with { DescriptorVersion = "2" };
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
                    descriptor = Change(
                        descriptor, "\"versionid\": \"1\"", "\"versionid\": \"1\", \"versionid\": \"1\"");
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

        private static (Processing.Selection, Processing.Representation, Processing.Representation,
            Processing.Representation, Processing.Representation) ReadShaftDocuments()
        {
            string directory = Environment.GetEnvironmentVariable("OPCUA_OPENUSD_SHAFT_VECTORS")
                ?? throw new InvalidOperationException(
                    "OPCUA_OPENUSD_SHAFT_VECTORS must name the frozen archive folder.");
            const string root = "https://example.org/openusd/shaft/";
            var descriptor = new Processing.Representation(
                new Uri(root + "descriptorgroups/streams/descriptors/shaft-publication-1/versions/1"),
                Read("shaft-publication-1-descriptor.json"));
            var view = new Processing.Representation(new Uri(root + "views/shaft-publication-1/versions/1"),
                Read("shaft-publication-1-resolved.jsonld"));
            var schema = new Processing.Representation(new Uri(root + "shaft-publication-1-schema.json"),
                Read("shaft-publication-1-schema.json"));
            var source = new Processing.Representation(new Uri(root + "shaft-source-projected.jsonld"),
                Read("shaft-source-projected.jsonld"));
            var selection = new Processing.Selection(
                new DocumentPin(
                    descriptor.Location, "6c910e49c8695c02d1120797211edb0f26f5c0a64503e776a8f6ab9695244d07"),
                new DocumentPin(view.Location, "77d160257770774556a09471efe48bd95fd0899de3b781ba6e7704f5f171fa93"),
                new DocumentPin(schema.Location, "6ecbb3a14b66d552c234c06c1bed72202d51f6a251523e207c13a5a910ab92fa"),
                new DocumentPin(source.Location, "c2c3e75a1e5ca886fd8385e2e31da8d39f4625ade762a9e6505b65754eb625d5"),
                "shaft-publication-1", "1", "urn:example:openusd:shaft:shaft-publication-1", "1",
                "/properties/data", new ExpandedNodeId(60u, k_shaftNamespace),
                "urn:example:openusd:shaft:equipment", "#/properties/angle");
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
