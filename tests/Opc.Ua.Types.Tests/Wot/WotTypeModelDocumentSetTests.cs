// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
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
        /// Refuses to generate standalone type documents without source Model entries.
        /// </summary>
        [Test]
        public async Task TypeModelSetWithoutModelsIsRejectedAsync()
        {
            UANodeSet source = CreateSource();
            source.Models = null;
            WotConversionResult<WotDocumentSet> refused = await WotNodeSetConverter
                .FromNodeSetTypeModelDocumentsAsync(source, RootHref).ConfigureAwait(false);
            using WotDocumentSet? failed = refused.Value;
            Assert.That(refused.Success, Is.False);
            Assert.That(failed, Is.Null);

            Assert.That(refused.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.InvalidTypeBinding &&
                diagnostic.Message?.Contains("No direct owning Model", StringComparison.Ordinal) == true), Is.True);
        }

        /// <summary>
        /// Exercises the set assembler with two independently authored IDs, not a generated second ID.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task TwoAuthoredClaimsOnOneIdRejectTheCompleteSetAsync(bool reverse)
        {
            const string pumpClaim = "urn:workshop:drive";
            const string otherClaim = "urn:workshop:Drive";
            UANodeSet source = CreateSource();
            source.Items = [source.Items![0], source.Items[1]];
            if (reverse)
            {
                Array.Reverse(source.Items);
            }
            WotConversionResult<WotDocumentSet> generated = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, RootHref).ConfigureAwait(false);
            using WotDocumentSet? templates = generated.Value;
            Assert.That(generated.Success, Is.True, string.Join("; ", generated.Diagnostics));
            Assert.That(templates!.Entries.Count, Is.EqualTo(2));

            WotConversionResult<WotDocumentSet> distinct = await AssembleAsync(otherClaim).ConfigureAwait(false);
            using WotDocumentSet? accepted = distinct.Value;
            Assert.That(distinct.Success, Is.True, string.Join("; ", distinct.Diagnostics));
            Assert.That(accepted!.Entries.Count, Is.EqualTo(2));
            WotDocument pump = accepted.Entries[reverse ? 1 : 0].Document;
            WotDocument other = accepted.Entries[reverse ? 0 : 1].Document;
            Assert.That(pump.Id, Is.EqualTo(pumpClaim));
            Assert.That(pump.RootElement.GetProperty("uav:id").GetString(), Is.EqualTo(PumpType));
            Assert.That(ReadVersion(pump), Is.EqualTo("hydraulic"));
            Assert.That(other.Id, Is.EqualTo(otherClaim));
            Assert.That(other.RootElement.GetProperty("uav:id").GetString(), Is.EqualTo(OtherType));
            Assert.That(ReadVersion(other), Is.EqualTo("electric"));

            WotConversionResult<WotDocumentSet> conflict = await AssembleAsync(pumpClaim).ConfigureAwait(false);
            using WotDocumentSet? rejected = conflict.Value;
            Assert.That(conflict.Success, Is.False);
            Assert.That(rejected, Is.Null);
            Assert.That(conflict.Diagnostics, Has.Some.Matches<WotDiagnostic>(diagnostic =>
                diagnostic?.Severity == WotDiagnosticSeverity.Error &&
                diagnostic.Code == WotDiagnosticCode.ValidationError &&
                diagnostic.Location?.JsonPointer == "/id" &&
                diagnostic.Location.Reference == RootHref + "-device" &&
                diagnostic.Location.NodeId == (reverse ? PumpType : OtherType) &&
                diagnostic.Message.Contains(pumpClaim, StringComparison.Ordinal) &&
                diagnostic.Message.Contains(PumpType, StringComparison.Ordinal) &&
                diagnostic.Message.Contains(OtherType, StringComparison.Ordinal)),
                string.Join("; ", conflict.Diagnostics));

            async Task<WotConversionResult<WotDocumentSet>> AssembleAsync(string otherId)
            {
                using var authored = new WotDocumentSet(RootHref,
                [
                    WithClaim(templates.Entries[0], reverse ? otherId : pumpClaim, reverse ? "electric" : "hydraulic"),
                    WithClaim(templates.Entries[1], reverse ? pumpClaim : otherId, reverse ? "hydraulic" : "electric")
                ]);
                WotConversionResult<UANodeSet> imported = await WotNodeSetConverter.ToNodeSetAsync(authored)
                    .ConfigureAwait(false);
                Assert.That(imported.Success, Is.True, string.Join("; ", imported.Diagnostics));
                NodeSetComparisonResult comparison =
                    WotNodeSetConverter.ComparePreservedDocumentSet(source, imported.Value!);
                Assert.That(comparison.AreEquivalent, Is.True, string.Join("; ", comparison.Differences));

                // Public export assigns all header residue to partition zero. Enter the real assembly
                // step with both verified documents so neither claim is lost before conflict checking.
                const string method = "AssembleTypeModelDocuments";
                MethodInfo assemble = typeof(WotNodeSetConverter).GetMethod(method,
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                    ?? throw new MissingMethodException(nameof(WotNodeSetConverter), method);
                return (WotConversionResult<WotDocumentSet>)assemble.Invoke(null,
                [
                    imported.Value, authored, new WotNodeSetConverterOptions(),
                    new List<WotDiagnostic>(), System.Threading.CancellationToken.None
                ])!;
            }

            static WotDocumentSetEntry WithClaim(WotDocumentSetEntry entry, string id, string revision)
            {
                JsonObject root = System.Text.Json.Nodes.JsonNode.Parse(entry.Document.Utf8Json.Span)!.AsObject();
                root["id"] = id;
                root["version"] = new System.Text.Json.Nodes.JsonObject { ["model"] = revision };
                return new WotDocumentSetEntry(entry.Href, WotDocument.Parse(WotTestData.Utf8(root.ToJsonString())));
            }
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
