// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Export;
using Opc.Ua.Wot;

namespace Opc.Ua.Types.Tests.Wot
{
    [TestFixture]
    [Category("WoT")]
    [Parallelizable]
    public sealed class WotVerifiedDocumentSetTests
    {
        /// <summary>
        /// Preserves the UaModeler extension wrapper through serialized source partitions.
        /// </summary>
        [Test]
        public async Task UaModelerExtensionSurvivesSerializedPartitionsAsync()
        {
            const string xml = """
                <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd"
                  xmlns:ua="http://unifiedautomation.com/Configuration/NodeSet.xsd">
                  <NamespaceUris><Uri>http://opcfoundation.org/UA/CommercialKitchenEquipment/</Uri></NamespaceUris>
                  <Extensions>
                    <Extension>
                      <ua:ModelInfo Tool="UaModeler" Hash="G73j02r2kSZoz6ijhdZfEQ==" Version="1.6.5" />
                    </Extension>
                  </Extensions>
                  <UAObjectType NodeId="ns=1;i=1001" BrowseName="1:KitchenDeviceType">
                    <DisplayName>KitchenDeviceType</DisplayName>
                    <References><Reference ReferenceType="i=45" IsForward="false">i=58</Reference></References>
                  </UAObjectType>
                </UANodeSet>
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            UANodeSet source = UANodeSet.Read(stream)!;

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet documents = result.Value!;
            using WotDocumentSet reloaded = Reload(documents);
            await AssertEquivalentAsync(source, reloaded, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        /// <summary>
        /// Ignores residue-only extensions without changing authored container presence.
        /// </summary>
        [Test]
        public void PreservedComparisonIgnoresResidueAndRetainsExtensionContainerPresence()
        {
            const string vocabularyNamespace = "http://opcfoundation.org/UA/WoT-Binding/";
            var extensionDocument = new System.Xml.XmlDocument { XmlResolver = null };
            System.Xml.XmlElement residue = extensionDocument.CreateElement(
                "uav", "WoTJsonResidue", vocabularyNamespace);
            var reconstructed = new UANodeSet { Extensions = [residue] };

            var absentComparison = WotNodeSetConverter.ComparePreservedDocumentSet(new UANodeSet(), reconstructed);
            Assert.That(
                absentComparison.AreEquivalent,
                Is.True,
                string.Join("; ", absentComparison.Differences));

            var explicitlyEmpty = new UANodeSet { Extensions = [] };
            var emptyComparison = WotNodeSetConverter.ComparePreservedDocumentSet(explicitlyEmpty, reconstructed);
            Assert.That(
                emptyComparison.AreEquivalent,
                Is.True,
                string.Join("; ", emptyComparison.Differences));

            NodeSetComparisonResult missingContainerComparison = WotNodeSetConverter.ComparePreservedDocumentSet(
                new UANodeSet(), explicitlyEmpty);
            Assert.That(missingContainerComparison.AreEquivalent, Is.False);

            System.Xml.XmlElement authored = extensionDocument.CreateElement("authored", "urn:test");
            reconstructed.Extensions = [residue, authored];
            var authoredComparison = WotNodeSetConverter.ComparePreservedDocumentSet(new UANodeSet(), reconstructed);
            Assert.That(authoredComparison.AreEquivalent, Is.False);

            residue.SetAttribute("Version", "1.0");
            System.Xml.XmlElement retained = extensionDocument.CreateElement(
                "uav", "Member", vocabularyNamespace);
            retained.SetAttribute("Pointer", "/pump:note");
            residue.AppendChild(retained);
            var sourceWithResidue = new UANodeSet { Extensions = [residue] };
            System.Xml.XmlElement generated = extensionDocument.CreateElement(
                "uav", "WoTJsonResidue", vocabularyNamespace);
            generated.SetAttribute("Version", "1.0");
            reconstructed.Extensions = [residue, generated];
            Assert.That(
                WotNodeSetConverter.ComparePreservedDocumentSet(sourceWithResidue, reconstructed).AreEquivalent,
                Is.True);

            reconstructed.Extensions = [generated];
            Assert.That(
                WotNodeSetConverter.ComparePreservedDocumentSet(sourceWithResidue, reconstructed).AreEquivalent,
                Is.False);
        }

        /// <summary>
        /// Retains WoT metadata and single-argument constraints through verified document-set conversion.
        /// </summary>
        [Test]
        public async Task DocumentSetPreservesSourceResidueForSingleArgumentActionAsync()
        {
            const string json = """
                {
                  "@context":["https://www.w3.org/2022/wot/td/v1.1",
                    {"uav":"http://opcfoundation.org/UA/WoT-Binding/","pump":"urn:test:pump"}],
                  "@type":["Thing","uav:object"],
                  "title":"Pump","uav:browseName":"pump:Pump","uav:id":"nsu=urn:test:pump;i=5001",
                  "security":"nosec_sc","securityDefinitions":{"nosec_sc":{"scheme":"nosec"}},
                  "pump:note":"retained",
                  "actions":{"Reset":{"@type":"uav:method","uav:browseName":"pump:Reset",
                    "input":{"type":"number","uav:argumentLayout":"single","uav:mapToType":"i=11",
                      "minimum":3}}}
                }
                """;
            using var input = WotDocument.Parse(Encoding.UTF8.GetBytes(json));
            WotConversionResult<UANodeSet> imported =
                await WotNodeSetConverter.ToNodeSetResultAsync(input).ConfigureAwait(false);
            Assert.That(imported.Success, Is.True, Describe(imported));
            Assert.That(imported.Value!.Extensions, Is.Not.Empty);

            WotConversionResult<WotDocumentSet> exported =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(imported.Value, "model").ConfigureAwait(false);

            Assert.That(exported.Success, Is.True, Describe(exported));
            using WotDocumentSet documents = exported.Value!;
            JsonElement root = documents.Entries[0].Document.RootElement;
            Assert.That(root.GetProperty("pump:note").GetString(), Is.EqualTo("retained"));
            Assert.That(root.GetProperty("actions").GetProperty("Reset").GetProperty("input")
                .GetProperty("minimum").GetInt32(), Is.EqualTo(3));
        }

        /// <summary>
        /// Preserves the standard ConditionType and its explicit event field declarations.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task StandardConditionDataSurvivesSerializedPartitionsAsync(bool resolveEventTypes)
        {
            const string xml = """
                <UANodeSet xmlns="http://opcfoundation.org/UA/2011/03/UANodeSet.xsd">
                  <UAObjectType NodeId="i=2782" BrowseName="ConditionType" IsAbstract="true">
                    <DisplayName>ConditionType</DisplayName>
                    <References>
                      <Reference ReferenceType="i=46">i=9009</Reference>
                      <Reference ReferenceType="i=45" IsForward="false">i=2041</Reference>
                    </References>
                  </UAObjectType>
                  <UAVariable NodeId="i=9009" BrowseName="ConditionName" ParentNodeId="i=2782" DataType="i=12">
                    <DisplayName>ConditionName</DisplayName>
                    <References>
                      <Reference ReferenceType="i=46" IsForward="false">i=2782</Reference>
                      <Reference ReferenceType="i=40">i=68</Reference>
                      <Reference ReferenceType="i=37">i=78</Reference>
                    </References>
                  </UAVariable>
                </UANodeSet>
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            UANodeSet source = UANodeSet.Read(stream)!;
            var resolver = WotDocumentNodeResolver.FromNodeSets([source]);

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                    source, "model", nodeResolver: resolveEventTypes ? resolver : null)
                    .ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet documents = result.Value!;
            using WotDocumentSet reloaded = Reload(documents);
            await AssertEquivalentAsync(source, reloaded, new WotNodeSetConverterOptions(), resolver)
                .ConfigureAwait(false);

            JsonObject changed = JsonNode.Parse(documents.Entries[0].Document.Utf8Json.Span)!.AsObject();
            changed["data"]!["properties"]!["ConditionName"]!["type"] = "boolean";
            using var conflicting = WotDocument.Parse(Encoding.UTF8.GetBytes(changed.ToJsonString()));
            WotConversionResult<UANodeSet> rejected =
                await WotNodeSetConverter.ToNodeSetResultAsync(conflicting).ConfigureAwait(false);
            Assert.That(rejected.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.NativeProjectionConflict), Is.True, Describe(rejected));
        }

        /// <summary>
        /// Keeps nested instance declarations in their type model rather than exporting them as instance TDs.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task NestedDeclarationPropertiesRemainInTheirTypePartitionAsync(
            bool variableType,
            bool companionReference)
        {
            UANode root = variableType
                ? new UAVariableType { DataType = "i=24" }
                : new UAObjectType { IsAbstract = true };
            root.NodeId = "ns=2;i=93";
            root.BrowseName = "2:ServerCommunicationDeviceType";
            root.DisplayName = [new Export.LocalizedText { Value = "ServerCommunicationDeviceType" }];
            root.References =
            [
                new Reference
                {
                    ReferenceType = "i=45",
                    IsForward = false,
                    Value = variableType ? "i=62" : "i=58"
                }
            ];
            var source = new UANodeSet
            {
                NamespaceUris =
                [
                    "http://opcfoundation.org/UA/DI/",
                    "http://fdi-cooperation.com/OPCUA/FDI7/"
                ],
                Items =
                [
                    root,
                    new UAObject
                    {
                        NodeId = "ns=2;i=96",
                        BrowseName = "1:MethodSet",
                        ParentNodeId = root.NodeId,
                        DisplayName = [new Export.LocalizedText { Value = "MethodSet" }],
                        References =
                        [
                            new Reference
                            {
                                ReferenceType = companionReference ? "ns=2;i=9001" : "i=47",
                                IsForward = false,
                                Value = root.NodeId
                            },
                            new Reference { ReferenceType = "i=40", Value = "i=58" },
                            new Reference { ReferenceType = "i=37", Value = "i=80" }
                        ]
                    },
                    new UAVariable
                    {
                        NodeId = "ns=2;i=2220",
                        BrowseName = "2:ListOfCommunicationProfiles",
                        ParentNodeId = "ns=2;i=96",
                        DataType = "i=12",
                        ValueRank = 1,
                        DisplayName = [new Export.LocalizedText { Value = "ListOfCommunicationProfiles" }],
                        References =
                        [
                            new Reference { ReferenceType = "i=46", IsForward = false, Value = "ns=2;i=96" },
                            new Reference { ReferenceType = "i=40", Value = "i=68" },
                            new Reference { ReferenceType = "i=37", Value = "i=78" }
                        ]
                    }
                ]
            };

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries, Has.Count.EqualTo(1),
                "Instance declarations must remain in their owning type's source partition.");
            WotDocument document = set.Entries[0].Document;
            Assert.That(document.Kind, Is.EqualTo(WotDocumentKind.ThingModel));
            Assert.That(document.Properties.ContainsKey("ListOfCommunicationProfiles"), Is.False);
            Assert.That(document.TryGetNativeProjection(out JsonElement projection), Is.True);
            Assert.That(projection.GetProperty("nodes").GetArrayLength(), Is.EqualTo(3));
            await AssertEquivalentAsync(source, set, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks that colons in namespace-zero BrowseNames are not mistaken for unbound context prefixes.
        /// </summary>
        [TestCase("http://opcfoundation.org/UA/")]
        [TestCase("0:http://opcfoundation.org/UA/")]
        public async Task NamespaceZeroBrowseNamesWithColonsUseExplicitPortableNamesAsync(string browseName)
        {
            UANodeSet source = CreateReadableRoots();
            source.Items![0].BrowseName = browseName;

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries[0].Document.RootElement.GetProperty("uav:browseName").GetString(),
                Is.EqualTo("nsu=http://opcfoundation.org/UA/;http://opcfoundation.org/UA/"));
            await AssertEquivalentAsync(source, set, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks shared inverse names against their pinned identity and rejects changed reference claims.
        /// </summary>
        [TestCase("unchanged")]
        [TestCase("direction")]
        [TestCase("pin")]
        public async Task PinnedSharedInverseNamesRetainExactReferenceTypeAndDirectionAsync(string change)
        {
            UANodeSet source = CreateReadableRoots();
            source.Items![0].SymbolicName = "NativeAlpha";
            source.Items[0].References =
            [
                .. source.Items[0].References!,
                new Reference
                {
                    ReferenceType = "ns=1;i=4001",
                    IsForward = false,
                    Value = source.Items[1].NodeId
                }
            ];
            source.Items =
            [
                .. source.Items,
                new UAReferenceType
                {
                    NodeId = "ns=1;i=4001",
                    BrowseName = "1:HasAlpha",
                    InverseName = [new Export.LocalizedText { Value = "SharedOwner" }],
                    References = [new Reference { ReferenceType = "i=45", IsForward = false, Value = "i=32" }]
                },
                new UAReferenceType
                {
                    NodeId = "ns=1;i=4002",
                    BrowseName = "1:HasBeta",
                    InverseName = [new Export.LocalizedText { Value = "SharedOwner" }],
                    References = [new Reference { ReferenceType = "i=45", IsForward = false, Value = "i=32" }]
                }
            ];

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            if (change == "unchanged")
            {
                await AssertEquivalentAsync(source, set, new WotNodeSetConverterOptions()).ConfigureAwait(false);
                return;
            }
            JsonObject altered = JsonNode.Parse(set.Entries[0].Document.Utf8Json.Span)!.AsObject();
            JsonNode link = altered["links"]!.AsArray()
                .Single(candidate => candidate!["rel"]!.GetValue<string>() == "ns1:SharedOwner")!;
            link[change == "direction" ? "rel" : "uav:refId"] = change == "direction"
                ? "ns1:HasAlpha"
                : "nsu=urn:test:documents;i=4002";
            var entries = new List<WotDocumentSetEntry>();
            for (int index = 0; index < set.Entries.Count; index++)
            {
                WotDocument document = index == 0
                    ? WotDocument.Parse(Encoding.UTF8.GetBytes(altered.ToJsonString()))
                    : WotDocument.Parse(set.Entries[index].Document.Utf8Json);
                entries.Add(new WotDocumentSetEntry(set.Entries[index].Href, document));
            }
            using var changed = new WotDocumentSet(set.RootHref, entries.ToArrayOf());

            WotConversionResult<UANodeSet> restored =
                await WotNodeSetConverter.ToNodeSetAsync(changed).ConfigureAwait(false);

            Assert.That(restored.Success, Is.False);
            Assert.That(restored.Diagnostics.Any(
                diagnostic => diagnostic.Code == WotDiagnosticCode.NativeProjectionConflict), Is.True);
        }

        /// <summary>
        /// Checks that a readable derived structure resolves its native base without taking ownership of it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task StructureResolvesNativeBaseAndRetainsSourceFieldOwnershipAsync(bool completePrefix)
        {
            UANodeSet source = CreateReadableRoots();
            source.Items =
            [
                new UADataType
                {
                    NodeId = "ns=1;i=3001",
                    BrowseName = "1:BaseRecord",
                    DisplayName = [new Export.LocalizedText { Value = "BaseRecord" }],
                    SymbolicName = "RetainedBase",
                    References = [new Reference { ReferenceType = "i=45", IsForward = false, Value = "i=22" }],
                    Definition = new Export.DataTypeDefinition
                    {
                        Name = "1:BaseRecord",
                        Field = [new DataTypeField { Name = "Label", DataType = "i=12" }]
                    }
                },
                new UADataType
                {
                    NodeId = "ns=1;i=3002",
                    BrowseName = "1:DerivedRecord",
                    DisplayName = [new Export.LocalizedText { Value = "DerivedRecord" }],
                    References =
                    [
                        new Reference { ReferenceType = "i=45", IsForward = false, Value = "ns=1;i=3001" }
                    ],
                    Definition = new Export.DataTypeDefinition
                    {
                        Name = "1:DerivedRecord",
                        Field = completePrefix
                            ?
                            [
                                new DataTypeField { Name = "Label", DataType = "i=12" },
                                new DataTypeField { Name = "Count", DataType = "i=6" }
                            ]
                            : [new DataTypeField { Name = "Count", DataType = "i=6" }]
                    }
                }
            ];

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries[0].Document.TryGetNativeProjection(out _), Is.True);
            Assert.That(set.Entries[1].Document.TryGetNativeProjection(out _), Is.EqualTo(!completePrefix));
            Assert.That(set.Entries[1].Document.RootElement.GetProperty("uav:dataTypeDefinitions")[0]
                .GetProperty("uav:fields").GetArrayLength(), Is.EqualTo(2));
            await AssertEquivalentAsync(source, set, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks that a scalar Value is represented directly when the ValueRank also permits arrays.
        /// </summary>
        [TestCase(ValueRanks.Any)]
        [TestCase(ValueRanks.ScalarOrOneDimension)]
        public async Task FlexibleValueRankPreservesScalarValuesWithoutResidueAsync(int valueRank)
        {
            using WotDocument scalar = ScalarDocument("i=6", "default", "42");
            JsonObject root = JsonNode.Parse(scalar.Utf8Json.Span)!.AsObject();
            root["properties"]!["Value"]!["uav:valueRank"] = valueRank;
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(root.ToJsonString()));

            WotConversionResult<UANodeSet> result =
                await WotNodeSetConverter.ToNodeSetResultAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics.Select(d => d.ToString())));
            UAVariable variable = result.Value!.Items!.OfType<UAVariable>().Single();
            Assert.That(variable.ValueRank, Is.EqualTo(valueRank));
            Assert.That(variable.Value, Is.Not.Null);
            Assert.That(variable.Value!.InnerText, Is.EqualTo("42"));
            Assert.That(result.Value.Extensions, Is.Null.Or.Empty);
            WotConversionResult<WotDocumentSet> exported =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(result.Value, "model").ConfigureAwait(false);
            Assert.That(exported.Success, Is.True, Describe(exported));
            using WotDocumentSet set = exported.Value!;
            await AssertEquivalentAsync(result.Value, set, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        /// <summary>
        /// Rejects conflicting scalar values even when a Variable permits arrays.
        /// </summary>
        [TestCase(ValueRanks.Any)]
        [TestCase(ValueRanks.ScalarOrOneDimension)]
        public async Task FlexibleValueRankRejectsConflictingScalarValuesAsync(int valueRank)
        {
            using WotDocument scalar = ScalarDocument("i=6", "const", "42");
            JsonObject root = JsonNode.Parse(scalar.Utf8Json.Span)!.AsObject();
            root["properties"]!["Value"]!["uav:valueRank"] = valueRank;
            root["properties"]!["Value"]!["default"] = 43;
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(root.ToJsonString()));

            WotConversionResult<UANodeSet> result =
                await WotNodeSetConverter.ToNodeSetResultAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.False);
            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ValidationError &&
                diagnostic.Location?.JsonPointer == "/properties/Value/default"), Is.True);
        }

        /// <summary>
        /// Keeps flexible-rank array values as authored residue instead of mapping them onto a scalar Value.
        /// </summary>
        [TestCase(ValueRanks.Any)]
        [TestCase(ValueRanks.ScalarOrOneDimension)]
        public async Task FlexibleValueRankKeepsArrayValuesAsResidueAsync(int valueRank)
        {
            using WotDocument scalar = ScalarDocument("i=6", "default", "[42,43]");
            JsonObject root = JsonNode.Parse(scalar.Utf8Json.Span)!.AsObject();
            root["properties"]!["Value"]!["uav:valueRank"] = valueRank;
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(root.ToJsonString()));

            WotConversionResult<UANodeSet> result =
                await WotNodeSetConverter.ToNodeSetResultAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            Assert.That(result.Value!.Items!.OfType<UAVariable>().Single().Value, Is.Null);
            using WotDocument restored = WotNodeSetConverter.FromNodeSet(result.Value);
            Assert.That(restored.Properties["Value"].GetProperty("default").GetRawText(), Is.EqualTo("[42,43]"));
        }

        /// <summary>
        /// Resolves ranked schemas in a native partition using a scalar subtype owned by a readable sibling.
        /// </summary>
        [TestCase(1, false)]
        [TestCase(1, true)]
        [TestCase(2, false)]
        [TestCase(2, true)]
        public async Task NativeRankedPropertiesResolveReadableSiblingScalarTypesAsync(int rank, bool emptyExtensions)
        {
            UANodeSet source = CreateReadableRoots();
            source.Extensions = emptyExtensions ? [] : null;
            source.Items![0].SymbolicName = "NativeAlpha";
            source.Items[0].References =
            [
                .. source.Items[0].References!,
                new Reference { ReferenceType = "i=47", Value = "ns=1;i=2001" }
            ];
            source.Items =
            [
                .. source.Items,
                new UAVariable
                {
                    NodeId = "ns=1;i=2001",
                    BrowseName = "1:Labels",
                    ParentNodeId = source.Items[0].NodeId,
                    DataType = "ns=1;i=3001",
                    ValueRank = rank,
                    References =
                    [
                        new Reference { ReferenceType = "i=47", IsForward = false, Value = source.Items[0].NodeId }
                    ]
                },
                new UADataType
                {
                    NodeId = "ns=1;i=3001",
                    BrowseName = "1:Label",
                    DisplayName = [new Export.LocalizedText { Value = "Label" }],
                    References = [new Reference { ReferenceType = "i=45", IsForward = false, Value = "i=12" }]
                }
            ];

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries[0].Document.TryGetNativeProjection(out _), Is.True);
            WotDocument typeDocument = set.Entries.ToList().Single(entry =>
                entry.Document.RootElement.TryGetProperty("uav:id", out JsonElement identity) &&
                identity.GetString()!.EndsWith(";i=3001", StringComparison.Ordinal)).Document;
            Assert.That(typeDocument.TryGetNativeProjection(out _), Is.False);
            await AssertEquivalentAsync(source, set, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        /// <summary>
        /// Does not validate an unrelated native structure with a missing external base as a readable dependency.
        /// </summary>
        [Test]
        public async Task UnrelatedNativeStructureDoesNotInvalidateReadablePartitionsAsync()
        {
            UANodeSet source = CreateReadableRoots();
            source.Items =
            [
                .. source.Items!,
                new UADataType
                {
                    NodeId = "ns=1;i=3001",
                    BrowseName = "1:NativeRecord",
                    SymbolicName = "RetainedRecord",
                    References =
                    [
                        new Reference { ReferenceType = "i=45", IsForward = false, Value = "ns=1;i=9999" }
                    ],
                    Definition = new Export.DataTypeDefinition
                    {
                        Name = "1:NativeRecord",
                        Field = [new DataTypeField { Name = "Label", DataType = "i=12" }]
                    }
                }
            ];

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries[1].Document.TryGetNativeProjection(out _), Is.False);
            await AssertEquivalentAsync(source, set, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        /// <summary>
        /// Budgets mixed partitions by their original inputs rather than charging the internal definition carrier.
        /// </summary>
        [TestCase("documents", -1, false)]
        [TestCase("documents", 0, false)]
        [TestCase("documents", 1, false)]
        [TestCase("bytes", -1, false)]
        [TestCase("bytes", 0, false)]
        [TestCase("bytes", 1, false)]
        [TestCase("documents", -1, true)]
        [TestCase("documents", 0, true)]
        [TestCase("documents", 1, true)]
        [TestCase("bytes", -1, true)]
        [TestCase("bytes", 0, true)]
        [TestCase("bytes", 1, true)]
        public async Task MixedPartitionsRetainExactResolverInputBudgetsAsync(
            string budget, int delta, bool usesDefinition)
        {
            UANodeSet source = CreateReadableRoots();
            source.Items =
            [
                new UADataType
                {
                    NodeId = "ns=1;i=3001",
                    BrowseName = "1:NativeRecord",
                    DisplayName = [new Export.LocalizedText { Value = "NativeRecord" }],
                    SymbolicName = "RetainedRecord",
                    References = [new Reference { ReferenceType = "HasSubtype", IsForward = false, Value = "i=22" }],
                    Definition = new Export.DataTypeDefinition
                    {
                        Name = "1:NativeRecord",
                        Field = [new DataTypeField { Name = "Label", DataType = "i=12" }]
                    }
                },
                usesDefinition
                    ? new UADataType
                    {
                        NodeId = "ns=1;i=3002",
                        BrowseName = "1:DerivedRecord",
                        DisplayName = [new Export.LocalizedText { Value = "DerivedRecord" }],
                        References =
                        [
                            new Reference { ReferenceType = "HasSubtype", IsForward = false, Value = "ns=1;i=3001" }
                        ],
                        Definition = new Export.DataTypeDefinition
                        {
                            Name = "1:DerivedRecord",
                            Field =
                            [
                                new DataTypeField { Name = "Label", DataType = "i=12" },
                                new DataTypeField { Name = "Count", DataType = "i=6" }
                            ]
                        }
                    }
                    : source.Items![0]
            ];
            WotConversionResult<WotDocumentSet> exported =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(exported.Success, Is.True, Describe(exported));
            using WotDocumentSet documents = exported.Value!;
            Assert.That(documents.Entries, Has.Count.EqualTo(2));
            Assert.That(documents.Entries.ToList().Count(entry => entry.Document.TryGetNativeProjection(out _)),
                Is.EqualTo(1));
            var options = new WotNodeSetConverterOptions();
            if (budget == "documents")
            {
                options.MaxResolverDocuments = documents.Entries.Count + delta;
            }
            else
            {
                options.MaxResolverTotalBytes =
                    documents.Entries.ToList().Sum(entry => (long)entry.Document.Utf8Json.Length) + delta;
            }

            WotConversionResult<UANodeSet> result =
                await WotNodeSetConverter.ToNodeSetAsync(documents, options).ConfigureAwait(false);

            Assert.That(result.Success, Is.EqualTo(delta >= 0), Describe(result));
            if (delta >= 0)
            {
                NodeSetComparisonResult comparison =
                    WotNodeSetConverter.CompareDocumentSet(source, result.Value!, options);
                Assert.That(comparison.AreEquivalent, Is.True, string.Join("; ", comparison.Differences));
            }
            else
            {
                Assert.That(result.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotDiagnosticCode.DataTypeDefinitionInvalid), Is.True, Describe(result));
            }
        }

        /// <summary>
        /// Checks that generated inherited event data does not become an extra source extension.
        /// </summary>
        [Test]
        public async Task NativeEventPartitionsDoNotRetainGeneratedInheritedDataAsResidueAsync()
        {
            UANodeSet source = CreateReadableRoots();
            source.Extensions = [];
            source.Items =
            [
                new UAObjectType
                {
                    NodeId = "ns=1;i=1",
                    BrowseName = "1:BaseEvent",
                    SymbolicName = "NativeBaseEvent",
                    References =
                    [
                        new Reference { ReferenceType = "i=45", IsForward = false, Value = "i=2041" },
                        new Reference { ReferenceType = "i=46", Value = "ns=1;i=3" }
                    ]
                },
                new UAObjectType
                {
                    NodeId = "ns=1;i=2",
                    BrowseName = "1:DerivedEvent",
                    SymbolicName = "NativeDerivedEvent",
                    References = [new Reference { ReferenceType = "i=45", IsForward = false, Value = "ns=1;i=1" }]
                },
                new UAVariable
                {
                    NodeId = "ns=1;i=3",
                    BrowseName = "1:Reading",
                    ParentNodeId = "ns=1;i=1",
                    DataType = "i=11",
                    References =
                    [
                        new Reference { ReferenceType = "i=40", Value = "i=68" },
                        new Reference { ReferenceType = "i=37", Value = "i=78" }
                    ]
                }
            ];

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries, Has.Count.EqualTo(2));
            await AssertEquivalentAsync(source, set, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        [Test]
        public async Task CompleteReadableSetIsVerifiedWithoutNativeFallbackAsync()
        {
            UANodeSet source = CreateReadableRoots();
            var options = new WotNodeSetConverterOptions
            {
                PreservationMode = WotNodeSetPreservationMode.Never
            };

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                    source, "model", options: options).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries, Has.Count.EqualTo(2));
            Assert.That(
                set.Entries.ToArray()!.Select(entry => entry.Href),
                Is.EqualTo(s_readableRootHrefs));
            foreach (WotDocumentSetEntry entry in set.Entries)
            {
                Assert.That(entry.Document.TryGetNativeProjection(out _), Is.False);
                Assert.That(entry.Document.TryGetEnvelope(out _), Is.False);
            }
            await AssertEquivalentAsync(source, set, options).ConfigureAwait(false);
        }

        [Test]
        public async Task UnrepresentableMetadataUsesLinkedPartitionsWithoutReadableOverlaysAsync()
        {
            UANodeSet source = WotTestData.CreateRichNodeSet();
            var options = new WotNodeSetConverterOptions
            {
                PreservationMode = WotNodeSetPreservationMode.Never
            };

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                    source, "model", options: options).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            Assert.That(
                result.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotDiagnosticCode.NativeProjectionIncomplete &&
                    diagnostic.Severity == WotDiagnosticSeverity.Warning),
                Is.True);
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries, Has.Count.GreaterThan(1));
            Assert.That(set.RootHref, Is.EqualTo("model"));
            Assert.That(set.Entries[0].Document.TryGetNativeProjection(out _), Is.True);
            Assert.That(set.Entries[0].Document.TryGetEnvelope(out _), Is.False);
            await AssertEquivalentAsync(source, set, options).ConfigureAwait(false);
        }

        [Test]
        public async Task LinkedObjectsPreserveParentsAndDeclaredVariableOwnershipReadablyAsync()
        {
            var source = new UANodeSet
            {
                NamespaceUris = ["urn:test:documents"],
                Models = [new ModelTableEntry { ModelUri = "urn:test:documents" }],
                Aliases =
                [
                    new NodeIdAlias { Alias = "Double", Value = "i=11" },
                    new NodeIdAlias { Alias = "HasComponent", Value = "i=47" },
                    new NodeIdAlias { Alias = "HasTypeDefinition", Value = "i=40" }
                ],
                Items =
                [
                    new UAObject
                    {
                        NodeId = "ns=1;s=Pump",
                        BrowseName = "1:Pump",
                        DisplayName = [new Export.LocalizedText { Value = "Pump" }],
                        References =
                        [
                            new Reference { ReferenceType = "HasTypeDefinition", Value = "i=58" },
                            new Reference { ReferenceType = "HasComponent", Value = "ns=1;s=Child" }
                        ]
                    },
                    new UAObject
                    {
                        NodeId = "ns=1;s=Child",
                        BrowseName = "1:Child",
                        DisplayName = [new Export.LocalizedText { Value = "Child" }],
                        ParentNodeId = "ns=1;s=Pump",
                        References =
                        [
                            new Reference { ReferenceType = "HasTypeDefinition", Value = "i=58" },
                            new Reference { ReferenceType = "HasComponent", Value = "ns=1;s=Speed" },
                            new Reference
                            {
                                ReferenceType = "HasComponent",
                                IsForward = false,
                                Value = "ns=1;s=Pump"
                            }
                        ]
                    },
                    new UAVariable
                    {
                        NodeId = "ns=1;s=Speed",
                        BrowseName = "1:Speed",
                        DisplayName = [new Export.LocalizedText { Value = "Speed" }],
                        ParentNodeId = "ns=1;s=Child",
                        DataType = "Double",
                        Value = WotTestData.ParseValue(
                            "<uax:Double xmlns:uax=\"http://opcfoundation.org/UA/2008/02/Types.xsd\">" +
                            "42.5</uax:Double>"),
                        References =
                        [
                            new Reference { ReferenceType = "HasTypeDefinition", Value = "i=68" },
                            new Reference
                            {
                                ReferenceType = "HasComponent",
                                IsForward = false,
                                Value = "ns=1;s=Child"
                            }
                        ]
                    }
                ]
            };
            var resolver = new Mock<IWotNodeResolver>();
            resolver.Setup(context => context.ResolveByNodeIdAsync("i=58", It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<WotResolvedNode?>(
                    new WotResolvedNode("i=58", WotExpectedNodeClass.ObjectType)));
            var options = new WotNodeSetConverterOptions
            {
                PreservationMode = WotNodeSetPreservationMode.Never
            };

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                    source, "pump", options: options, nodeResolver: resolver.Object).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries, Has.Count.EqualTo(2), Describe(result));
            foreach (WotDocumentSetEntry entry in set.Entries)
            {
                Assert.That(entry.Document.TryGetNativeProjection(out _), Is.False);
                Assert.That(entry.Document.TryGetEnvelope(out _), Is.False);
            }
            await AssertEquivalentAsync(source, set, options, resolver.Object).ConfigureAwait(false);
        }

        [Test]
        public async Task PartitionArchivesRetainDocumentTablesAndExtensionsAsync()
        {
            UANodeSet source = WotTestData.CreateRichNodeSet();
            var options = new WotNodeSetConverterOptions
            {
                PreservationMode = WotNodeSetPreservationMode.Always
            };

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                    source, "archive", "Explicit archival title", options).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries, Has.Count.GreaterThan(1));
            foreach (WotDocumentSetEntry entry in set.Entries)
            {
                Assert.That(entry.Document.TryGetEnvelope(out _), Is.True);
            }
            await AssertEquivalentAsync(source, set, options).ConfigureAwait(false);
        }

        [Test]
        public async Task EqualBrowseNamesInSharedNamespacesKeepDistinctIdentitiesAsync()
        {
            UANodeSet source = CreateReadableRoots();
            source.NamespaceUris = ["urn:test:documents", "urn:test:other"];
            source.Items![0].BrowseName = "1:Pump";
            source.Items[1].NodeId = "ns=2;s=BetaType";
            source.Items[1].BrowseName = "2:Pump";
            source.Aliases =
            [
                new NodeIdAlias { Alias = "SubtypeAlias", Value = "i=45" }
            ];
            foreach (UANode node in source.Items)
            {
                node.References![0].ReferenceType = "SubtypeAlias";
            }

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "pumps").ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(
                set.Entries.ToArray()!.Select(entry => entry.Href).Distinct().Count(),
                Is.EqualTo(set.Entries.Count));
            await AssertEquivalentAsync(source, set, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        [Test]
        public async Task UnsupportedRawRangeEncodingIsRetainedRatherThanReinterpretedAsync()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet(withInstrumentRange: false);
            UAVariable range = source.Items!.OfType<UAVariable>().Single(node => node.BrowseName == "EURange");
            range.Value = WotTestData.ParseValue(
                "<uax:ExtensionObject xmlns:uax=\"" +
                WotAnalogTestData.UaXmlNamespace +
                "\"><uax:TypeId><uax:Identifier>i=886</uax:Identifier></uax:TypeId>" +
                "<uax:Body><uax:Range><uax:Low>0</uax:Low><uax:High>100</uax:High>" +
                "</uax:Range></uax:Body></uax:ExtensionObject>");
            var options = new WotNodeSetConverterOptions
            {
                PreservationMode = WotNodeSetPreservationMode.Never
            };

            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                    source, "analog", options: options).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries[0].Document.TryGetNativeProjection(out _), Is.True);
            await AssertEquivalentAsync(source, set, options).ConfigureAwait(false);
        }

        [Test]
        public async Task VerifiedExportReportsSizeLimitWithoutPartialSuccessAsync()
        {
            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                    CreateReadableRoots(), "model",
                    options: new WotNodeSetConverterOptions { MaxNodeSetSize = 1 }).ConfigureAwait(false);

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(
                result.Diagnostics.Any(diagnostic => diagnostic.Code == WotDiagnosticCode.NodeSetTooLarge),
                Is.True);
        }

        [Test]
        public void ReadableExportRejectsAnOversizedSiblingWithoutReturningAPartialSet()
        {
            UANodeSet source = CreateReadableRoots();
            source.Items![1].DisplayName = [new Export.LocalizedText { Value = new string('x', 4096) }];
            WotConversionResult<WotDocumentSet> unrestricted =
                WotNodeSetConverter.FromNodeSetDocuments(source, "model");
            Assert.That(unrestricted.Success, Is.True, Describe(unrestricted));
            using WotDocumentSet reference = unrestricted.Value!;
            var options = new WotNodeSetConverterOptions
            {
                MaxJsonDocumentSize = reference.Entries[0].Document.Utf8Json.Length
            };

            WotConversionResult<WotDocumentSet> result =
                WotNodeSetConverter.FromNodeSetDocuments(source, "model", options: options);

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(
                result.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotDiagnosticCode.JsonDocumentTooLarge &&
                    diagnostic.Location?.Reference == "model-betatype"),
                Is.True,
                Describe(result));
        }

        [Test]
        public async Task VerifiedExportDoesNotAcceptOversizedReadableDocumentsAsync()
        {
            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                    CreateReadableRoots(), "model",
                    options: new WotNodeSetConverterOptions { MaxJsonDocumentSize = 1 }).ConfigureAwait(false);

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(
                result.Diagnostics.Any(diagnostic => diagnostic.Code == WotDiagnosticCode.JsonDocumentTooLarge),
                Is.True);
        }

        [Test]
        public async Task OnlyIncompletePartitionUsesNativePreservationAsync()
        {
            UANodeSet source = CreateReadableRoots();
            source.Items![0].SymbolicName = "RetainedSymbol";
            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries, Has.Count.EqualTo(2));
            Assert.That(set.Entries[0].Document.TryGetNativeProjection(out _), Is.True);
            Assert.That(set.Entries[1].Document.TryGetNativeProjection(out _), Is.False);
            using WotDocumentSet reloaded = Reload(set);
            await AssertEquivalentAsync(source, reloaded, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        [Test]
        public async Task InverseOnlyNestedObjectsRetainSeparatePartitionsAsync()
        {
            var source = new UANodeSet
            {
                NamespaceUris = ["urn:test:documents"],
                Models = [new ModelTableEntry { ModelUri = "urn:test:documents" }],
                Aliases = [new NodeIdAlias { Alias = "HasComponent", Value = "i=47" }],
                Items =
                [
                    new UAObject { NodeId = "ns=1;s=Parent", BrowseName = "1:Parent" },
                    new UAObject
                    {
                        NodeId = "ns=1;s=Child",
                        BrowseName = "1:Child",
                        ParentNodeId = "ns=1;s=Parent",
                        References =
                        [
                            new Reference
                            {
                                ReferenceType = "HasComponent",
                                IsForward = false,
                                Value = "ns=1;s=Parent"
                            }
                        ]
                    }
                ]
            };
            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "parent").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries, Has.Count.EqualTo(2));
            using WotDocumentSet reloaded = Reload(set);
            await AssertEquivalentAsync(source, reloaded, new WotNodeSetConverterOptions()).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies that repository source survives serialized linked partitions.
        /// </summary>
        /// <param name="relativePath">The relative path used by this test case.</param>
        [TestCase("tests\\Opc.Ua.SourceGeneration.Core.Tests\\Resources\\Opc.Ua.Di.NodeSet2.xml")]
        [TestCase("samples\\Di\\PumpDeviceIntegrationServer\\Model\\Opc.Ua.Machinery.NodeSet2.xml")]
        [TestCase("samples\\Di\\PumpDeviceIntegrationServer\\Model\\Opc.Ua.Pumps.NodeSet2.xml")]
        [TestCase("samples\\WotCon\\AggregationClient\\Documents\\SamplePump.NodeSet2.xml")]
        public async Task RepositorySourceSurvivesSerializedLinkedPartitionsAsync(string relativePath)
        {
            string? configuredRoot = Environment.GetEnvironmentVariable("OPCUA_TEST_REPOSITORY_ROOT");
            if (!string.IsNullOrEmpty(configuredRoot) && !File.Exists(Path.Combine(configuredRoot, "UA.slnx")))
            {
                throw new DirectoryNotFoundException("The configured repository root has no UA.slnx.");
            }
            DirectoryInfo directory = new(string.IsNullOrEmpty(configuredRoot)
                ? TestContext.CurrentContext.TestDirectory : configuredRoot);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "UA.slnx")))
            {
                directory = directory.Parent!;
            }
            Assert.That(directory, Is.Not.Null);
            string sourcePath = Path.Combine([directory!.FullName, .. relativePath.Split('\\')]);
            using FileStream stream = File.OpenRead(sourcePath);
            UANodeSet source = UANodeSet.Read(stream)!;
            var options = new WotNodeSetConverterOptions
            {
                PreservationMode = WotNodeSetPreservationMode.Never
            };
            var resolver = WotDocumentNodeResolver.FromNodeSets([source]);
            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(
                    source, "model", options: options, nodeResolver: resolver)
                    .ConfigureAwait(false);
            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            Assert.That(set.Entries, Has.Count.GreaterThan(1));
            var owned = new HashSet<string>(StringComparer.Ordinal);
            foreach (WotDocumentSetEntry entry in set.Entries)
            {
                Assert.That(entry.Document.TryGetEnvelope(out _), Is.False);
                if (entry.Document.TryGetNativeProjection(out JsonElement native))
                {
                    foreach (JsonElement node in native.GetProperty("nodes").EnumerateArray())
                    {
                        Assert.That(owned.Add(node.GetProperty("nodeId").GetString()!), Is.True, entry.Href);
                    }
                }
            }
            using WotDocumentSet reloaded = Reload(set);
            await AssertEquivalentAsync(source, reloaded, options, resolver).ConfigureAwait(false);
            TestContext.Out.WriteLine(
                $"{Path.GetFileName(sourcePath)}: {set.Entries.Count} linked partitions, " +
                $"{set.Entries.ToArray()!.Count(entry => entry.Document.TryGetNativeProjection(out _))} native.");
        }

        [Test]
        public void LinkedComparisonIgnoresOnlyTopLevelNodeOrder()
        {
            UANodeSet source = WotTestData.CreateRichNodeSet();
            UANodeSet reordered = WotTestData.CreateRichNodeSet();
            Array.Reverse(reordered.Items!);
            Assert.That(WotNodeSetConverter.CompareDocumentSet(source, reordered).AreEquivalent, Is.True);
            Assert.That(NodeSetComparer.CompareEquivalent(source, reordered).AreEquivalent, Is.False);
            Assert.That(source.Items![0].NodeId, Is.EqualTo("ns=1;i=1001"));
        }

        [Test]
        public async Task ConvertedPartitionsMergeWithoutMutatingTheirSourceNodes()
        {
            UANodeSet source = CreateReadableRoots();
            source.Items![0].SymbolicName = "Alpha";
            source.Items[1].SymbolicName = "Beta";
            WotConversionResult<WotDocumentSet> exported = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(exported.Success, Is.True, Describe(exported));
            using WotDocumentSet documents = exported.Value!;
            ArrayOf<UANodeSet> partitions = documents.Entries.ConvertAll(entry =>
                WotNodeSetConverter.ToNodeSet(entry.Document));
            string[] referenceTypes = partitions.ToList()
                .Select(partition => partition.Items![0].References![0].ReferenceType!).ToArray();

            WotConversionResult<UANodeSet> merged = WotNodeSetConverter.MergeNodeSetPartitions(documents, partitions);

            Assert.That(merged.Success, Is.True, Describe(merged));
            Assert.That(WotNodeSetConverter.CompareDocumentSet(source, merged.Value!).AreEquivalent, Is.True);
            Assert.That(partitions.ToList().Select(partition => partition.Items![0].References![0].ReferenceType),
                Is.EqualTo(referenceTypes));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task ConvertedPartitionMergeHonorsNodeAndByteBounds(bool nodeBound)
        {
            WotConversionResult<WotDocumentSet> exported = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(CreateReadableRoots(), "model").ConfigureAwait(false);
            Assert.That(exported.Success, Is.True, Describe(exported));
            using WotDocumentSet documents = exported.Value!;
            ArrayOf<UANodeSet> partitions = documents.Entries.ConvertAll(entry =>
                WotNodeSetConverter.ToNodeSet(entry.Document));
            var options = new WotNodeSetConverterOptions();
            if (nodeBound)
            {
                options.MaxNodeCount = 1;
            }
            else
            {
                options.MaxNodeSetSize = 1;
            }

            WotConversionResult<UANodeSet> merged =
                WotNodeSetConverter.MergeNodeSetPartitions(documents, partitions, options);

            Assert.That(merged.Success, Is.False);
            Assert.That(merged.Value, Is.Null);
            Assert.That(merged.Diagnostics.Any(diagnostic => diagnostic.Code ==
                (nodeBound ? WotDiagnosticCode.NodeCountExceeded : WotDiagnosticCode.NodeSetTooLarge)), Is.True);
        }

        [TestCase("model")]
        [TestCase("reference")]
        [TestCase("value")]
        [TestCase("fields")]
        [TestCase("extension")]
        [TestCase("missing")]
        public void LinkedComparisonStillRejectsChangedSourceFacts(string fact)
        {
            UANodeSet source = WotTestData.CreateRichNodeSet();
            UANodeSet changed = WotTestData.CreateRichNodeSet();
            switch (fact)
            {
                case "model":
                    changed.Models![0].Version = "changed";
                    break;
                case "reference":
                    changed.Items![0].References![0].IsForward = true;
                    break;
                case "value":
                    changed.Items!.OfType<UAVariable>().First().Value!.InnerText = "999";
                    break;
                case "fields":
                    Array.Reverse(changed.Items!.OfType<UADataType>().Single().Definition!.Field!);
                    break;
                case "extension":
                    changed.Extensions![0].InnerText = "changed";
                    break;
                default:
                    changed.Items = changed.Items!.Take(changed.Items!.Length - 1).ToArray();
                    break;
            }
            Assert.That(WotNodeSetConverter.CompareDocumentSet(source, changed).AreEquivalent, Is.False, fact);
        }

        [Test]
        public async Task ReadableDocumentCannotAddNodesToANativePartitionAsync()
        {
            UANodeSet source = CreateReadableRoots();
            source.Items![0].SymbolicName = "RetainedSymbol";
            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            JsonObject altered = JsonNode.Parse(set.Entries[1].Document.Utf8Json.Span)!.AsObject();
            altered["properties"] = new JsonObject
            {
                ["Injected"] = new JsonObject
                {
                    ["uav:id"] = "nsu=urn:test:documents;s=Injected",
                    ["uav:componentOf"] = new JsonArray("nsu=urn:test:documents;s=AlphaType"),
                    ["type"] = "boolean"
                }
            };
            using var documents = new WotDocumentSet(set.RootHref, new ArrayOf<WotDocumentSetEntry>(
            [
                new(set.Entries[0].Href, WotDocument.Parse(set.Entries[0].Document.Utf8Json)),
                new(set.Entries[1].Href, WotDocument.Parse(Encoding.UTF8.GetBytes(altered.ToJsonString())))
            ]));
            WotConversionResult<UANodeSet> restored =
                await WotNodeSetConverter.ToNodeSetAsync(documents).ConfigureAwait(false);
            Assert.That(restored.Success, Is.False);
            Assert.That(
                restored.Diagnostics.Any(diagnostic => diagnostic.Code == WotDiagnosticCode.NativeProjectionConflict),
                Is.True);
        }

        [TestCase("header")]
        [TestCase("duplicate")]
        public async Task ConflictingAuthoritativePartitionsFailClosedAsync(string conflict)
        {
            UANodeSet source = CreateReadableRoots();
            source.Items![0].SymbolicName = "Alpha";
            source.Items[1].SymbolicName = "Beta";
            WotConversionResult<WotDocumentSet> result =
                await WotNodeSetConverter.FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            Assert.That(result.Success, Is.True, Describe(result));
            using WotDocumentSet set = result.Value!;
            JsonObject second = JsonNode.Parse(set.Entries[1].Document.Utf8Json.Span)!.AsObject();
            if (conflict == "header")
            {
                second["uav:nodes"]!["models"]![0]!["version"] = "conflicting-version";
            }
            else
            {
                JsonObject first = JsonNode.Parse(set.Entries[0].Document.Utf8Json.Span)!.AsObject();
                second["uav:nodes"]!["nodes"]!.AsArray().Add(
                    first["uav:nodes"]!["nodes"]![0]!.DeepClone());
            }
            using var documents = new WotDocumentSet(set.RootHref, new ArrayOf<WotDocumentSetEntry>(
            [
                new(set.Entries[0].Href, WotDocument.Parse(set.Entries[0].Document.Utf8Json)),
                new(set.Entries[1].Href, WotDocument.Parse(Encoding.UTF8.GetBytes(second.ToJsonString())))
            ]));
            WotConversionResult<UANodeSet> restored =
                await WotNodeSetConverter.ToNodeSetAsync(documents).ConfigureAwait(false);
            Assert.That(restored.Value, Is.Null);
            Assert.That(restored.Success, Is.False);
            Assert.That(
                restored.Diagnostics.Any(diagnostic => diagnostic.Code == WotDiagnosticCode.NativeProjectionConflict),
                Is.True);
        }

        private static WotDocumentSet Reload(WotDocumentSet set)
        {
            var entries = new List<WotDocumentSetEntry>();
            foreach (WotDocumentSetEntry entry in set.Entries)
            {
                entries.Add(new WotDocumentSetEntry(entry.Href, WotDocument.Parse(entry.Document.Utf8Json)));
            }
            return new WotDocumentSet(set.RootHref, entries.ToArrayOf());
        }

        [TestCase("i=2", "-128", "SByte")]
        [TestCase("i=3", "255", "Byte")]
        [TestCase("i=4", "-32768", "Int16")]
        [TestCase("i=5", "65535", "UInt16")]
        [TestCase("i=6", "-2147483648", "Int32")]
        [TestCase("i=7", "4294967295", "UInt32")]
        [TestCase("i=8", "-9223372036854775808", "Int64")]
        [TestCase("i=9", "18446744073709551615", "UInt64")]
        [TestCase("i=10", "3.25", "Float")]
        [TestCase("i=11", "42.5", "Double")]
        public async Task ScalarDefaultsBecomeTypedValuesWithoutMappedResidueAsync(
            string dataType,
            string value,
            string elementName)
        {
            using WotDocument document = ScalarDocument(dataType, "default", value);
            WotConversionResult<UANodeSet> result =
                await WotNodeSetConverter.ToNodeSetResultAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics.Select(d => d.ToString())));
            UAVariable variable = result.Value!.Items!.OfType<UAVariable>().Single();
            Assert.That(variable.Value, Is.Not.Null);
            Assert.That(variable.Value!.LocalName, Is.EqualTo(elementName));
            Assert.That(variable.Value.InnerText, Is.EqualTo(value));
            Assert.That(result.Value.Extensions, Is.Null.Or.Empty);

            using WotDocument regenerated = WotNodeSetConverter.FromNodeSet(result.Value);
            Assert.That(
                regenerated.Properties["Value"].GetProperty("default").ValueKind,
                Is.EqualTo(JsonValueKind.Number));
            Assert.That(regenerated.Properties["Value"].TryGetProperty("const", out _), Is.False);
            UANodeSet restored = WotNodeSetConverter.ToNodeSet(regenerated);
            NodeSetComparisonResult comparison = NodeSetComparer.CompareEquivalent(result.Value, restored);
            Assert.That(comparison.AreEquivalent, Is.True, string.Join("; ", comparison.Differences));
        }

        [TestCase("i=3", "256")]
        [TestCase("i=11", "\"not a number\"")]
        public async Task InvalidTypedConstantIsReportedAsync(string dataType, string value)
        {
            using WotDocument document = ScalarDocument(dataType, "const", value);

            WotConversionResult<UANodeSet> result =
                await WotNodeSetConverter.ToNodeSetResultAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.False);
            Assert.That(
                result.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotDiagnosticCode.ValidationError &&
                    diagnostic.Location?.JsonPointer == "/properties/Value/const"),
                Is.True);
        }

        [TestCase("473.15")]
        [TestCase("0.1")]
        [TestCase("-17.23")]
        public async Task GeneratedDoubleDefaultsUseCanonicalRoundTripSpelling(string literal)
        {
            using WotDocument input = ScalarDocument("i=11", "default", literal);
            WotConversionResult<UANodeSet> result =
                await WotNodeSetConverter.ToNodeSetResultAsync(input).ConfigureAwait(false);
            Assert.That(result.Success, Is.True, Describe(result));

            using WotDocument generated = WotNodeSetConverter.FromNodeSet(result.Value!);
            using var canonical = WotDocument.Parse(generated.ToCanonicalUtf8());

            Assert.That(canonical.Properties["Value"].GetProperty("default").GetRawText(), Is.EqualTo(literal));
        }

        /// <summary>
        /// Keeps an initial Boolean value as a default without imposing a constant-value constraint.
        /// </summary>
        [Test]
        public void BooleanInitialValueDoesNotBecomeAConstant()
        {
            using WotDocument input = ScalarDocument("i=1", "default", "true");
            UANodeSet source = WotNodeSetConverter.ToNodeSet(input);

            using WotDocument generated = WotNodeSetConverter.FromNodeSet(source);

            Assert.That(generated.Properties["Value"].GetProperty("default").GetBoolean(), Is.True);
            Assert.That(generated.Properties["Value"].TryGetProperty("const", out _), Is.False);
        }

        /// <summary>
        /// Preserves an authored constraint even though native initial values only regenerate defaults.
        /// </summary>
        [Test]
        public void AuthoredConstantConstraintSurvivesNodeSetRoundTrip()
        {
            using WotDocument input = ScalarDocument("i=6", "const", "42");
            UANodeSet source = WotNodeSetConverter.ToNodeSet(input);

            using WotDocument generated = WotNodeSetConverter.FromNodeSet(source);

            Assert.That(generated.Properties["Value"].GetProperty("const").GetInt32(), Is.EqualTo(42));
        }

        private static WotDocument ScalarDocument(string dataType, string member, string value)
        {
            var root = new JsonObject
            {
                ["@context"] = new JsonObject
                {
                    ["uav"] = WotNodeSetConverter.VocabularyNamespace
                },
                ["@type"] = "tm:ThingModel",
                ["title"] = "Root",
                ["uav:id"] = "nsu=urn:test:scalar;s=Root",
                ["uav:browseName"] = "nsu=urn:test:scalar;Root",
                ["properties"] = new JsonObject
                {
                    ["Value"] = new JsonObject
                    {
                        ["uav:id"] = "nsu=urn:test:scalar;s=Value",
                        ["uav:browseName"] = "nsu=urn:test:scalar;Value",
                        ["uav:mapToType"] = dataType,
                        [member] = JsonNode.Parse(value)
                    }
                }
            };
            return WotDocument.Parse(Encoding.UTF8.GetBytes(root.ToJsonString()));
        }

        private static UANodeSet CreateReadableRoots()
        {
            return new UANodeSet
            {
                NamespaceUris = ["urn:test:documents"],
                Models = [new ModelTableEntry { ModelUri = "urn:test:documents" }],
                Aliases = [new NodeIdAlias { Alias = "HasSubtype", Value = "i=45" }],
                Items = [Root("AlphaType"), Root("BetaType")]
            };

            static UAObjectType Root(string name)
            {
                return new UAObjectType
                {
                    NodeId = "ns=1;s=" + name,
                    BrowseName = "1:" + name,
                    DisplayName = [new Export.LocalizedText { Value = name }],
                    References =
                    [
                        new Reference { ReferenceType = "HasSubtype", IsForward = false, Value = "i=58" }
                    ]
                };
            }
        }

        private static async Task AssertEquivalentAsync(
            UANodeSet source,
            WotDocumentSet documents,
            WotNodeSetConverterOptions options,
            IWotNodeResolver? nodeResolver = null)
        {
            WotConversionResult<UANodeSet> restored =
                await WotNodeSetConverter.ToNodeSetAsync(documents, options, nodeResolver).ConfigureAwait(false);
            Assert.That(restored.Success, Is.True, string.Join("; ", restored.Diagnostics.Select(d => d.ToString())));
            NodeSetComparisonResult comparison =
                WotNodeSetConverter.CompareDocumentSet(source, restored.Value!, options);
            Assert.That(comparison.AreEquivalent, Is.True, string.Join("; ", comparison.Differences));
        }

        private static string Describe<T>(WotConversionResult<T> result)
            where T : class
        {
            IEnumerable<WotDiagnostic> errors = result.Diagnostics.Where(
                diagnostic => diagnostic.Severity == WotDiagnosticSeverity.Error);
            return string.Join("; ", (errors.Any() ? errors : result.Diagnostics.Take(5))
                .Select(diagnostic => diagnostic.ToString()));
        }

        private static readonly string[] s_readableRootHrefs = ["model", "model-betatype"];
    }
}
