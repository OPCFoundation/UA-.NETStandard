// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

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
    /// <summary>
    /// Contains tests for WoT projection schema reference.
    /// </summary>
    public sealed partial class WotProjectionSchemaReferenceTests
    {
        /// <summary>
        /// Verifies that predicate selection compares owner semantic identities.
        /// </summary>
        /// <param name="sameSpelling">The same-spelling flag for this test case.</param>
        [Test]
        public async Task PredicateSelectionComparesOwnerSemanticIdentities(
            [Values("@type", "uav:semanticId")] string predicate,
            [Values] bool sameSpelling)
        {
            JsonObject plan = Plan();
            plan["@context"] = new JsonArray("https://www.w3.org/2022/wot/td/v1.1",
                new JsonObject { ["ontology"] = "https://vocabulary.test/shared/" });
            plan["properties"] = new JsonObject();
            plan["uav:projects"]![0]!["uav:select"] = new JsonArray(
                new JsonObject { [predicate] = "ontology:Sensor" });
            JsonObject source = ContextReviewSource();
            string sourcePrefix = sameSpelling ? "ontology" : "sensor";
            source["@context"]!.AsArray().Add(new JsonObject
            {
                [sourcePrefix] = sameSpelling ? "https://vocabulary.test/other/" : "https://vocabulary.test/shared/"
            });
            source["properties"]!["Value"]![predicate] = predicate == "@type"
                ? new JsonArray("uav:variable", sourcePrefix + ":Sensor")
                : JsonValue.Create(sourcePrefix + ":Sensor");

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument view = result.Value.Required();

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            if (sameSpelling)
            {
                Assert.That(view.Properties, Is.Empty,
                    "Equal prefix spellings under different owner bindings must not select the source.");
            }
            else
            {
                Assert.That(view.Properties, Has.Count.EqualTo(1),
                    "Different prefix spellings for the same semantic identity must select the source.");
                Assert.That(view.Properties["Value"].GetProperty("uav:resolvedFrom").GetString(),
                    Is.EqualTo(SourceHref + "#/properties/Value"));
                Assert.That(view.Properties["Value"].GetProperty("uav:dataTypeId").GetString(), Is.EqualTo("i=11"));
                WotConversionResult<UANodeSet> native = WotNodeSetConverter.ToNodeSetResult(view);
                Assert.That(native.Success, Is.True, string.Join("; ", native.Diagnostics));
                UAVariable variable = native.Value.Required().Items.Required().OfType<UAVariable>().Single();
                Assert.That(variable.DataType, Is.EqualTo("i=11"));
                Assert.That(variable.ValueRank, Is.EqualTo(-1));
                QualifiedName name = QualifiedName.Parse(variable.BrowseName.Required());
                Assert.That(name.Name, Is.EqualTo("Reading"));
                Assert.That(native.Value.NamespaceUris.Required()[name.NamespaceIndex - 1], Is.EqualTo("urn:source"));
            }
        }

        /// <summary>
        /// Verifies that predicate selection retains filter and affordance scopes.
        /// </summary>
        /// <param name="matching">The matching flag for this test case.</param>
        [Test]
        public async Task PredicateSelectionRetainsFilterAndAffordanceScopes(
            [Values("@type", "uav:semanticId")] string predicate, [Values] bool matching)
        {
            JsonObject plan = Plan();
            plan["@context"] = DefinitionTimeContexts(new JsonObject
            {
                ["ontology"] = "https://host.test/unrelated/",
                ["uav:select"] = new JsonObject
                {
                    ["@id"] = "http://opcfoundation.org/UA/WoT-Binding/select",
                    ["@context"] = new JsonObject { ["ontology"] = "https://vocabulary.test/shared/" }
                }
            });
            plan["properties"] = new JsonObject();
            plan["uav:projects"]![0]!["uav:select"] = new JsonArray(
                new JsonObject { [predicate] = "ontology:Sensor" });
            JsonObject source = ContextReviewSource();
            source["@context"]!.AsArray().Add(new JsonObject { ["ontology"] = "https://source.test/unrelated/" });
            source["properties"]!["Value"]!["@context"] = new JsonObject
            {
                ["ontology"] = matching ? "https://vocabulary.test/shared/" : "https://vocabulary.test/other/"
            };
            source["properties"]!["Value"]![predicate] = predicate == "@type"
                ? new JsonArray("uav:variable", "ontology:Sensor")
                : JsonValue.Create("ontology:Sensor");

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument view = result.Value.Required();

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Properties.ContainsKey("Value"), Is.EqualTo(matching));
            Assert.That(view.Properties, Has.Count.EqualTo(matching ? 1 : 0));
        }

        /// <summary>
        /// Verifies that predicate filters compose kind semantic ID and all types.
        /// </summary>
        /// <param name="readable">The readable flag for this test case.</param>
        [Test]
        public async Task PredicateFiltersComposeKindSemanticIdAndAllTypes([Values] bool readable)
        {
            JsonObject plan = Plan();
            plan["@context"] = DefinitionTimeContexts(
                new JsonObject { ["filter"] = "https://vocabulary.test/" });
            plan["properties"] = new JsonObject();
            plan["uav:projects"]![0]!["uav:select"] = new JsonArray(
                new JsonObject
                {
                    ["uav:affordanceKind"] = "property",
                    ["uav:semanticId"] = "filter:Process",
                    ["@type"] = new JsonArray("filter:Sensor", "filter:Readable")
                },
                new JsonObject
                {
                    ["uav:affordanceKind"] = "action",
                    ["uav:semanticId"] = "filter:Reset",
                    ["@type"] = "filter:ResetType"
                });
            JsonObject source = ContextReviewSource();
            source["@context"]!.AsArray().Add(new JsonObject { ["model"] = "https://vocabulary.test/" });
            source["properties"]!["Value"]!["@type"] = readable
                ? new JsonArray("uav:variable", "model:Sensor", "model:Readable")
                : new JsonArray("uav:variable", "model:Sensor");
            source["properties"]!["Value"]!["uav:semanticId"] = "model:Process";
            source["properties"]!["WrongMeaning"] = source["properties"]!["Value"]!.DeepClone();
            source["properties"]!["WrongMeaning"]!["uav:semanticId"] = "model:OtherProcess";
            source["actions"] = new JsonObject
            {
                ["Reset"] = new JsonObject
                {
                    ["@type"] = new JsonArray("uav:method", "model:ResetType"),
                    ["uav:semanticId"] = "model:Reset",
                    ["forms"] = Forms("reset")
                },
                ["WrongKind"] = new JsonObject
                {
                    ["@type"] = new JsonArray("uav:method", "model:Sensor", "model:Readable"),
                    ["uav:semanticId"] = "model:Process",
                    ["forms"] = Forms("wrong-kind")
                }
            };

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument view = result.Value.Required();

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Properties.ContainsKey("Value"), Is.EqualTo(readable));
            Assert.That(view.Properties, Has.Count.EqualTo(readable ? 1 : 0));
            Assert.That(view.Actions, Has.Count.EqualTo(1));
            Assert.That(view.Actions["Reset"].GetProperty("uav:resolvedFrom").GetString(),
                Is.EqualTo(SourceHref + "#/actions/Reset"));
        }

        /// <summary>
        /// Verifies that unresolved predicate fails before source acquisition.
        /// </summary>
        /// <param name="emptySource">The empty-source flag for this test case.</param>
        [Test]
        public async Task UnresolvedPredicateFailsBeforeSourceAcquisition(
            [Values("@type", "uav:semanticId")] string predicate, [Values] bool emptySource)
        {
            JsonObject plan = Plan();
            plan["@context"] = new JsonArray(
                "https://www.w3.org/2022/wot/td/v1.1", "https://unacquired.test/context.jsonld");
            plan["properties"] = new JsonObject();
            plan["uav:projects"]![0]!["uav:select"] = new JsonArray(new JsonObject
            {
                ["uav:affordanceKind"] = "event",
                [predicate] = predicate == "@type" ? "Signal" : "unknown:Signal"
            });
            JsonObject source = ContextReviewSource();
            if (emptySource)
            {
                source["properties"] = new JsonObject();
            }
            var documents = new Mock<IWotThingResolver>(MockBehavior.Strict);
            documents.Setup(resolver => resolver.ResolveThingAsync(
                    SourceHref, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(source.ToJsonString())));
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(plan.ToJsonString()));

            WotConversionResult<WotDocument> result = await new WotProjectionResolver(documents.Object)
                .ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(view, Is.Null);
            Assert.That(result.Diagnostics.Any(item => item.Code == WotDiagnosticCode.ProjectionSelectorInvalid),
                Is.True, string.Join("; ", result.Diagnostics));
            documents.VerifyNoOtherCalls();
        }

        /// <summary>
        /// Verifies that decisive predicate match does not depend on unknown alternative type.
        /// </summary>
        /// <param name="reverse">The reverse flag for this test case.</param>
        [Test]
        public async Task DecisivePredicateMatchDoesNotDependOnUnknownAlternativeType(
            [Values("type-match", "filter-match", "unresolved")] string outcome, [Values] bool reverse)
        {
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject();
            var filters = new JsonArray(new JsonObject
            {
                ["@type"] = outcome == "type-match" ? "https://vocabulary.test/Sensor" : "https://vocabulary.test/Other"
            });
            if (outcome == "filter-match")
            {
                filters.Add(new JsonObject { ["uav:semanticId"] = "https://vocabulary.test/Process" });
            }
            plan["uav:projects"]![0]!["uav:select"] = filters;
            JsonObject source = ContextReviewSource();
            source["@context"]!.AsArray().Add("https://unacquired.test/context.jsonld");
            source["properties"]!["Value"]!["uav:semanticId"] = "https://vocabulary.test/Process";
            source["properties"]!["Value"]!["@type"] = reverse
                ? new JsonArray("https://vocabulary.test/Sensor", "Mystery")
                : new JsonArray("Mystery", "https://vocabulary.test/Sensor");

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            if (outcome == "unresolved")
            {
                Assert.That(result.Success, Is.False);
                Assert.That(view, Is.Null);
                Assert.That(result.Diagnostics.Any(item => item.Code == WotDiagnosticCode.ProjectionSelectorInvalid),
                    Is.True, string.Join("; ", result.Diagnostics));
                return;
            }
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties, Has.Count.EqualTo(1));
            JsonElement property = view.Properties["Value"];
            Assert.That(property.GetProperty("uav:resolvedFrom").GetString(),
                Is.EqualTo(SourceHref + "#/properties/Value"));
            Assert.That(property.GetProperty("@type").EnumerateArray().Select(item => item.GetString()),
                Does.Contain("Mystery"));
        }

        /// <summary>
        /// Verifies that predicate identity retains its definition time namespace.
        /// </summary>
        /// <param name="before">The before flag for this test case.</param>
        [Test]
        public async Task PredicateIdentityRetainsItsDefinitionTimeNamespace(
            [Values("@type", "uav:semanticId")] string predicate, [Values] bool before)
        {
            JsonObject plan = Plan();
            var contexts = DefinitionTimeContexts(new JsonObject { ["original"] = "https://vocabulary.test/shared/" });
            if (before)
            {
                contexts.Add(new JsonObject { ["selected"] = "original:" });
            }
            contexts.Add(new JsonObject { ["original"] = "https://vocabulary.test/later/" });
            if (!before)
            {
                contexts.Add(new JsonObject { ["selected"] = "original:" });
            }
            plan["@context"] = contexts;
            plan["properties"] = new JsonObject();
            plan["uav:projects"]![0]!["uav:select"] = new JsonArray(
                new JsonObject { [predicate] = "selected:Sensor" });
            JsonObject source = ContextReviewSource();
            source["properties"]!["Value"]![predicate] = predicate == "@type"
                ? new JsonArray("uav:variable", "https://vocabulary.test/shared/Sensor")
                : JsonValue.Create("https://vocabulary.test/shared/Sensor");

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument view = result.Value.Required();

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Properties.ContainsKey("Value"), Is.EqualTo(before));
            Assert.That(view.Properties, Has.Count.EqualTo(before ? 1 : 0));
        }

        /// <summary>
        /// Verifies that semantic predicate uses source location not endpoint base.
        /// </summary>
        /// <param name="endpoint">The endpoint flag for this test case.</param>
        [Test]
        public async Task SemanticPredicateUsesSourceLocationNotEndpointBase([Values] bool endpoint)
        {
            JsonObject plan = Plan();
            plan["id"] = "https://host.test/view.td.json";
            plan["base"] = "https://host.test/runtime/";
            plan["properties"] = new JsonObject();
            plan["uav:projects"]![0]!["uav:select"] = new JsonArray(new JsonObject
            {
                ["uav:semanticId"] = endpoint
                    ? "https://device.test/runtime/Role"
                    : "https://origin.test/models/Role"
            });
            JsonObject source = ContextReviewSource();
            source["properties"]!["Value"]!["uav:semanticId"] = "Role";

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument view = result.Value.Required();

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Properties.ContainsKey("Value"), Is.EqualTo(!endpoint));
            Assert.That(view.Properties, Has.Count.EqualTo(endpoint ? 0 : 1));
        }

        /// <summary>
        /// Verifies that type predicate uses its own vocabulary not the source vocabulary.
        /// </summary>
        /// <param name="explicitIdentity">The explicit-identity flag for this test case.</param>
        [Test]
        public async Task TypePredicateUsesItsOwnVocabularyNotTheSourceVocabulary([Values] bool explicitIdentity)
        {
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject();
            plan["uav:projects"]![0]!["uav:select"] = new JsonArray(new JsonObject
            {
                ["@type"] = explicitIdentity ? "https://www.w3.org/2019/wot/json-schema#Sensor" : "Sensor"
            });
            JsonObject source = ContextReviewSource();
            source["properties"]!["Value"]!["@type"] = new JsonArray("uav:variable", "Sensor");

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument view = result.Value.Required();

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Properties.ContainsKey("Value"), Is.EqualTo(explicitIdentity));
            Assert.That(view.Properties, Has.Count.EqualTo(explicitIdentity ? 1 : 0));
        }

        /// <summary>
        /// Matches expanded identities, not prefix spelling, superclass hints or a subset of the requested types.
        /// </summary>
        [TestCase("tag:Sensor", null)]
        [TestCase("tag:Sensor", "tag:Calibrated")]
        [TestCase("tag:Calibrated", "tag:Sensor")]
        [TestCase("tag:Unknown", null)]
        public async Task PropertyPredicatesSelectExactExpandedTypeSetsAsync(string first, string? second)
        {
            JsonObject plan = SelectionPlan();
            plan["uav:projects"]![0]!["uav:select"] = new JsonArray(new JsonObject
            {
                ["uav:affordanceKind"] = "property",
                ["@type"] = second is null ? JsonValue.Create(first) : new JsonArray(first, second)
            });

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, SelectionSource()).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            string[] expected = first == "tag:Unknown" ? [] : second is null ? ["speed", "pressure"] : ["speed"];
            Assert.That(view.Required().Properties.Keys, Is.EquivalentTo(expected));
            Assert.That(view.Actions, Is.Empty);
            Assert.That(view.Events, Is.Empty);
            foreach (string key in expected)
            {
                Assert.That(view.Properties[key].GetProperty("uav:resolvedFrom").GetString(),
                    Is.EqualTo(SourceHref + "#/properties/" + key));
            }
        }

        /// <summary>
        /// Establishes the full input map before restricting events by kind, type, or an alternative property filter.
        /// </summary>
        [TestCase("all")]
        [TestCase("kind")]
        [TestCase("type")]
        [TestCase("typed")]
        [TestCase("combined")]
        public async Task EventAndCombinedPredicatesKeepOnlyMatchingMembersAsync(string selection)
        {
            JsonObject plan = SelectionPlan();
            JsonNode manifest = plan["uav:projects"]![0]!;
            if (selection == "all")
            {
                manifest["uav:selectAll"] = true;
            }
            else
            {
                var events = new JsonObject();
                if (selection != "type")
                {
                    events["uav:affordanceKind"] = "event";
                }
                if (selection != "kind")
                {
                    events["@type"] = "uav:eventType";
                }
                var filters = new JsonArray(events);
                if (selection == "combined")
                {
                    filters.Insert(0, new JsonObject
                    {
                        ["uav:affordanceKind"] = "property",
                        ["@type"] = new JsonArray("tag:Sensor", "tag:Calibrated")
                    });
                }
                manifest["uav:select"] = filters;
            }

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, SelectionSource()).ConfigureAwait(false);
            using WotDocument? view = result.Value;
            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            string[] properties = selection switch
            {
                "all" => ["speed", "pressure", "offset", "optical", "foreign"],
                "combined" => ["speed"],
                _ => []
            };
            string[] actions = selection == "all" ? ["reset"] : [];
            string[] eventNames = selection is "all" or "kind" ? ["tick", "limit", "pulse"] : ["tick", "limit"];
            Assert.That(view.Required().Properties.Keys, Is.EquivalentTo(properties));
            Assert.That(view.Actions.Keys, Is.EquivalentTo(actions));
            Assert.That(view.Events.Keys, Is.EquivalentTo(eventNames));
            foreach (string name in properties)
            {
                Assert.That(view.Properties[name].GetProperty("uav:resolvedFrom").GetString(),
                    Is.EqualTo(SourceHref + "#/properties/" + name));
            }
            foreach (string name in eventNames)
            {
                JsonElement member = view.Events[name];
                Assert.That(member.GetProperty("uav:resolvedFrom").GetString(),
                    Is.EqualTo(SourceHref + "#/events/" + name));
                Assert.That(member.TryGetProperty("@type", out JsonElement marker), Is.EqualTo(name != "pulse"));
                if (name != "pulse")
                {
                    Assert.That(marker.GetString(), Is.EqualTo("uav:eventType"));
                }
                Assert.That(member.TryGetProperty("uav:conditionTypeId", out _), Is.EqualTo(name == "limit"));
            }
            JsonElement alarm = view.Events["limit"];
            Assert.That(alarm.GetProperty("uav:conditionType").GetString(), Is.EqualTo("ua:LimitAlarmType"));
            Assert.That(alarm.GetProperty("uav:conditionTypeId").GetString(), Is.EqualTo("i=2955"));
            JsonElement occurrence = alarm.GetProperty("data").GetProperty("properties").GetProperty("EventId");
            Assert.That(occurrence.GetProperty("uav:dataTypeId").GetString(), Is.EqualTo("i=15"));
            Assert.That(occurrence.GetProperty("uav:valueRank").GetInt32(), Is.EqualTo(ValueRanks.Scalar));

            if (selection == "typed")
            {
                WotConversionResult<UANodeSet> native = WotNodeSetConverter.ToNodeSetResult(view);
                Assert.That(native.Success, Is.True, string.Join("; ", native.Diagnostics));
                var bases = native.Value.Required().Items.Required().OfType<UAObjectType>().ToDictionary(
                    type => QualifiedName.Parse(type.BrowseName.Required()).Name!,
                    type => type.References.Required()
                        .Single(r => !r.IsForward && r.ReferenceType == "HasSubtype").Value);
                Assert.That(bases["tick"], Is.EqualTo("i=2041"));
                Assert.That(bases["limit"], Is.EqualTo("i=2955"));
            }
        }

        /// <summary>
        /// An extra predicate cannot be silently discarded even when the remaining filters would match.
        /// </summary>
        [Test]
        public async Task UnknownPredicateRejectsTheEntirePlanBeforeAcquisitionAsync()
        {
            JsonObject plan = SelectionPlan();
            plan["uav:projects"]![0]!["uav:select"] = new JsonArray(
                new JsonObject { ["uav:affordanceKind"] = "event" },
                new JsonObject { ["@type"] = "tag:Sensor", ["uav:includeSubtypes"] = true });
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(plan.ToJsonString()));
            var documents = new Mock<IWotThingResolver>(MockBehavior.Strict);

            WotConversionResult<WotDocument> result = await new WotProjectionResolver(documents.Object)
                .ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(view, Is.Null);
            WotDiagnostic error = result.Diagnostics.Single();
            Assert.That(error.Severity, Is.EqualTo(WotDiagnosticSeverity.Error));
            Assert.That(error.Code, Is.EqualTo(WotDiagnosticCode.ProjectionSelectorInvalid));
            Assert.That(error.Location?.Reference, Is.EqualTo("p"));
            Assert.That(error.Message, Does.Contain("uav:includeSubtypes"));
            documents.VerifyNoOtherCalls();
        }

        private static JsonObject SelectionPlan()
        {
            JsonObject plan = Plan();
            plan.Remove("properties");
            plan["@context"] = DefinitionTimeContexts(new JsonObject
            {
                ["tag"] = "https://vocabulary.test/instruments/",
                ["ua"] = "http://opcfoundation.org/UA/",
                ["uav"] = "http://opcfoundation.org/UA/WoT-Binding/"
            });
            return plan;
        }

        private static JsonObject SelectionSource()
        {
            JsonObject source = Source();
            source["@context"] = DefinitionTimeContexts(new JsonObject
            {
                ["tag"] = "https://vocabulary.test/unrelated/",
                ["model"] = "https://vocabulary.test/instruments/",
                ["rdfs"] = "http://www.w3.org/2000/01/rdf-schema#",
                ["ua"] = "http://opcfoundation.org/UA/",
                ["uav"] = "http://opcfoundation.org/UA/WoT-Binding/"
            });
            source["properties"] = new JsonObject
            {
                ["speed"] = new JsonObject
                {
                    ["@type"] = new JsonArray("model:Sensor", "model:Calibrated"), ["forms"] = Forms("speed")
                },
                ["pressure"] = new JsonObject { ["@type"] = "model:Sensor", ["forms"] = Forms("pressure") },
                ["offset"] = new JsonObject { ["@type"] = "model:Calibrated", ["forms"] = Forms("offset") },
                ["optical"] = new JsonObject
                {
                    ["@type"] = "model:OpticalSensor",
                    ["rdfs:subClassOf"] = "model:Sensor",
                    ["forms"] = Forms("optical")
                },
                ["foreign"] = new JsonObject { ["@type"] = "tag:Sensor", ["forms"] = Forms("foreign") }
            };
            source["actions"] = new JsonObject
            {
                ["reset"] = new JsonObject
                {
                    ["@type"] = new JsonArray("model:Sensor", "model:Calibrated"), ["forms"] = Forms("reset")
                }
            };
            source["events"] = new JsonObject
            {
                ["tick"] = new JsonObject { ["@type"] = "uav:eventType", ["forms"] = Forms("tick") },
                ["limit"] = new JsonObject
                {
                    ["@type"] = "uav:eventType",
                    ["uav:conditionType"] = "ua:LimitAlarmType",
                    ["uav:conditionTypeId"] = "i=2955",
                    ["forms"] = Forms("limit"),
                    ["data"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["EventId"] = new JsonObject
                            {
                                ["type"] = "string", ["contentEncoding"] = "base64",
                                ["uav:dataTypeId"] = "i=15", ["uav:valueRank"] = -1
                            }
                        }
                    }
                },
                ["pulse"] = new JsonObject { ["forms"] = Forms("pulse") }
            };
            return source;
        }
    }
}
