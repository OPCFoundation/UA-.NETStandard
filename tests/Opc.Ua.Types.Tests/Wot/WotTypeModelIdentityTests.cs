// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json.Nodes;
using NUnit.Framework;
using Opc.Ua.Export;
using Opc.Ua.Wot;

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
        /// Rejects dependency-only ownership and an ambiguous direct owner even with a legacy override.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void MissingOrDuplicateDirectOwnersPreventTypeModelGeneration(bool duplicate)
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            var fallback = new ModelTableEntry { ModelUri = Pump };
            source.Models = duplicate ? [.. source.Models!, fallback] : [source.Models![0]];

            AssertNoModel(WotNodeSetConverter.FromNodeSetTypeModel(source, legacyOwner: fallback),
                duplicate ? "More than one direct owning Model" : "No direct owning Model");
        }

        /// <summary>
        /// Uses explicitly supplied legacy ownership, never the first namespace or a modeled revision label.
        /// </summary>
        [Test]
        public void LegacyNodeSetRequiresAnExplicitMatchingOwner()
        {
            UANodeSet source = CreateNodeSet("ns=2;i=1001");
            source.Models = null;
            AssertNoModel(WotNodeSetConverter.FromNodeSetTypeModel(source), "No direct owning Model");
            AssertNoModel(WotNodeSetConverter.FromNodeSetTypeModel(source,
                legacyOwner: new ModelTableEntry { ModelUri = Other, Version = Pump }), "No direct owning Model");

            using WotDocument document = Convert(source, new ModelTableEntry { ModelUri = Pump });
            Assert.That(document.Id, Is.EqualTo("urn:opcua:wot:model:urn%3Aexample%3Apump:i=1001"));
            Assert.That(source.Models, Is.Null);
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
                    diagnostic != null && diagnostic.Severity == WotDiagnosticSeverity.Warning &&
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

        private static UANodeSet CreateNodeSet(string nodeId)
        {
            return new UANodeSet
            {
                NamespaceUris = [Other, Pump],
                Models =
                [
                    new ModelTableEntry
                    {
                        ModelUri = Other,
                        Version = "unrelated",
                        RequiredModel = [new ModelTableEntry { ModelUri = Pump, Version = "dependency" }]
                    },
                    new ModelTableEntry { ModelUri = Pump, Version = "release A", ModelVersion = "1.2.3" }
                ],
                Items = [new UAObjectType { NodeId = nodeId, BrowseName = "1:Device" }]
            };
        }

        private static WotDocument Convert(UANodeSet source, ModelTableEntry? legacyOwner = null)
        {
            WotConversionResult<WotDocument> result =
                WotNodeSetConverter.FromNodeSetTypeModel(source, legacyOwner: legacyOwner);
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            return result.Value!;
        }

        private static void AssertNoModel(WotConversionResult<WotDocument> result, string message)
        {
            using WotDocument? document = result.Value;
            Assert.That(result.Success, Is.False);
            Assert.That(document, Is.Null);
            Assert.That(result.Diagnostics, Has.Some.Matches<WotDiagnostic>(diagnostic =>
                diagnostic is not null && diagnostic.Code == WotDiagnosticCode.InvalidTypeBinding &&
                diagnostic.Location?.JsonPointer == "/id" &&
                diagnostic.Message?.Contains(message, StringComparison.Ordinal) == true));
        }

        private const string Other = "urn:example:other";
        private const string Pump = "urn:example:pump";
    }
}
