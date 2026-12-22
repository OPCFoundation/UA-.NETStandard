// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Export;
using Opc.Ua.Wot;

namespace Opc.Ua.Types.Tests.Wot
{
    [TestFixture]
    [Category("WoT")]
    [Parallelizable]
    public sealed class WotTypeModelDocumentSetTests
    {
        /// <summary>
        /// Keeps the verified export order and exact links while deriving metadata for each owned type.
        /// </summary>
        [Test]
        public async Task DistinctTypeModelsRetainExactInstanceReferencesInAssemblyOrderAsync()
        {
            UANodeSet source = CreateSource();
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetTypeModelDocumentsAsync(source, RootHref).ConfigureAwait(false);
            using WotDocumentSet? documents = result.Value;
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            WotDocumentSet set = documents!;
            WotDocumentSetEntry[] entries = set.Entries.ToArray()!;

            Assert.Multiple(() =>
            {
                Assert.That(entries.Select(entry => entry.Href), Is.EqualTo(s_documentHrefs));
                Assert.That(entries.Select(entry => entry.Document.Id),
                    Is.EqualTo(s_documentIds));
                Assert.That(ReadVersion(entries[0].Document), Is.EqualTo("release A"));
                Assert.That(ReadVersion(entries[1].Document), Is.EqualTo("2.0.0"));
                Assert.That(entries[2].Document.Kind, Is.EqualTo(WotDocumentKind.ThingDescription));
                Assert.That(entries[3].Document.Kind, Is.EqualTo(WotDocumentKind.ThingDescription));
                Assert.That(entries[2].Document.RootElement.TryGetProperty("version", out _), Is.False);
                Assert.That(entries[3].Document.RootElement.TryGetProperty("version", out _), Is.False);
                Assert.That(entries[0].Document.RootElement.GetProperty("uav:id").GetString(), Is.EqualTo(PumpType));
                Assert.That(entries[1].Document.RootElement.GetProperty("uav:id").GetString(), Is.EqualTo(OtherType));
                Assert.That(ReadLink(entries[2].Document, "ua:HasTypeDefinition"), Is.EqualTo(PumpType));
                Assert.That(ReadLink(entries[3].Document, "ua:HasTypeDefinition"), Is.EqualTo(OtherType));
                Assert.That(ReadLink(entries[3].Document, "uav:componentOf"), Is.EqualTo(entries[2].Href));
            });

            WotConversionResult<UANodeSet> reconstructed = await WotNodeSetConverter.ToNodeSetAsync(set)
                .ConfigureAwait(false);
            Assert.That(reconstructed.Success, Is.True, string.Join("; ", reconstructed.Diagnostics));
            NodeSetComparisonResult comparison =
                WotNodeSetConverter.ComparePreservedDocumentSet(source, reconstructed.Value!);
            Assert.That(comparison.AreEquivalent, Is.True, string.Join("; ", comparison.Differences));
        }

        /// <summary>
        /// Preserves authored claims and nested JSON even when another document generates its identity.
        /// </summary>
        [Test]
        public async Task AuthoredTypeClaimRemainsOpaqueInTheAssembledSetAsync()
        {
            UANodeSet source = CreateSource();
            SetAuthoredRoot(source, "urn:original:pump");
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetTypeModelDocumentsAsync(source, RootHref).ConfigureAwait(false);
            using WotDocumentSet? set = result.Value;
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            WotDocumentSetEntry[] entries = set!.Entries.ToArray()!;

            Assert.Multiple(() =>
            {
                Assert.That(entries.Select(entry => entry.Href), Is.EqualTo(s_documentHrefs));
                Assert.That(entries[0].Document.Id, Is.EqualTo("urn:original:pump"));
                Assert.That(ReadVersion(entries[0].Document), Is.EqualTo(" authored revision "));
                Assert.That(entries[0].Document.RootElement.GetProperty("version")
                    .GetProperty("vendor:revision").GetProperty("label").GetString(), Is.EqualTo("opaque"));
                Assert.That(entries[1].Document.Id, Is.EqualTo(OtherId));
                Assert.That(ReadLink(entries[2].Document, "ua:HasTypeDefinition"), Is.EqualTo(PumpType));
                Assert.That(ReadLink(entries[3].Document, "ua:HasTypeDefinition"), Is.EqualTo(OtherType));
            });
        }

        /// <summary>
        /// Rejects the entire set when an authored ID claims another distinct native type's generated ID.
        /// </summary>
        [Test]
        public async Task AuthoredClaimCollidingWithAnotherGeneratedTypeRejectsTheCompleteSetAsync()
        {
            UANodeSet source = CreateSource();
            SetAuthoredRoot(source, OtherId);
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetTypeModelDocumentsAsync(source, RootHref).ConfigureAwait(false);
            using WotDocumentSet? set = result.Value;

            Assert.Multiple(() =>
            {
                Assert.That(result.Success, Is.False);
                Assert.That(set, Is.Null);
                Assert.That(result.Diagnostics.Any(diagnostic =>
                    diagnostic.Severity == WotDiagnosticSeverity.Error &&
                    diagnostic.Location?.JsonPointer == "/id" &&
                    diagnostic.Location?.Reference == RootHref + "-device" &&
                    diagnostic.Message?.Contains(OtherId, StringComparison.Ordinal) == true &&
                    diagnostic.Message.Contains(PumpType, StringComparison.Ordinal) &&
                    diagnostic.Message.Contains(OtherType, StringComparison.Ordinal)), Is.True,
                    string.Join("; ", result.Diagnostics));
            });
        }

        /// <summary>
        /// Throws away all output rather than deriving a type from dependency-only or ambiguous owner data.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task MissingOrDuplicateTypeOwnerRefusesTheCompleteSetAsync(bool duplicate)
        {
            UANodeSet source = CreateSource();
            source.Models = duplicate ? [.. source.Models!, new ModelTableEntry { ModelUri = Other }]
                : [source.Models![1]];
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetTypeModelDocumentsAsync(source, RootHref).ConfigureAwait(false);
            using WotDocumentSet? set = result.Value;

            Assert.Multiple(() =>
            {
                Assert.That(result.Success, Is.False);
                Assert.That(set, Is.Null);
                Assert.That(result.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotDiagnosticCode.InvalidTypeBinding &&
                    diagnostic.Location?.JsonPointer == "/id" &&
                    diagnostic.Message?.Contains(Other, StringComparison.Ordinal) == true), Is.True,
                    string.Join("; ", result.Diagnostics));
            });
        }

        /// <summary>
        /// Records each legacy type from its own explicit owner, not another type's owner or a document label.
        /// </summary>
        [Test]
        public async Task LegacySetRequiresAnExplicitOwnerForEveryTypeNamespaceAsync()
        {
            UANodeSet source = CreateSource();
            source.Models = null;
            var pump = new ModelTableEntry { ModelUri = Pump, Version = "pump legacy" };
            var other = new ModelTableEntry { ModelUri = Other, Version = "other legacy" };
            WotConversionResult<WotDocumentSet> refused = await WotNodeSetConverter
                .FromNodeSetTypeModelDocumentsAsync(source, RootHref, legacyOwners: [pump]).ConfigureAwait(false);
            using WotDocumentSet? failed = refused.Value;
            Assert.That(refused.Success, Is.False);
            Assert.That(failed, Is.Null);

            WotConversionResult<WotDocumentSet> accepted = await WotNodeSetConverter
                .FromNodeSetTypeModelDocumentsAsync(source, RootHref, legacyOwners: [other, pump])
                .ConfigureAwait(false);
            using WotDocumentSet? set = accepted.Value;
            Assert.That(accepted.Success, Is.True, string.Join("; ", accepted.Diagnostics));
            Assert.Multiple(() =>
            {
                Assert.That(ReadVersion(set!.Entries[0].Document), Is.EqualTo("pump legacy"));
                Assert.That(ReadVersion(set.Entries[1].Document), Is.EqualTo("other legacy"));
            });
        }

        private static string? ReadVersion(WotDocument document)
        {
            return document.RootElement.GetProperty("version").GetProperty("model").GetString();
        }

        private static string? ReadLink(WotDocument document, string relation)
        {
            return document.RootElement.GetProperty("links").EnumerateArray()
                .Single(link => link.GetProperty("rel").GetString() == relation).GetProperty("href").GetString();
        }

        private static void SetAuthoredRoot(UANodeSet source, string id)
        {
            using var authored = WotDocument.Parse(WotTestData.Utf8($$$"""
                {
                  "@type":["tm:ThingModel","uav:objectType"],
                  "id":"{{{id}}}",
                  "version":{"model":" authored revision ","vendor:revision":{"label":"opaque"}}
                }
                """));
            var diagnostics = new List<WotDiagnostic>();
            WotJsonResidue.Replace(source, authored, new WotNodeSetConverterOptions(), diagnostics);
            Assert.That(diagnostics, Is.Empty);
        }

        private static UANodeSet CreateSource()
        {
            return new UANodeSet
            {
                NamespaceUris = [Other, Pump],
                Models =
                [
                    new ModelTableEntry { ModelUri = Other, ModelVersion = "2.0.0" },
                    new ModelTableEntry
                    {
                        ModelUri = Pump,
                        Version = "release A",
                        RequiredModel = [new ModelTableEntry { ModelUri = Other, Version = "dependency" }]
                    }
                ],
                Items =
                [
                    new UAObjectType { NodeId = "ns=2;i=1001", BrowseName = "2:Device" },
                    new UAObjectType { NodeId = "ns=1;i=1001", BrowseName = "1:Device" },
                    new UAObject
                    {
                        NodeId = "ns=2;i=2001",
                        BrowseName = "2:Pump",
                        References =
                        [
                            new Reference { ReferenceType = "i=40", Value = "ns=2;i=1001" },
                            new Reference { ReferenceType = "i=47", Value = "ns=1;i=2001" }
                        ]
                    },
                    new UAObject
                    {
                        NodeId = "ns=1;i=2001",
                        BrowseName = "1:Part",
                        ParentNodeId = "ns=2;i=2001",
                        References =
                        [
                            new Reference { ReferenceType = "i=40", Value = "ns=1;i=1001" },
                            new Reference { ReferenceType = "i=47", Value = "ns=2;i=2001", IsForward = false }
                        ]
                    }
                ]
            };
        }

        private const string RootHref = "main";
        private const string Other = "urn:example:other";
        private const string Pump = "urn:example:pump";
        private const string OtherType = "nsu=" + Other + ";i=1001";
        private const string PumpType = "nsu=" + Pump + ";i=1001";
        private const string OtherId = "urn:opcua:wot:model:urn%3Aexample%3Aother:i=1001";
        private static readonly string[] s_documentHrefs = ["main", "main-device", "main-pump", "main-pump-part"];
        private static readonly string?[] s_documentIds =
            ["urn:opcua:wot:model:urn%3Aexample%3Apump:i=1001", OtherId, null, null];
    }
}
