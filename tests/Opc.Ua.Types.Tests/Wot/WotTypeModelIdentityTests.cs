// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Opc.Ua.Export;
using Opc.Ua.Wot;
using static Opc.Ua.Types.Tests.Wot.WotTypeModelTestInputs;

namespace Opc.Ua.Types.Tests.Wot
{
    [TestFixture]
    [Category("WoT")]
    [Parallelizable]
    public sealed class WotTypeModelIdentityTests
    {
        /// <summary>
        /// Checks the exact generated logical ID for each native identifier kind and escaped strings.
        /// </summary>
        [TestCase("i=0001001", "i=1001")]
        [TestCase("s=1001", "s=1001")]
        [TestCase("s=a:=/%2F\u00e9", "s=a%3A%3D%2F%252F%C3%A9")]
        [TestCase("s=a%2F", "s=a%252F")]
        [TestCase("s=a/", "s=a%2F")]
        [TestCase("g=01234567-89AB-CDEF-0123-456789ABCDEF", "g=01234567-89ab-cdef-0123-456789abcdef")]
        [TestCase("b=+/8=", "b=%2B%2F8%3D")]
        public void GeneratedTypeModelIdEncodesResolvedIdentifierValue(string identifier, string expected)
        {
            UANodeSet source = CreateNodeSet("ns=2;" + identifier);
            using WotDocument document = Convert(source);
            Assert.Multiple(() =>
            {
                Assert.That(document.Id, Is.EqualTo("urn:opcua:wot:model:urn%3Aexample%3Apump:" + expected));
                Assert.That(document.RootElement.GetProperty("uav:id").GetString(),
                    Does.StartWith("nsu=" + Pump + ";"));
                Assert.That(document.RootElement.GetProperty("version").GetProperty("model").GetString(),
                    Is.EqualTo("release A"));
            });
        }

        /// <summary>
        /// Selects the direct owner by resolved namespace, independently of model or namespace table order.
        /// </summary>
        [Test]
        public void NamespaceAndModelTableOrderDoNotChangeTypeIdentity()
        {
            UANodeSet normal = CreateNodeSet("ns=2;i=1001");
            UANodeSet reordered = CreateNodeSet("ns=1;i=1001");
            Array.Reverse(reordered.NamespaceUris!);
            Array.Reverse(reordered.Models!);
            UANodeSet otherType = CreateNodeSet("ns=1;i=1001");
            using WotDocument first = Convert(normal);
            using WotDocument second = Convert(reordered);
            using WotDocument other = Convert(otherType);
            Assert.Multiple(() =>
            {
                Assert.That(first.Id, Is.EqualTo("urn:opcua:wot:model:urn%3Aexample%3Apump:i=1001"));
                Assert.That(second.Id, Is.EqualTo(first.Id));
                Assert.That(other.Id, Is.EqualTo("urn:opcua:wot:model:urn%3Aexample%3Aother:i=1001"));
            });
        }

        /// <summary>
        /// Rejects dependency-only ownership and an ambiguous direct owner.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void MissingOrDuplicateDirectOwnersPreventTypeModelGeneration(bool duplicate)
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            source.Models = duplicate ? [.. source.Models!, new ModelTableEntry { ModelUri = Pump }]
                : [source.Models![0]];

            AssertNoModel(WotNodeSetConverter.FromNodeSetTypeModel(source),
                duplicate ? "More than one direct owning Model" : "No direct owning Model");
        }

        /// <summary>
        /// Requires a direct Model entry to derive identity from the source.
        /// </summary>
        [Test]
        public void NodeSetWithoutModelsCannotGenerateATypeModel()
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            source.Models = null;
            AssertNoModel(WotNodeSetConverter.FromNodeSetTypeModel(source), "No direct owning Model");
        }

        /// <summary>
        /// Leaves authored logical and revision values alone when re-emitting a converted type document.
        /// </summary>
        [Test]
        public void AuthoredLogicalIdentityAndVersionAreNotSubstituted()
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            using WotDocument generated = WotNodeSetConverter.FromNodeSet(source);
            JsonObject root = JsonNode.Parse(generated.Utf8Json.Span)!.AsObject();
            root["id"] = "urn:authored:other-identity";
            root["version"] = new JsonObject
            {
                ["model"] = "  authored model label  ",
                ["instance"] = "authored instance",
                ["vendor:tag"] = new JsonArray(4, "keep")
            };
            using var authored = WotDocument.Parse(WotTestData.Utf8(root.ToJsonString()));
            UANodeSet retained = WotNodeSetConverter.ToNodeSet(authored);
            using WotDocument output = Convert(retained);

            Assert.Multiple(() =>
            {
                Assert.That(output.Id, Is.EqualTo("urn:authored:other-identity"));
                Assert.That(output.RootElement.GetProperty("version").GetProperty("model").GetString(),
                    Is.EqualTo("  authored model label  "));
                Assert.That(output.RootElement.GetProperty("version").GetProperty("instance").GetString(),
                    Is.EqualTo("authored instance"));
                Assert.That(JsonNode.DeepEquals(
                    JsonNode.Parse(output.RootElement.GetProperty("version").GetProperty("vendor:tag").GetRawText()),
                    root["version"]!["vendor:tag"]), Is.True);
            });
        }

        /// <summary>
        /// Copies the first non-empty model attribute without trimming, parsing, or substituting a dependency.
        /// </summary>
        [TestCase("release A", "1.2.3", true, "release A")]
        [TestCase("  release A  ", "1.2.3", true, "  release A  ")]
        [TestCase(null, "1.2.3", true, "1.2.3")]
        [TestCase("", "1.2.3", true, "1.2.3")]
        [TestCase(null, null, true, "2026-01-01T00:00:00Z")]
        [TestCase("", "", true, "2026-01-01T00:00:00Z")]
        public void GeneratedVersionUsesTheFirstNonemptyOwningModelAttribute(
            string? version, string? modelVersion, bool dateSpecified, string expected)
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            ModelTableEntry owner = source.Models![1];
            owner.Version = version;
            owner.ModelVersion = modelVersion;
            owner.PublicationDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            owner.PublicationDateSpecified = dateSpecified;
            using WotDocument document = Convert(source);
            UANodeSet restored = WotNodeSetConverter.ToNodeSet(document);
            ModelTableEntry restoredOwner = Array.Find(restored.Models!, model => model.ModelUri == Pump)!;
            Assert.Multiple(() =>
            {
                Assert.That(document.RootElement.GetProperty("version").GetProperty("model").GetString(),
                    Is.EqualTo(expected));
                Assert.That(document.Id, Is.EqualTo("urn:opcua:wot:model:urn%3Aexample%3Apump:i=1001"));
                Assert.That(restoredOwner.Version, Is.EqualTo(version));
                Assert.That(restoredOwner.ModelVersion, Is.EqualTo(modelVersion));
                Assert.That(restoredOwner.PublicationDate, Is.EqualTo(owner.PublicationDate));
                Assert.That(restoredOwner.PublicationDateSpecified, Is.True);
            });
        }

        /// <summary>
        /// Preserves the original offset and fractional precision of an XML PublicationDate.
        /// </summary>
        [Test]
        public void PublicationDateFallbackPreservesTheOriginalOwningAttributeSpelling()
        {
            const string date = "2026-01-01T01:02:03.1200+01:00";
            WotConversionResult<WotDocument> result = WotNodeSetConverter.FromNodeSetTypeModel(
                ByteString.From(WotTestData.Utf8($$"""
                    <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                      <NamespaceUris><Uri>{{Pump}}</Uri></NamespaceUris>
                      <Models>
                        <Model ModelUri="{{Other}}" Version="unrelated">
                          <RequiredModel ModelUri="{{Pump}}" PublicationDate="2025-01-01T00:00:00Z"/>
                        </Model>
                        <Model ModelUri="{{Pump}}" Version="" ModelVersion="" PublicationDate="{{date}}"/>
                      </Models>
                      <UAObjectType NodeId="ns=1;i=1001" BrowseName="1:Device"/>
                    </UANodeSet>
                    """)));
            using WotDocument? document = result.Value;
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(document!.RootElement.GetProperty("version").GetProperty("model").GetString(),
                Is.EqualTo(date));
        }

        /// <summary>
        /// Reports missing owner metadata without substituting a dependency revision or an unspecified date.
        /// </summary>
        [TestCase(null)]
        [TestCase("")]
        public void MissingRevisionMetadataOmitsModelVersionAndReportsTheOwner(string? empty)
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            ModelTableEntry owner = source.Models![1];
            owner.Version = empty;
            owner.ModelVersion = empty;
            owner.PublicationDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            WotConversionResult<WotDocument> result = WotNodeSetConverter.FromNodeSetTypeModel(source);
            using WotDocument? document = result.Value;
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.Multiple(() =>
            {
                Assert.That(document!.RootElement.TryGetProperty("version", out _), Is.False);
                Assert.That(result.Diagnostics, Has.Some.Matches<WotDiagnostic>(diagnostic =>
                    diagnostic != null &&
                    diagnostic.Severity == WotDiagnosticSeverity.Warning &&
                    diagnostic.Location?.JsonPointer == "/version/model" &&
                    diagnostic.Message?.Contains(Pump, StringComparison.Ordinal) == true));
            });
        }

        /// <summary>
        /// Fills a missing model member without replacing the authored version object or logical ID.
        /// </summary>
        [Test]
        public void GeneratedModelVersionRetainsOtherAuthoredVersionMembers()
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            using WotDocument initial = WotNodeSetConverter.FromNodeSet(source);
            JsonObject root = JsonNode.Parse(initial.Utf8Json.Span)!.AsObject();
            root["id"] = "urn:authored:id";
            root["version"] = new JsonObject { ["instance"] = " original ", ["vendor:tag"] = new JsonObject() };
            using var authored = WotDocument.Parse(WotTestData.Utf8(root.ToJsonString()));
            UANodeSet retained = WotNodeSetConverter.ToNodeSet(authored);
            using WotDocument output = Convert(retained);
            Assert.Multiple(() =>
            {
                Assert.That(output.Id, Is.EqualTo("urn:authored:id"));
                Assert.That(output.RootElement.GetProperty("version").GetProperty("model").GetString(),
                    Is.EqualTo("release A"));
                Assert.That(output.RootElement.GetProperty("version").GetProperty("instance").GetString(),
                    Is.EqualTo(" original "));
                Assert.That(output.RootElement.GetProperty("version").GetProperty("vendor:tag").GetRawText(),
                    Is.EqualTo("{}"));
            });
        }

        /// <summary>
        /// Requires a resolved type identity instead of guessing from a namespace or a display name.
        /// </summary>
        [Test]
        public void UnresolvedNamespaceCannotProduceATypeModelIdentity()
        {
            AssertNoModel(WotNodeSetConverter.FromNodeSetTypeModel(CreateNodeSet("ns=3;i=1001")),
                "resolved portable NodeId");
        }

        /// <summary>
        /// Recovers the same legacy type only when its namespace has exactly one direct owner.
        /// </summary>
        [Test]
        public void SupplyingDirectOwnerRestoresLegacyTypeModelExport()
        {
            const string nodeId = "ns=2;i=1001";
            UANodeSet source = CreateNodeSet(nodeId);
            ModelTableEntry unrelated = source.Models![0];
            ModelTableEntry owner = source.Models[1];
            source.Models = null;
            AssertOwnershipFailure("No direct owning Model");
            source.Models = [unrelated];
            AssertOwnershipFailure("No direct owning Model");
            source.Models = [owner, new ModelTableEntry { ModelUri = Pump, Version = "alternate" }];
            AssertOwnershipFailure("More than one direct owning Model");

            source.Models = [owner];
            WotConversionResult<WotDocument> result = WotNodeSetConverter.FromNodeSetTypeModel(source);
            using WotDocument? document = result.Value;
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(result.Diagnostics, Has.None.Matches<WotDiagnostic>(diagnostic =>
                diagnostic?.Code == WotDiagnosticCode.InvalidTypeBinding));
            Assert.That(document!.Kind, Is.EqualTo(WotDocumentKind.ThingModel));
            Assert.That(document.Id, Is.EqualTo("urn:opcua:wot:model:urn%3Aexample%3Apump:i=1001"));
            Assert.That(document.RootElement.GetProperty("uav:id").GetString(), Is.EqualTo("nsu=" + Pump + ";i=1001"));
            Assert.That(document.RootElement.GetProperty("version").GetProperty("model").GetString(),
                Is.EqualTo("release A"));

            UANodeSet restored = WotNodeSetConverter.ToNodeSet(document);
            Assert.That(restored.Models, Has.Length.EqualTo(1));
            Assert.That(restored.Models![0].ModelUri, Is.EqualTo(Pump));
            Assert.That(restored.Models[0].Version, Is.EqualTo("release A"));
            Assert.That(restored.Models[0].ModelVersion, Is.EqualTo("1.2.3"));
            Assert.That(restored.Models[0].PublicationDateSpecified, Is.False);

            void AssertOwnershipFailure(string reason)
            {
                WotConversionResult<WotDocument> failure = WotNodeSetConverter.FromNodeSetTypeModel(source);
                AssertNoModel(failure, reason);
                Assert.That(failure.Diagnostics, Has.Some.Matches<WotDiagnostic>(diagnostic =>
                    diagnostic?.Severity == WotDiagnosticSeverity.Error &&
                    diagnostic.Code == WotDiagnosticCode.InvalidTypeBinding &&
                    diagnostic.Location?.JsonPointer == "/id" &&
                    diagnostic.Location.NodeId == nodeId &&
                    diagnostic.Message.Contains(Pump, StringComparison.Ordinal)));
            }
        }

        /// <summary>
        /// Moving a dependency with a matching URI cannot change the direct owner's identity or revision.
        /// </summary>
        [Test]
        public void RequiredModelOrderDoesNotSelectTheTypeRevision()
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            ModelTableEntry dependency = source.Models![0];
            dependency.RequiredModel =
            [
                new ModelTableEntry { ModelUri = Pump, Version = "old requirement" },
                new ModelTableEntry { ModelUri = "urn:example:drive", Version = "drive revision" }
            ];
            using WotDocument before = Convert(source);
            Array.Reverse(dependency.RequiredModel);
            using WotDocument after = Convert(source);
            Array.Reverse(source.Models);
            Array.Reverse(source.NamespaceUris!);
            source.Items![0].NodeId = "ns=1;i=1001";
            source.Items[0].BrowseName = "2:Device";
            using WotDocument reindexed = Convert(source);
            foreach (WotDocument document in new[] { before, after, reindexed })
            {
                Assert.That(document.Id, Is.EqualTo("urn:opcua:wot:model:urn%3Aexample%3Apump:i=1001"));
                Assert.That(document.RootElement.GetProperty("uav:id").GetString(),
                    Is.EqualTo("nsu=" + Pump + ";i=1001"));
                Assert.That(document.RootElement.GetProperty("version").GetProperty("model").GetString(),
                    Is.EqualTo("release A"));
            }
        }

        /// <summary>
        /// Keeps the authored version object separate from all three native revision attributes.
        /// </summary>
        [Test]
        public void AuthoredVersionPreservesIndependentNativeRevision()
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            ModelTableEntry owner = source.Models![1];
            owner.Version = "factory build 86";
            owner.ModelVersion = "8.6.4";
            var published = new DateTime(2031, 7, 14, 9, 8, 7, 345, DateTimeKind.Utc);
            owner.PublicationDate = published;
            owner.PublicationDateSpecified = true;
            using WotDocument initial = WotNodeSetConverter.FromNodeSet(source);
            JsonObject root = JsonNode.Parse(initial.Utf8Json.Span)!.AsObject();
            root["id"] = "urn:workshop:circulation";
            root["version"] = new JsonObject
            {
                ["model"] = "  pilot series  ",
                ["instance"] = "skid-29",
                ["vendor:track"] = new JsonObject { ["stages"] = new JsonArray("trial", 3) }
            };
            using var authored = WotDocument.Parse(WotTestData.Utf8(root.ToJsonString()));
            using WotDocument output = Convert(WotNodeSetConverter.ToNodeSet(authored));

            Assert.That(output.Id, Is.EqualTo("urn:workshop:circulation"));
            Assert.That(output.RootElement.GetProperty("uav:id").GetString(), Is.EqualTo("nsu=" + Pump + ";i=1001"));
            Assert.That(JsonNode.DeepEquals(
                JsonNode.Parse(output.RootElement.GetProperty("version").GetRawText()), root["version"]), Is.True);
            JsonElement native = output.RootElement.GetProperty("uav:nodes").GetProperty("models")[1];
            Assert.That(native.GetProperty("modelUri").GetString(), Is.EqualTo(Pump));
            Assert.That(native.GetProperty("version").GetString(), Is.EqualTo("factory build 86"));
            Assert.That(native.GetProperty("modelVersion").GetString(), Is.EqualTo("8.6.4"));
            Assert.That(native.GetProperty("publicationDate").GetString(), Is.EqualTo("2031-07-14T09:08:07.345Z"));

            UANodeSet restored = WotNodeSetConverter.ToNodeSet(output);
            ModelTableEntry[] owners = Array.FindAll(restored.Models!, model => model.ModelUri == Pump);
            Assert.That(owners, Has.Length.EqualTo(1));
            Assert.That(owners[0].Version, Is.EqualTo("factory build 86"));
            Assert.That(owners[0].ModelVersion, Is.EqualTo("8.6.4"));
            Assert.That(owners[0].PublicationDateSpecified, Is.True);
            Assert.That(owners[0].PublicationDate, Is.EqualTo(published));
            Assert.That(owners[0].PublicationDate.Kind, Is.EqualTo(DateTimeKind.Utc));
        }

        private static WotDocument Convert(UANodeSet source)
        {
            WotConversionResult<WotDocument> result =
                WotNodeSetConverter.FromNodeSetTypeModel(source);
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            return result.Value!;
        }

        private static void AssertNoModel(WotConversionResult<WotDocument> result, string message)
        {
            using WotDocument? document = result.Value;
            Assert.That(result.Success, Is.False);
            Assert.That(document, Is.Null);
            Assert.That(result.Diagnostics, Has.Some.Matches<WotDiagnostic>(diagnostic =>
                diagnostic is not null &&
                diagnostic.Code == WotDiagnosticCode.InvalidTypeBinding &&
                diagnostic.Location?.JsonPointer == "/id" &&
                diagnostic.Message?.Contains(message, StringComparison.Ordinal) == true));
        }
    }
}
