// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Export;
using Opc.Ua.Wot;

namespace Opc.Ua.Types.Tests.Wot
{
    /// <summary>
    /// Covers the engineering-unit, EURange and InstrumentRange mapping of WoT
    /// Binding Sections 6.4, 6.4.1, 7 and 9.1 in both directions.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    [Parallelizable]
    public class WotUnitsAndRangesTests
    {
        [Test]
        public void EngineeringUnitsProjectAllFourEuInformationFields()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement units = document.Properties["EngineeringUnits"]
                .GetProperty("uav:engineeringUnits");
            Assert.Multiple(() =>
            {
                Assert.That(
                    units.GetProperty("namespaceUri").GetString(),
                    Is.EqualTo(WotAnalogTestData.UnitAuthority),
                    "The authority that defines the unit is not recoverable from " +
                    "the display string.");
                Assert.That(units.GetProperty("unitId").GetInt32(), Is.EqualTo(4408652));
                Assert.That(units.GetProperty("displayName").GetString(), Is.EqualTo("°C"));
                Assert.That(
                    units.GetProperty("description").GetString(),
                    Is.EqualTo("degree Celsius"));
            });
        }

        [Test]
        public void AnnotatedVariableCarriesTheUnitAndACanonicalSiblingPointer()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement measurement = document.Properties["Measurement"];
            Assert.Multiple(() =>
            {
                Assert.That(measurement.GetProperty("unit").GetString(), Is.EqualTo("°C"));
                Assert.That(
                    measurement.GetProperty("uav:unitProperty").GetString(),
                    Is.EqualTo("/properties/EngineeringUnits"),
                    "Section 6.4 fixes the pointer at /properties/<name>.");
            });

            // The pointer resolves, in the same document, to a sibling property
            // affordance whose DataSchema type is string.
            Assert.That(
                WotDocument.TryEvaluatePointer(
                    document.RootElement,
                    measurement.GetProperty("uav:unitProperty").GetString()!,
                    out JsonElement target),
                Is.True);
            Assert.That(target.GetProperty("type").GetString(), Is.EqualTo("string"));
        }

        [Test]
        public void UnitAffordanceKeepsItsDefinitiveEuInformationDataType()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement unit = document.Properties["EngineeringUnits"];
            Assert.Multiple(() =>
            {
                Assert.That(
                    unit.GetProperty("type").GetString(),
                    Is.EqualTo("string"),
                    "A client reads a unit string at run time.");
                Assert.That(
                    unit.GetProperty("uav:mapToType").GetString(),
                    Is.EqualTo("i=887"),
                    "The Node behind it still holds an EUInformation.");
            });
        }

        [Test]
        public void EuRangeProjectsMinimumAndMaximum()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement measurement = document.Properties["Measurement"];
            Assert.Multiple(() =>
            {
                Assert.That(measurement.GetProperty("minimum").GetDouble(), Is.EqualTo(-5d));
                Assert.That(measurement.GetProperty("maximum").GetDouble(), Is.EqualTo(95d));
            });
        }

        /// <summary>
        /// Verifies that generated fractional ranges and sampling intervals can be canonicalized on every framework.
        /// </summary>
        [Test]
        public void GeneratedFractionalRangesAndSamplingIntervalsCanBeCanonicalizedOnEveryFramework()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();
            UAVariable measurement = source.Items!.OfType<UAVariable>()
                .Single(variable => variable.BrowseName!.EndsWith("Measurement", StringComparison.Ordinal));
            measurement.MinimumSamplingInterval = 473.15;
            foreach (UAVariable range in source.Items!.OfType<UAVariable>()
                .Where(variable => variable.BrowseName is "EURange" or "InstrumentRange"))
            {
                System.Xml.XmlElement high = range.Value!.GetElementsByTagName("High", Namespaces.OpcUaXsd)
                    .OfType<System.Xml.XmlElement>().Single();
                high.InnerText = "473.15";
            }

            using WotDocument generated = WotNodeSetConverter.FromNodeSet(source);
            using var canonical = WotDocument.Parse(generated.ToCanonicalUtf8());

            Assert.That(canonical.Properties["Measurement"].GetProperty("maximum").GetRawText(),
                Is.EqualTo("473.15"));
            Assert.That(canonical.Properties["Measurement"].GetProperty("uav:instrumentRange")
                .GetProperty("maximum").GetRawText(), Is.EqualTo("473.15"));
            Assert.That(WotNodeSetConverter.ToNodeSet(canonical).Items!.OfType<UAVariable>()
                .Single(variable => variable.NodeId == measurement.NodeId).MinimumSamplingInterval,
                Is.EqualTo(473.15));
        }

        [Test]
        public void InstrumentRangeProjectsItsOwnTerm()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement instrument = document.Properties["Measurement"]
                .GetProperty("uav:instrumentRange");
            Assert.Multiple(() =>
            {
                Assert.That(instrument.GetProperty("minimum").GetDouble(), Is.EqualTo(-50d));
                Assert.That(instrument.GetProperty("maximum").GetDouble(), Is.EqualTo(150d));
            });
        }

        [Test]
        public void QudtMappingKeepsUnitAndQuantityKindDistinct()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement measurement = document.Properties["Measurement"];
            Assert.Multiple(() =>
            {
                Assert.That(
                    measurement.GetProperty("unit").GetString(),
                    Does.Not.Contain("quantitykind"),
                    "Section 6.4: unit carries an engineering unit, never a " +
                    "quantity kind.");
                Assert.That(
                    measurement.GetProperty("qudt:hasUnit").GetProperty("@id").GetString(),
                    Is.EqualTo("http://qudt.org/vocab/unit/DEG_C"));
                Assert.That(
                    measurement.GetProperty("qudt:hasQuantityKind").GetProperty("@id").GetString(),
                    Is.EqualTo("http://qudt.org/vocab/quantitykind/Temperature"));
            });
        }

        /// <summary>
        /// Checks that generated unit annotations do not introduce residue into a verified document set.
        /// </summary>
        [TestCase(null)]
        [TestCase("en")]
        public async Task QudtMappingPreservesTheOriginalNodeSetAsync(string? locale)
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();
            source.Items![0].DisplayName![0].Locale = locale;
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            using WotDocumentSet? documents = result.Value;

            Assert.That(result.Success, Is.True, WotAnalogTestData.Describe(result.Diagnostics));
        }

        /// <summary>
        /// Checks that a foreign authority or unknown code never acquires an inferred quantity kind.
        /// </summary>
        [TestCase("urn:vendor:units", 4408652)]
        [TestCase(WotAnalogTestData.UnitAuthority, 0)]
        [TestCase(WotAnalogTestData.UnitAuthority, 5921370)]
        public void UnmappedUnitsDoNotAcquireQudtAnnotations(string authority, int unitId)
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();
            UAVariable units = source.Items!.OfType<UAVariable>()
                .Single(variable => variable.NodeId == WotAnalogTestData.EngineeringUnitsNodeId);
            units.Value = WotAnalogTestData.EngineeringUnitsValue(authority, unitId, "C", null, null, null);

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            Assert.That(document.Properties["Measurement"].TryGetProperty("qudt:hasUnit", out _), Is.False);
            Assert.That(document.Properties["Measurement"].TryGetProperty("qudt:hasQuantityKind", out _), Is.False);
        }

        [Test]
        public void AuthoredQuantityKindStaysDistinctFromTheUnit()
        {
            using WotDocument original = ParseThingModel(
                "\"properties\":{\"speed\":{\"type\":\"number\",\"unit\":\"rpm\"," +
                "\"qudt:hasQuantityKind\":\"qudt-quantitykind:AngularVelocity\"," +
                "\"uav:unitProperty\":\"/properties/speedUnit\"}," +
                "\"speedUnit\":{\"type\":\"string\"," +
                "\"uav:browseName\":\"ua:EngineeringUnits\"," +
                "\"uav:engineeringUnits\":{" +
                "\"namespaceUri\":\"" +
                WotAnalogTestData.UnitAuthority +
                "\"," +
                "\"unitId\":5340017,\"displayName\":\"rpm\"}}}");

            UANodeSet nodeSet = WotNodeSetConverter.ToNodeSet(original);
            using WotDocument restored = WotNodeSetConverter.FromNodeSet(nodeSet);

            JsonElement speed = restored.Properties["speed"];
            Assert.Multiple(() =>
            {
                Assert.That(speed.GetProperty("unit").GetString(), Is.EqualTo("rpm"));
                Assert.That(
                    speed.GetProperty("qudt:hasQuantityKind").GetString(),
                    Is.EqualTo("qudt-quantitykind:AngularVelocity"),
                    "The quantity kind is a separate fact and survives unchanged.");
            });
        }

        /// <summary>
        /// Keeps process-specific annotations instead of replacing them with the conventional mapping.
        /// </summary>
        [Test]
        public void AuthoredQudtAnnotationsOverrideTheDefaultMapping()
        {
            using WotDocument initial = WotNodeSetConverter.FromNodeSet(WotAnalogTestData.CreateAnalogNodeSet());
            JsonNode root = JsonNode.Parse(initial.RootElement.GetRawText())!;
            JsonNode measurement = root["properties"]!["Measurement"]!;
            measurement["qudt:hasUnit"] = new JsonObject { ["@id"] = "urn:test:authored-unit" };
            measurement["qudt:hasQuantityKind"] = "urn:test:authored-kind";
            using var authored = WotDocument.Parse(
                System.Text.Encoding.UTF8.GetBytes(root.ToJsonString()));
            UANodeSet source = WotNodeSetConverter.ToNodeSet(authored);

            using WotDocument restored = WotNodeSetConverter.FromNodeSet(source);

            Assert.That(restored.Properties["Measurement"].GetProperty("qudt:hasUnit")
                .GetProperty("@id").GetString(), Is.EqualTo("urn:test:authored-unit"));
            Assert.That(restored.Properties["Measurement"].GetProperty("qudt:hasQuantityKind")
                .GetString(), Is.EqualTo("urn:test:authored-kind"));
        }

        /// <summary>
        /// Verifies the connector mappings, without assigning percent a unique physical quantity.
        /// </summary>
        [TestCase(4408652, "DEG_C", "Temperature")]
        [TestCase(5059638, "REV-PER-MIN", "AngularVelocity")]
        [TestCase(20529, "PERCENT", null)]
        [TestCase(12878, "DeciB", null)]
        [TestCase(4403510, "MilliM-PER-SEC", null)]
        [TestCase(4404789, "PA-SEC", null)]
        [TestCase(4405556, "PER-MIN", null)]
        [TestCase(4405559, "PER-SEC", null)]
        [TestCase(4469812, "V-A_Reactive", null)]
        [TestCase(4600375, "GM-PER-HR", null)]
        [TestCase(4665393, "PA-M3-PER-SEC", null)]
        [TestCase(4933459, "KiloGM-PER-SEC", null)]
        [TestCase(21300, "M2-PER-SEC", null)]
        public void ExplicitUnitMappingsKeepAmbiguousQuantityKindsUnset(int unitId, string unit, string? kind)
        {
            var provider = new WotQudtUnitMappingProvider();

            Assert.That(provider.TryGetMapping(WotAnalogTestData.UnitAuthority, unitId,
                out string unitIri, out string? kindIri), Is.True);
            Assert.That(unitIri, Is.EqualTo("http://qudt.org/vocab/unit/" + unit));
            Assert.That(kindIri, Is.EqualTo(kind is null ? null : "http://qudt.org/vocab/quantitykind/" + kind));
        }

        /// <summary>
        /// Verifies added unit identities without deriving process quantities from their display symbols.
        /// </summary>
        [TestCase(12878, "DeciB")]
        [TestCase(4403510, "MilliM-PER-SEC")]
        [TestCase(4404789, "PA-SEC")]
        [TestCase(4405556, "PER-MIN")]
        [TestCase(4405559, "PER-SEC")]
        [TestCase(4469812, "V-A_Reactive")]
        [TestCase(4600375, "GM-PER-HR")]
        [TestCase(4665393, "PA-M3-PER-SEC")]
        [TestCase(4933459, "KiloGM-PER-SEC")]
        [TestCase(21300, "M2-PER-SEC")]
        public async Task AddedUnitMappingsPreserveSourceWithoutInventingQuantityKindsAsync(int unitId, string unit)
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();
            UAVariable units = source.Items!.OfType<UAVariable>()
                .Single(variable => variable.NodeId == WotAnalogTestData.EngineeringUnitsNodeId);
            units.Value = WotAnalogTestData.EngineeringUnitsValue(
                WotAnalogTestData.UnitAuthority, unitId, "source-unit", null, "source description", null);

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement measurement = document.Properties["Measurement"];
            Assert.Multiple(() =>
            {
                Assert.That(measurement.GetProperty("qudt:hasUnit").GetProperty("@id").GetString(),
                    Is.EqualTo("http://qudt.org/vocab/unit/" + unit));
                Assert.That(measurement.GetProperty("unit").GetString(), Is.EqualTo("source-unit"));
                Assert.That(measurement.TryGetProperty("qudt:hasQuantityKind", out _), Is.False);
            });
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model").ConfigureAwait(false);
            using WotDocumentSet? documents = result.Value;

            Assert.That(result.Success, Is.True, WotAnalogTestData.Describe(result.Diagnostics));
        }

        /// <summary>
        /// Prevents familiar unit identifiers from being interpreted under another authority.
        /// </summary>
        [TestCase(12878)]
        [TestCase(4403510)]
        [TestCase(4404789)]
        [TestCase(4405556)]
        [TestCase(4405559)]
        [TestCase(4469812)]
        [TestCase(4600375)]
        [TestCase(4665393)]
        [TestCase(4933459)]
        [TestCase(21300)]
        public void AddedUnitMappingsRejectForeignAuthorities(int unitId)
        {
            var provider = new WotQudtUnitMappingProvider();

            Assert.That(provider.TryGetMapping("urn:vendor:units", unitId,
                out string unitIri, out string? kindIri), Is.False);
            Assert.That(unitIri, Is.Empty);
            Assert.That(kindIri, Is.Null);
        }

        /// <summary>
        /// Verifies that an injected mapping survives verified reconstruction without introducing residue.
        /// </summary>
        [Test]
        public async Task CustomUnitMappingIsUsedDuringVerifiedReconstructionAsync()
        {
            var options = new WotNodeSetConverterOptions
            {
                UnitMappingProvider = new TestUnitMappingProvider()
            };
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();
            using (WotDocument document = WotNodeSetConverter.FromNodeSet(source, options: options))
            {
                Assert.That(document.Properties["Measurement"].GetProperty("qudt:hasUnit")
                    .GetProperty("@id").GetString(), Is.EqualTo("urn:test:unit"));
                Assert.That(document.Properties["Measurement"].GetProperty("qudt:hasQuantityKind")
                    .GetProperty("@id").GetString(), Is.EqualTo("urn:test:quantity"));
            }
            WotConversionResult<WotDocumentSet> result = await WotNodeSetConverter
                .FromNodeSetDocumentsAsync(source, "model", options: options).ConfigureAwait(false);
            using WotDocumentSet? documents = result.Value;

            Assert.That(result.Success, Is.True, WotAnalogTestData.Describe(result.Diagnostics));
        }

        /// <summary>
        /// Supplies a process-specific unit mapping.
        /// </summary>
        private sealed class TestUnitMappingProvider : IWotUnitMappingProvider
        {
            /// <inheritdoc/>
            public bool TryGetMapping(string namespaceUri, int unitId, out string unitIri, out string? quantityKindIri)
            {
                unitIri = "urn:test:unit";
                quantityKindIri = "urn:test:quantity";
                return true;
            }
        }

        [Test]
        public void PrimitiveWidthIsNeverMistakenForAnEngineeringRange()
        {
            var source = new UANodeSet
            {
                NamespaceUris = ["urn:test:analog"],
                Models = [new ModelTableEntry { ModelUri = "urn:test:analog" }],
                Items =
                [
                    new UAObjectType
                    {
                        NodeId = "ns=1;i=1000",
                        BrowseName = "1:CounterType",
                        DisplayName = WotAnalogTestData.Text("CounterType"),
                        References =
                        [
                            new Reference
                            {
                                ReferenceType = "HasSubtype",
                                IsForward = false,
                                Value = "i=58"
                            },
                            new Reference
                            {
                                ReferenceType = "HasComponent",
                                IsForward = true,
                                Value = "ns=1;i=1001"
                            }
                        ]
                    },
                    new UAVariable
                    {
                        NodeId = "ns=1;i=1001",
                        BrowseName = "1:Count",
                        DisplayName = WotAnalogTestData.Text("Count"),
                        ParentNodeId = "ns=1;i=1000",

                        // Int16 reads from -32768 to 32767; that is the width of
                        // the machine representation, not an engineering range.
                        DataType = "i=4",
                        AccessLevel = 1,
                        References =
                        [
                            new Reference
                            {
                                ReferenceType = "HasComponent",
                                IsForward = false,
                                Value = "ns=1;i=1000"
                            }
                        ]
                    }
                ]
            };

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            JsonElement count = document.Properties["Count"];
            Assert.Multiple(() =>
            {
                Assert.That(count.TryGetProperty("minimum", out _), Is.False);
                Assert.That(count.TryGetProperty("maximum", out _), Is.False);
                Assert.That(count.TryGetProperty("uav:instrumentRange", out _), Is.False);
            });
        }

        [Test]
        public void ScaleFactorAndDecimalPlacesAreNeverInvented()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            foreach (KeyValuePair<string, JsonElement> affordance in document.Properties)
            {
                Assert.Multiple(() =>
                {
                    Assert.That(
                        affordance.Value.TryGetProperty("uav:scaleFactor", out _),
                        Is.False,
                        $"'{affordance.Key}' gained a scale factor the source never " +
                        "stated; Section 6.4 forbids deriving one from the analog " +
                        "Properties.");
                    Assert.That(
                        affordance.Value.TryGetProperty("uav:decimalPlaces", out _),
                        Is.False);
                });
            }
        }

        [Test]
        public void ScaleFactorAndDecimalPlacesSurviveWithoutBecomingAnalogFacts()
        {
            using WotDocument original = ParseThingModel(
                "\"properties\":{\"speed\":{\"type\":\"number\",\"unit\":\"rpm\"," +
                "\"uav:scaleFactor\":0.1,\"uav:decimalPlaces\":1," +
                "\"minimum\":0,\"maximum\":3600}}");

            UANodeSet nodeSet = WotNodeSetConverter.ToNodeSet(original);

            UAVariable speed = Variables(nodeSet).Single(v => v.BrowseName == "1:speed");
            Assert.That(
                Children(nodeSet, speed.NodeId!)
                    .Any(v => v.BrowseName is "EngineeringUnits"),
                Is.False,
                "Section 6.4: neither term derives an EngineeringUnits Property.");

            using WotDocument restored = WotNodeSetConverter.FromNodeSet(nodeSet);
            JsonElement affordance = restored.Properties["speed"];
            Assert.Multiple(() =>
            {
                Assert.That(affordance.GetProperty("uav:scaleFactor").GetDouble(), Is.EqualTo(0.1));
                Assert.That(affordance.GetProperty("uav:decimalPlaces").GetInt32(), Is.EqualTo(1));
            });
        }

        /// <summary>
        /// Maps legacy or separate engineering endpoints only onto a declared native Property.
        /// </summary>
        [TestCase(false, "0", "100")]
        [TestCase(true, "0.5", "NaN")]
        [TestCase(true, "NaN", "NaN")]
        public void AuthoredEngineeringRangeRequiresDeclaredNativeProperty(bool separate, string low, string high)
        {
            string range = !separate
                ? "\"minimum\":0,\"maximum\":100"
                : "\"@type\":\"uav:separateEngineeringRange\",\"minimum\":10,\"maximum\":90,\"uav:euRange\":" +
                    (low == "NaN" ? "{}" : "{\"minimum\":0.5}");
            using WotDocument original = ParseThingModel(
                "\"properties\":{\"speed\":{\"type\":\"integer\",\"uav:id\":\"nsu=urn:test:pump;i=1002\"," +
                range +
                ",\"uav:instrumentRange\":{\"minimum\":-50,\"maximum\":4200}}," +
                "\"other\":{\"type\":\"number\"," +
                range +
                "}," +
                "\"EURange\":{\"type\":\"object\",\"uav:browseName\":\"ua:EURange\"," +
                "\"uav:mapToType\":\"i=884\",\"uav:componentOf\":[\"nsu=urn:test:pump;i=1002\"]," +
                "\"links\":[{\"rel\":\"ua:HasTypeDefinition\",\"href\":\"i=68\"}]}}");

            WotConversionResult<UANodeSet> result = WotNodeSetConverter.ToNodeSetResult(original);
            Assert.That(result.Success, Is.True, WotAnalogTestData.Describe(result.Diagnostics));
            UANodeSet nodeSet = result.Value!;
            UAVariable speed = Variables(nodeSet).Single(v => v.BrowseName == "1:speed");
            UAVariable euRange = Children(nodeSet, speed.NodeId!)
                .Single(v => v.BrowseName == "EURange");
            UAVariable instrument = Children(nodeSet, speed.NodeId!)
                .Single(v => v.BrowseName == "InstrumentRange");
            Assert.Multiple(() =>
            {
                Assert.That(euRange.DataType, Is.EqualTo("i=884"));
                Assert.That(euRange.Value!.InnerXml, Does.Contain($"<uax:Low>{low}</uax:Low>"));
                Assert.That(euRange.Value!.InnerXml, Does.Contain($"<uax:High>{high}</uax:High>"));
                Assert.That(Variables(nodeSet).Count(variable => variable.BrowseName == "EURange"), Is.EqualTo(1));
                Assert.That(instrument.DataType, Is.EqualTo("i=884"));
                Assert.That(ModellingRuleOf(instrument), Is.EqualTo("i=80"));
                Assert.That(
                    TypeDefinitionOf(euRange),
                    Is.EqualTo("i=68"),
                    "A range is a Property.");
                Assert.That(
                    ReferenceTypeTo(nodeSet, speed.NodeId!, euRange.NodeId!),
                    Is.EqualTo("HasProperty"));
            });

            if (separate)
            {
                using WotDocument restored = WotNodeSetConverter.FromNodeSet(nodeSet);
                JsonElement restoredSpeed = restored.Properties["speed"];
                Assert.Multiple(() =>
                {
                    Assert.That(restoredSpeed.GetProperty("minimum").GetInt32(), Is.EqualTo(10));
                    Assert.That(restoredSpeed.GetProperty("maximum").GetInt32(), Is.EqualTo(90));
                    Assert.That(JsonElement.DeepEquals(restoredSpeed.GetProperty("uav:euRange"),
                        original.Properties["speed"].GetProperty("uav:euRange")), Is.True);
                });
            }
        }

        /// <summary>
        /// Resolves expanded marker spellings in property scope without changing the sibling's legacy meaning.
        /// </summary>
        [TestCase(null, "\"uav:separateEngineeringRange\"")]
        [TestCase("1.0", "[\"uav:variable\",\"alt:separateEngineeringRange\"]")]
        [TestCase("1.1", "\"http://opcfoundation.org/UA/WoT-Binding/separateEngineeringRange\"")]
        public void RangeDeclarationDoesNotReinterpretUnmarkedSibling(string? revision, string type)
        {
            using WotDocument original = ParseThingModel(
                (revision is null ? string.Empty : $"\"uav:bindingVersion\":\"{revision}\",") +
                "\"properties\":{\"marked\":{\"type\":\"number\",\"@type\":" +
                type +
                ",\"@context\":{\"alt\":\"http://opcfoundation.org/UA/WoT-Binding/\"}," +
                "\"minimum\":0,\"maximum\":100,\"uav:instrumentRange\":{\"minimum\":10,\"maximum\":90}}," +
                "\"legacy\":{\"type\":\"number\",\"@type\":\"urn:example:Unknown\",\"minimum\":0,\"maximum\":100}}");

            WotConversionResult<UANodeSet> converted = WotNodeSetConverter.ToNodeSetResult(original);
            Assert.That(converted.Success, Is.True, WotAnalogTestData.Describe(converted.Diagnostics));
            using WotDocument restored = WotNodeSetConverter.FromNodeSet(converted.Value!);
            Assert.Multiple(() =>
            {
                Assert.That(WotNodeSetConverter.TryReadPropertyEngineeringRange(restored, "marked", out var marked),
                    Is.True);
                Assert.That(marked, Is.Null);
                Assert.That(restored.Properties["marked"].GetProperty("minimum").GetInt32(), Is.Zero);
                Assert.That(restored.Properties["marked"].GetProperty("maximum").GetInt32(), Is.EqualTo(100));
                Assert.That(restored.Properties["marked"].TryGetProperty("uav:euRange", out _), Is.False);
                Assert.That(WotNodeSetConverter.TryReadPropertyEngineeringRange(restored, "legacy", out var legacy),
                    Is.True);
                Assert.That(legacy, Is.EqualTo(((double?)0, (double?)100)));
                Assert.That(Variables(converted.Value!).Any(variable => variable.BrowseName == "EURange"), Is.False);
            });
        }

        /// <summary>
        /// Rejects the declaration outside a property affordance.
        /// </summary>
        [TestCase("\"@type\":[\"tm:ThingModel\",\"uav:objectType\",\"uav:separateEngineeringRange\"]",
            "/@type")]
        [TestCase("\"actions\":{\"run\":{\"@type\":\"uav:separateEngineeringRange\"}}",
            "/actions/run/@type")]
        [TestCase("\"properties\":{\"p\":{\"items\":{\"@type\":\"uav:separateEngineeringRange\"}}}",
            "/properties/p/items/@type")]
        public void RangeDeclarationIsRejectedOutsidePropertyAffordance(string members, string pointer)
        {
            WotConversionResult<UANodeSet> result = Convert(members);
            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.InvalidModelVocabularyValue &&
                diagnostic.Location?.JsonPointer == pointer), Is.True, WotAnalogTestData.Describe(result.Diagnostics));
        }

        /// <summary>
        /// Keeps a rebound compact type and a literal type value from establishing a processing scope.
        /// </summary>
        [Test]
        public void ForeignAndLiteralRangeMarkersDoNotChangeLegacyBounds()
        {
            using WotDocument original = ParseThingModel(
                """
                "properties":{
                  "p":{"@context":{"uav":"urn:other:"},"@type":"uav:separateEngineeringRange",
                       "type":"number","minimum":0,"maximum":100},
                  "literal":{"type":"object","default":{"@type":"uav:separateEngineeringRange"}}
                }
                """);

            WotConversionResult<UANodeSet> result = WotNodeSetConverter.ToNodeSetResult(original);
            Assert.That(result.Success, Is.True, WotAnalogTestData.Describe(result.Diagnostics));
            Assert.That(WotNodeSetConverter.TryReadPropertyEngineeringRange(original, "p", out var range), Is.True);
            Assert.That(range, Is.EqualTo(((double?)0, (double?)100)));
        }

        /// <summary>
        /// Validates payload bounds independently of an ordered separate range and keeps named bounds payload-only.
        /// </summary>
        [Test]
        public void NamedPayloadBoundsAndSeparateEngineeringEndpointsAreIndependent()
        {
            using WotDocument document = ParseThingModel(
                """
                "properties":{
                  "named":{"type":"integer","uav:typeName":"ua:Int32","minimum":0,"maximum":100},
                  "reversed":{"type":"number","@type":"uav:separateEngineeringRange",
                              "minimum":2,"maximum":1,"uav:euRange":{"minimum":0,"maximum":100}}
                }
                """);
            WotConversionResult<UANodeSet> result = WotNodeSetConverter.ToNodeSetResult(document);

            Assert.Multiple(() =>
            {
                Assert.That(WotNodeSetConverter.TryReadPropertyEngineeringRange(document, "named", out var named),
                    Is.True);
                Assert.That(named, Is.Null);
                Assert.That(result.Diagnostics
                    .Single(diagnostic => diagnostic.Code == WotDiagnosticCode.InvalidRangeValue)
                    .Location?.JsonPointer, Is.EqualTo("/properties/reversed/minimum"));
            });
        }

        [Test]
        public void AuthoredEngineeringUnitsMaterializeUnderTheAnnotatedVariable()
        {
            using WotDocument original = ParseThingModel(
                "\"properties\":{\"speed\":{\"type\":\"number\",\"unit\":\"rpm\"," +
                "\"uav:unitProperty\":\"/properties/speedUnit\"}," +
                "\"speedUnit\":{\"type\":\"string\"," +
                "\"uav:browseName\":\"ua:EngineeringUnits\"," +
                "\"uav:engineeringUnits\":{" +
                "\"namespaceUri\":\"" +
                WotAnalogTestData.UnitAuthority +
                "\"," +
                "\"unitId\":5340017,\"displayName\":\"rpm\"," +
                "\"description\":\"revolutions per minute\"}}}");

            UANodeSet nodeSet = WotNodeSetConverter.ToNodeSet(original);

            UAVariable speed = Variables(nodeSet).Single(v => v.BrowseName == "1:speed");
            UAVariable unit = Children(nodeSet, speed.NodeId!)
                .Single(v => v.BrowseName == "EngineeringUnits");
            Assert.Multiple(() =>
            {
                Assert.That(
                    unit.DataType,
                    Is.EqualTo("i=887"),
                    "The pointed-to Node holds an EUInformation.");
                Assert.That(unit.Value!.InnerXml, Does.Contain("i=888"));
                Assert.That(
                    unit.Value!.InnerXml,
                    Does.Contain("<uax:UnitId>5340017</uax:UnitId>"));
                Assert.That(unit.Value!.InnerXml, Does.Contain("<uax:Text>rpm</uax:Text>"));
                Assert.That(
                    unit.Value!.InnerXml,
                    Does.Contain("<uax:Text>revolutions per minute</uax:Text>"));
                Assert.That(
                    ReferenceTypeTo(nodeSet, speed.NodeId!, unit.NodeId!),
                    Is.EqualTo("HasProperty"),
                    "OPC 10000-3 reaches a Property through HasProperty.");
            });
        }

        /// <summary>
        /// Verifies that engineering units use the declared locale and retain every translation.
        /// </summary>
        /// <param name="localLanguage">The local-language flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void EngineeringUnitsUseTheDeclaredLocaleAndRetainEveryTranslation(bool localLanguage)
        {
            using WotDocument original = ParseThingModel(
                "\"properties\":{\"speed\":{\"type\":\"number\",\"unit\":\"Drehzahl\"," +
                "\"uav:unitProperty\":\"/properties/speedUnit\"}," +
                "\"speedUnit\":{\"type\":\"string\",\"uav:browseName\":\"ua:EngineeringUnits\"," +
                "\"uav:engineeringUnits\":{" +
                "\"namespaceUri\":\"" +
                WotAnalogTestData.UnitAuthority +
                "\"," +
                "\"unitId\":5340017,\"displayName\":\"Drehzahl\"," +
                "\"displayNames\":{\"de\":\"Drehzahl\",\"en\":\"rotation\"}," +
                "\"description\":\"Drehende Welle\"," +
                "\"descriptions\":{\"de\":\"Drehende Welle\",\"en\":\"Rotating shaft\"}}}}");
            JsonObject root = JsonNode.Parse(original.Utf8Json.Span)!.AsObject();
            root["@context"]![1]!["@language"] = localLanguage ? "en" : "de";
            if (localLanguage)
            {
                root["properties"]!["speedUnit"]!["uav:engineeringUnits"]!["@context"] =
                    JsonNode.Parse("{\"@language\":\"de\"}");
            }
            using var document = WotDocument.Parse(WotTestData.Utf8(root.ToJsonString()));

            WotConversionResult<UANodeSet> result = WotNodeSetConverter.ToNodeSetResult(document);

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            UANodeSet source = result.Value!;
            for (int pass = 0; pass < 3; pass++)
            {
                UAVariable unit = source.Items!.OfType<UAVariable>()
                    .Single(variable => variable.BrowseName == "EngineeringUnits");
                System.Xml.XmlElement display = unit.Value!.GetElementsByTagName("DisplayName", Namespaces.OpcUaXsd)
                    .OfType<System.Xml.XmlElement>().Single();
                Assert.That(display.GetElementsByTagName("Locale", Namespaces.OpcUaXsd)[0]!.InnerText, Is.EqualTo("de"));
                Assert.That(display.GetElementsByTagName("Text", Namespaces.OpcUaXsd)[0]!.InnerText, Is.EqualTo("Drehzahl"));

                using WotDocument restored = WotNodeSetConverter.FromNodeSet(source);
                JsonElement units = restored.Properties["EngineeringUnits"].GetProperty("uav:engineeringUnits");
                Assert.That(units.GetProperty("displayName").GetString(), Is.EqualTo("Drehzahl"));
                Assert.That(units.GetProperty("displayNames").GetProperty("de").GetString(), Is.EqualTo("Drehzahl"));
                Assert.That(units.GetProperty("displayNames").GetProperty("en").GetString(), Is.EqualTo("rotation"));
                Assert.That(units.GetProperty("descriptions").GetProperty("de").GetString(), Is.EqualTo("Drehende Welle"));
                Assert.That(units.GetProperty("descriptions").GetProperty("en").GetString(), Is.EqualTo("Rotating shaft"));
                source = WotNodeSetConverter.ToNodeSet(restored);
            }
        }

        [Test]
        public void AnalogNodeSetRoundTripsWithoutTheStructuredFallback()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet();

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);
            Assert.That(
                document.RootElement.TryGetProperty("uav:nodes", out _),
                Is.False,
                "The readable mapping now covers the three analog Properties.");

            UANodeSet restored = WotNodeSetConverter.ToNodeSet(document);
            Assert.That(
                NodeSetComparer.CompareEquivalent(
                    source, restored).AreEquivalent,
                Is.True);
        }

        [Test]
        public void AnalogNodeSetWithoutAnInstrumentRangeRoundTrips()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet(withInstrumentRange: false);

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);
            Assert.That(
                document.Properties["Measurement"].TryGetProperty("uav:instrumentRange", out _),
                Is.False);

            UANodeSet restored = WotNodeSetConverter.ToNodeSet(document);
            Assert.That(
                NodeSetComparer.CompareEquivalent(
                    source, restored).AreEquivalent,
                Is.True);
        }

        [Test]
        public void AnUndecodableRangeValueIsPreservedRatherThanGuessed()
        {
            UANodeSet source = WotAnalogTestData.CreateAnalogNodeSet(withInstrumentRange: false);
            UAVariable euRange = Variables(source).Single(v => v.BrowseName == "EURange");

            // A foreign encoding is a value this direction cannot read.
            euRange.Value = WotTestData.ParseValue(
                "<uax:ExtensionObject xmlns:uax=\"" +
                WotAnalogTestData.UaXmlNamespace +
                "\"><uax:TypeId><uax:Identifier>i=99999</uax:Identifier></uax:TypeId>" +
                "<uax:Body><uax:Range><uax:Low>1</uax:Low><uax:High>2</uax:High>" +
                "</uax:Range></uax:Body></uax:ExtensionObject>");

            using WotDocument document = WotNodeSetConverter.FromNodeSet(source);

            Assert.Multiple(() =>
            {
                Assert.That(
                    document.Properties["Measurement"].TryGetProperty("minimum", out _),
                    Is.False,
                    "A value the converter could not read is never restated as a bound.");
                Assert.That(
                    document.RootElement.TryGetProperty("uav:nodes", out _),
                    Is.True,
                    "The gap is reported through the preservation projection.");
            });

            UANodeSet restored = WotNodeSetConverter.ToNodeSet(document);
            Assert.That(
                NodeSetComparer.CompareEquivalent(
                    source, restored).AreEquivalent,
                Is.True,
                "Nothing is silently lost.");
        }

        /// <summary>
        /// Full-width integer payload bounds survive without manufacturing a rounded engineering range.
        /// </summary>
        [TestCase("0", "18446744073709551615")]
        [TestCase("-9223372036854775808", "9223372036854775807")]
        public void FullWidthPayloadBoundsRemainExact(string minimum, string maximum)
        {
            using WotDocument document = ParseThingModel(
                "\"properties\":{\"count\":{\"type\":\"integer\",\"minimum\":" +
                minimum +
                ",\"maximum\":" +
                maximum +
                "}}");
            WotConversionResult<UANodeSet> result = WotNodeSetConverter.ToNodeSetResult(document);

            Assert.That(result.Success, Is.True, WotAnalogTestData.Describe(result.Diagnostics));
            Assert.That(WotNodeSetConverter.TryReadPropertyEngineeringRange(document, "count", out var range), Is.True);
            Assert.That(range, Is.Null);
            Assert.That(Variables(result.Value!).Any(variable => variable.BrowseName == "EURange"), Is.False);
            using WotDocument restored = WotNodeSetConverter.FromNodeSet(result.Value!);
            Assert.That(restored.Properties["count"].GetProperty("minimum").GetRawText(), Is.EqualTo(minimum));
            Assert.That(restored.Properties["count"].GetProperty("maximum").GetRawText(), Is.EqualTo(maximum));
        }

        [Test]
        public void ReversedRangeIsReportedRatherThanNarrowed()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"properties\":{\"speed\":{\"type\":\"number\"," +
                "\"minimum\":100,\"maximum\":10}}");

            Assert.That(
                result.Diagnostics.Any(d => d.Code == WotDiagnosticCode.InvalidRangeValue),
                Is.True);
        }

        /// <summary>
        /// Rejects reversed engineering endpoints with or without a containing instrument range.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void ReversedSeparateEngineeringRangeIsReported(bool withInstrumentRange)
        {
            string instrumentRange = withInstrumentRange
                ? ",\"uav:instrumentRange\":{\"minimum\":0,\"maximum\":100}"
                : string.Empty;
            WotConversionResult<UANodeSet> result = Convert(
                "\"properties\":{\"speed\":{\"type\":\"number\"," +
                "\"uav:euRange\":{\"minimum\":10,\"maximum\":0}" +
                instrumentRange +
                "}}");

            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.InvalidRangeValue &&
                diagnostic.Location?.JsonPointer == "/properties/speed/uav:euRange/minimum"), Is.True);
        }

        /// <summary>
        /// Accepts engineering metadata whose endpoints are ordered or omitted.
        /// </summary>
        [TestCase("", null, null)]
        [TestCase("\"minimum\":0.5", 0.5, null)]
        [TestCase("\"maximum\":10", null, 10d)]
        [TestCase("\"minimum\":0.5,\"maximum\":10", 0.5, 10d)]
        public void OrderedOrPartialSeparateEngineeringRangeIsAccepted(string endpoints, double? low, double? high)
        {
            using WotDocument document = ParseThingModel(
                "\"properties\":{\"speed\":{\"type\":\"number\",\"uav:euRange\":{" + endpoints + "}}}");
            WotConversionResult<UANodeSet> result = WotNodeSetConverter.ToNodeSetResult(document);

            Assert.That(result.Success, Is.True, WotAnalogTestData.Describe(result.Diagnostics));
            using WotDocument restored = WotNodeSetConverter.FromNodeSet(result.Value!);
            Assert.Multiple(() =>
            {
                Assert.That(WotNodeSetConverter.TryReadPropertyEngineeringRange(restored, "speed", out var range),
                    Is.True);
                Assert.That(range, Is.EqualTo((low, high)));
                Assert.That(JsonElement.DeepEquals(restored.Properties["speed"].GetProperty("uav:euRange"),
                    document.Properties["speed"].GetProperty("uav:euRange")), Is.True);
            });
        }

        /// <summary>
        /// Rejects invalid engineering input without substituting a nearby payload bound.
        /// </summary>
        [TestCase("null", "uav:euRange")]
        [TestCase("{\"minimum\":null}", "uav:euRange/minimum")]
        [TestCase("{\"maximum\":\"100\"}", "uav:euRange/maximum")]
        [TestCase("{\"minimum\":1e400}", "uav:euRange/minimum")]
        [TestCase("{\"minimum\":9007199254740993}", "uav:euRange/minimum")]
        [TestCase("{\"minimum\":1e-400}", "uav:euRange/minimum")]
        [TestCase("{\"minimum\":120}", "uav:instrumentRange")]
        [TestCase("{\"maximum\":-1}", "uav:instrumentRange")]
        public void InvalidSeparateEngineeringRangeIdentifiesTheOffendingMember(string annotation, string pointer)
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"properties\":{\"speed\":{\"type\":\"number\",\"@type\":\"uav:separateEngineeringRange\"," +
                "\"minimum\":0,\"maximum\":100,\"uav:instrumentRange\":{\"minimum\":0,\"maximum\":100}," +
                "\"uav:euRange\":" +
                annotation +
                "}}");

            Assert.That(result.Success, Is.False);
            Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Code == WotDiagnosticCode.InvalidRangeValue &&
                diagnostic.Location?.JsonPointer == "/properties/speed/" + pointer), Is.True);
        }

        [Test]
        public void ReversedInstrumentRangeIsReported()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"properties\":{\"speed\":{\"type\":\"number\"," +
                "\"uav:instrumentRange\":{\"minimum\":10,\"maximum\":-10}}}");

            Assert.That(
                result.Diagnostics.Any(d => d.Code == WotDiagnosticCode.InvalidRangeValue),
                Is.True);
        }

        [Test]
        public void EngineeringRangeOutsideTheInstrumentRangeIsReported()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"properties\":{\"speed\":{\"type\":\"number\"," +
                "\"minimum\":-100,\"maximum\":5000," +
                "\"uav:instrumentRange\":{\"minimum\":-50,\"maximum\":4200}}}");

            Assert.That(
                result.Diagnostics.Any(d => d.Code == WotDiagnosticCode.InvalidRangeValue),
                Is.True,
                "An engineering range outside what the instrument can measure is " +
                "not a fact about any instrument.");
        }

        [Test]
        public void NestedEngineeringRangeInsideTheInstrumentRangeIsAccepted()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"properties\":{\"speed\":{\"type\":\"number\"," +
                "\"minimum\":0,\"maximum\":3600," +
                "\"uav:instrumentRange\":{\"minimum\":-50,\"maximum\":4200}}}");

            Assert.That(
                result.Diagnostics.Any(d => d.Code == WotDiagnosticCode.InvalidRangeValue),
                Is.False,
                WotAnalogTestData.Describe(result.Diagnostics));
        }

        [Test]
        public void InstrumentRangeThatIsNotAnObjectIsReported()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"properties\":{\"speed\":{\"type\":\"number\"," +
                "\"uav:instrumentRange\":[0,10]}}");

            Assert.That(
                result.Diagnostics.Any(d => d.Code == WotDiagnosticCode.InvalidRangeValue),
                Is.True);
        }

        [Test]
        public void EngineeringUnitsWithoutAUnitIdIsReported()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"properties\":{\"speedUnit\":{\"type\":\"string\"," +
                "\"uav:engineeringUnits\":{" +
                "\"namespaceUri\":\"" +
                WotAnalogTestData.UnitAuthority +
                "\"," +
                "\"displayName\":\"rpm\"}}}");

            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.InvalidEngineeringUnits),
                Is.True,
                "A display string alone is lossy.");
        }

        [Test]
        public void EngineeringUnitsWithAFractionalUnitIdIsReported()
        {
            WotConversionResult<UANodeSet> result = Convert(
                "\"properties\":{\"speedUnit\":{\"type\":\"string\"," +
                "\"uav:engineeringUnits\":{" +
                "\"namespaceUri\":\"" +
                WotAnalogTestData.UnitAuthority +
                "\"," +
                "\"unitId\":1.5,\"displayName\":\"rpm\"}}}");

            Assert.That(
                result.Diagnostics.Any(d =>
                    d.Code == WotDiagnosticCode.InvalidEngineeringUnits),
                Is.True);
        }

        /// <summary>
        /// Verifies that a unit model with component declarations projects its unit pointer and ranges.
        /// </summary>
        [Test]
        public async Task AUnitModelWithComponentDeclarationsProjectsItsUnitPointerAndRangesAsync()
        {
            using WotDocument document = ReadUnitModelWithComponentDeclaration();

            WotConversionResult<UANodeSet> result =
                await WotSpecExampleResolver.ConvertAsync(document).ConfigureAwait(false);

            Assert.That(
                result.Diagnostics.Where(d => d.Severity == WotDiagnosticSeverity.Error),
                Is.Empty,
                WotAnalogTestData.Describe(result.Diagnostics));
            Assert.That(result.Value, Is.Not.Null);

            UAVariable pumpSpeed = Variables(result.Value!)
                .Single(v => v.BrowseName!.EndsWith(":PumpSpeed", StringComparison.Ordinal));
            UAVariable unit = Children(result.Value!, pumpSpeed.NodeId!)
                .Single(v => v.BrowseName == "EngineeringUnits");
            UAVariable instrument = Children(result.Value!, pumpSpeed.NodeId!)
                .Single(v => v.BrowseName == "InstrumentRange");
            Assert.Multiple(() =>
            {
                Assert.That(unit.DataType, Is.EqualTo("i=887"));
                Assert.That(
                    unit.Value!.InnerXml,
                    Does.Contain("<uax:UnitId>5340017</uax:UnitId>"));
                Assert.That(Children(result.Value!, pumpSpeed.NodeId!).Any(v => v.BrowseName == "EURange"), Is.False);
                Assert.That(
                    instrument.Value!.InnerXml,
                    Does.Contain("<uax:High>4200</uax:High>"));
            });
        }

        /// <summary>
        /// Verifies that a unit model with component declarations imports as a node set.
        /// </summary>
        [Test]
        public async Task AUnitModelWithComponentDeclarationsImportsAsANodeSetAsync()
        {
            using WotDocument document = ReadUnitModelWithComponentDeclaration();

            // The example links its event affordances to the definitions
            // example 27 declares, so converting it is converting a document
            // set: the resolver is the set, and nothing is fetched.
            WotConversionResult<UANodeSet> result =
                await WotSpecExampleResolver.ConvertAsync(document).ConfigureAwait(false);

            Assert.That(
                result.Diagnostics.Where(d => d.Severity == WotDiagnosticSeverity.Error),
                Is.Empty,
                WotAnalogTestData.Describe(result.Diagnostics));

            UANodeSet nodeSet = result.Value!;
            using var stream = new System.IO.MemoryStream();
            nodeSet.Write(stream);
            stream.Position = 0;
            var reread = UANodeSet.Read(stream);

            Assert.That(reread, Is.Not.Null);
            Assert.That(reread!.Items!.OfType<UAObject>().Any(instance =>
                instance.BrowseName!.EndsWith(":Impeller", StringComparison.Ordinal) &&
                instance.References!.Any(reference => reference.ReferenceType == "HasTypeDefinition")), Is.True);
        }

        /// <summary>
        /// Verifies that the pinned legacy model does not turn a component type into an instance.
        /// </summary>
        [Test]
        public async Task ThePinnedLegacyModelDoesNotTurnAComponentTypeIntoAnInstanceAsync()
        {
            JsonObject model = JsonNode.Parse(ReadExample("02-thing-model-pump.jsonld"))!.AsObject();
            JsonObject component = model["links"]!.AsArray().OfType<JsonObject>()
                .Single(link => link["rel"]?.GetValue<string>() == "ua:HasComponent");
            Assert.That(component.Remove("uav:declaration"), Is.True,
                "The current example declares the component; remove it only from this legacy negative fixture.");
            using var document = WotDocument.Parse(WotTestData.Utf8(model.ToJsonString()));
            WotConversionResult<UANodeSet> result =
                await WotSpecExampleResolver.ConvertAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.False);
            Assert.That(result.Diagnostics.Any(d =>
                d.Code == WotDiagnosticCode.ValidationError &&
                d.Message.Contains("uav:declaration", StringComparison.Ordinal)), Is.True);
        }

        private static WotDocument ReadUnitModelWithComponentDeclaration()
        {
            JsonObject model = JsonNode.Parse(ReadExample("02-thing-model-pump.jsonld"))!.AsObject();
            JsonObject component = model["links"]!.AsArray().OfType<JsonObject>()
                .Single(link => link["rel"]?.GetValue<string>() == "ua:HasComponent");
            component["uav:declaration"] = new JsonObject { ["uav:browseName"] = "pump:Impeller" };
            foreach (KeyValuePair<string, JsonNode?> property in model["properties"]!.AsObject())
            {
                property.Value!["@type"] = "uav:variable";
            }
            return WotDocument.Parse(WotTestData.Utf8(model.ToJsonString()));
        }

        private static string ModellingRuleOf(UANode node)
        {
            return node.References!
                .First(r => r.ReferenceType == "HasModellingRule" && r.IsForward)
                .Value!;
        }

        private static string TypeDefinitionOf(UANode node)
        {
            return node.References!
                .First(r => r.ReferenceType == "HasTypeDefinition" && r.IsForward)
                .Value!;
        }

        private static string ReferenceTypeTo(UANodeSet nodeSet, string owner, string target)
        {
            UANode node = nodeSet.Items!.First(n => n.NodeId == owner);
            return node.References!
                .First(r => r.IsForward && r.Value == target)
                .ReferenceType!;
        }

        internal static IEnumerable<UAVariable> Variables(UANodeSet nodeSet)
        {
            return nodeSet.Items!.OfType<UAVariable>();
        }

        internal static IEnumerable<UAVariable> Children(UANodeSet nodeSet, string owner)
        {
            return Variables(nodeSet).Where(v =>
                v.References is not null &&
                v.References.Any(r =>
                    !r.IsForward &&
                    r.Value == owner &&
                    (r.ReferenceType is "HasProperty" or "HasComponent")));
        }

        internal static byte[] ReadExample(string name)
        {
            return WotSpecExampleTests.ReadExample(name);
        }

        private static WotConversionResult<UANodeSet> Convert(string members)
        {
            using WotDocument document = ParseThingModel(members);
            return WotNodeSetConverter.ToNodeSetResult(document);
        }

        internal static WotDocument ParseThingModel(string members)
        {
            byte[] json = WotTestData.Utf8(
                "{\"@context\":[\"https://www.w3.org/2022/wot/td/v1.1\"," +
                "{\"uav\":\"http://opcfoundation.org/UA/WoT-Binding/\"," +
                "\"ua\":\"http://opcfoundation.org/UA/\"," +
                "\"qudt\":\"http://qudt.org/schema/qudt/\"," +
                "\"qudt-quantitykind\":\"http://qudt.org/vocab/quantitykind/\"," +
                "\"pump\":\"urn:test:pump\"}]," +
                "\"@type\":[\"tm:ThingModel\",\"uav:objectType\"]," +
                "\"title\":\"Pump\",\"uav:browseName\":\"pump:PumpType\"," +
                "\"uav:id\":\"nsu=urn:test:pump;i=1001\"," +
                members +
                "}");
            return WotDocument.Parse(json);
        }
    }
}
