// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Wot;

namespace Opc.Ua.Types.Tests.Wot
{
    /// <summary>
    /// Contains tests for WoT projection dependency.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    public sealed class WotProjectionDependencyTests
    {
        /// <summary>
        /// Verifies that selected value carries its unit or reuses its selected rename.
        /// </summary>
        /// <param name="selectUnit">The select-unit flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SelectedValueCarriesItsUnitOrReusesItsSelectedRename(bool selectUnit)
        {
            JsonObject source = Source("rpm");
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };
            if (selectUnit)
            {
                plan["properties"]!["speedUnit"] = Select("/properties/Unit");
            }
            string original = source.ToJsonString();

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            string name = selectUnit ? "speedUnit" : "Unit";
            Assert.That(view.Required().Properties.Keys, Is.EquivalentTo(["speed", name]));
            Assert.That(view.Properties["speed"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/" + name));
            Assert.That(view.Properties[name].GetProperty("const").GetString(), Is.EqualTo("rpm"));
            Assert.That(view.Properties[name].GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo("https://device.test/Unit"));
            Assert.That(view.Properties[name].GetProperty("wot:resolvedFrom").GetString(),
                Is.EqualTo(SourceHref + "#/properties/Unit"));
            Assert.That(source.ToJsonString(), Is.EqualTo(original));
        }

        /// <summary>
        /// Verifies that a carried unit dependency is support-only and a selected one is not.
        /// </summary>
        /// <param name="selectUnit">The select-unit flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CarriedUnitDependencyIsSupportOnlyUnlessExplicitlySelected(bool selectUnit)
        {
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };
            if (selectUnit)
            {
                plan["properties"]!["speedUnit"] = Select("/properties/Unit");
            }

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, Source("rpm")).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            string name = selectUnit ? "speedUnit" : "Unit";
            Assert.That(view.Required().IsSupportOnly(WotAffordanceKind.Property, "speed"), Is.False);
            Assert.That(view.IsSupportOnly(WotAffordanceKind.Property, name), Is.EqualTo(!selectUnit));
            Assert.That(view.Properties.ContainsKey(name), Is.True,
                "The unit dependency stays in the resolved document either way.");
            Assert.That(view.Properties["speed"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/" + name));
        }

        /// <summary>
        /// Verifies that the support-only query is collection-qualified and false for unresolved documents.
        /// </summary>
        [Test]
        public async Task SupportOnlyQueryIsQualifiedByKindAndAbsentOnPlainDocuments()
        {
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, Source("rpm")).ConfigureAwait(false);
            using WotDocument? view = result.Value;
            using var plain = WotDocument.Parse(Encoding.UTF8.GetBytes(Source("rpm").ToJsonString()));

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().IsSupportOnly(WotAffordanceKind.Property, "Unit"), Is.True);
            Assert.That(view.IsSupportOnly(WotAffordanceKind.Action, "Unit"), Is.False);
            Assert.That(view.IsSupportOnly(WotAffordanceKind.Event, "Unit"), Is.False);
            Assert.That(view.IsSupportOnly(WotAffordanceKind.Property, "Missing"), Is.False);
            Assert.That(plain.IsSupportOnly(WotAffordanceKind.Property, "Unit"), Is.False);
        }

        /// <summary>
        /// Verifies that an outer projection selecting only a value from an inner projection keeps the
        /// inner projection's unit as support-only, while an outer select-all makes everything explicit.
        /// </summary>
        /// <param name="selectAll">Whether the outer projection selects all affordances of the inner one.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task NestedProjectionKeepsSupportOnlyUnlessTheOuterSelectsAll(bool selectAll)
        {
            const string innerHref = "https://origin.test/inner.projection.json";
            JsonObject inner = Plan();
            inner["id"] = "urn:projection:inner";
            inner["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };
            JsonObject outer = Plan();
            outer["id"] = "urn:projection:outer";
            var entry = (JsonObject)outer["wot:projects"]![0]!;
            entry["href"] = innerHref;
            entry["type"] = "application/td+json";
            if (selectAll)
            {
                entry["wot:selectAll"] = true;
            }
            else
            {
                outer["properties"] = new JsonObject
                {
                    ["rate"] = new JsonObject { ["wot:ref"] = innerHref + "#/properties/speed" }
                };
            }
            var sources = new Dictionary<string, JsonObject>
            {
                [SourceHref] = Source("rpm"),
                [innerHref] = inner
            };

            WotConversionResult<WotDocument> result = await ResolveAsync(outer, sources).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            WotDocument resolvedView = view.Required();
            List<string> supportOnly = resolvedView.Properties.Keys
                .Where(key => resolvedView.IsSupportOnly(WotAffordanceKind.Property, key))
                .ToList();
            Assert.That(resolvedView.Properties, Has.Count.EqualTo(2), "The unit dependency stays in the JSON.");
            if (selectAll)
            {
                Assert.That(supportOnly, Is.Empty);
                return;
            }
            Assert.That(supportOnly, Has.Count.EqualTo(1));
            Assert.That(view.Properties.ContainsKey("rate"), Is.True);
            Assert.That(supportOnly.Contains("rate"), Is.False);
            Assert.That(view.Properties["rate"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/" + supportOnly[0]));
            Assert.That(view.Properties[supportOnly[0]].GetProperty("const").GetString(), Is.EqualTo("rpm"));
        }

        /// <summary>
        /// Verifies that the support-only query rejects a null affordance name.
        /// </summary>
        [Test]
        public void SupportOnlyQueryRejectsANullName()
        {
            using var plain = WotDocument.Parse(Encoding.UTF8.GetBytes(Source("rpm").ToJsonString()));

            Assert.That(() => plain.IsSupportOnly(WotAffordanceKind.Property, null!),
                Throws.TypeOf<ArgumentNullException>());
        }

        /// <summary>
        /// Verifies that unit support cannot overwrite authored selections or their generated name lookalikes.
        /// </summary>
        [Test]
        public async Task UnitSupportCannotOverwriteAuthoredSelectionsOrTheirGeneratedNameLookalikes()
        {
            const string stem = "q:d:cA:L3Byb3BlcnRpZXMvVW5pdA";
            JsonObject source = Source("rpm");
            source["properties"]!["Other"] = Property("string", "%", "Other");
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject
            {
                ["speed"] = Select("/properties/Value"),
                ["Unit"] = Select("/properties/Other"),
                [stem] = Select("/properties/Other")
            };

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties, Has.Count.EqualTo(4));
            Assert.That(view.Properties["speed"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/" + stem + ":1"));
            Assert.That(view.Properties[stem + ":1"].GetProperty("const").GetString(), Is.EqualTo("rpm"));
            Assert.That(view.Properties["Unit"].GetProperty("const").GetString(), Is.EqualTo("%"));
            Assert.That(view.Properties[stem].GetProperty("const").GetString(), Is.EqualTo("%"));
        }

        /// <summary>
        /// Verifies that same named dependencies from different sources retain their source identity.
        /// </summary>
        /// <param name="reverseMembers">The reverse-members flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SameNamedDependenciesFromDifferentSourcesRetainTheirSourceIdentity(bool reverseMembers)
        {
            const string secondHref = "https://origin.test/other.td.json";
            JsonObject first = Source("C");
            JsonObject second = Source("F");
            second["id"] = secondHref;
            JsonObject plan = Plan();
            ((JsonArray)plan["wot:projects"]!).Add(new JsonObject
            {
                ["wot:sourceName"] = "q",
                ["href"] = secondHref,
                ["type"] = "application/td+json"
            });
            var selected = new JsonObject();
            foreach (string name in (string[])(reverseMembers ? ["right", "left"] : ["left", "right"]))
            {
                selected[name] = new JsonObject
                {
                    ["wot:ref"] = (name == "left" ? SourceHref : secondHref) + "#/properties/Value"
                };
            }
            plan["properties"] = selected;

            WotConversionResult<WotDocument> result = await ResolveAsync(plan,
                new Dictionary<string, JsonObject> { [SourceHref] = first, [secondHref] = second }).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties["left"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/Unit"));
            Assert.That(view.Properties["right"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/q:d:cQ:L3Byb3BlcnRpZXMvVW5pdA"));
            Assert.That(view.Properties["Unit"].GetProperty("const").GetString(), Is.EqualTo("C"));
            Assert.That(view.Properties["q:d:cQ:L3Byb3BlcnRpZXMvVW5pdA"].GetProperty("const").GetString(), Is.EqualTo("F"));
        }

        /// <summary>
        /// Verifies that one source location cannot supply conflicting dependency definitions.
        /// </summary>
        /// <param name="changed">The changed flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task OneSourceLocationCannotSupplyConflictingDependencyDefinitions(bool changed)
        {
            JsonObject first = Source("C");
            JsonObject second = Source(changed ? "F" : "C");
            JsonObject plan = Plan();
            plan["wot:projects"]![0]!["wot:selectAll"] = true;
            plan["wot:projects"]![0]!["wot:namePrefix"] = "left";
            ((JsonArray)plan["wot:projects"]!).Add(new JsonObject
            {
                ["wot:sourceName"] = "q",
                ["href"] = SourceHref,
                ["type"] = "application/td+json",
                ["wot:selectAll"] = true,
                ["wot:namePrefix"] = "right"
            });
            var sources = new Mock<IWotThingResolver>(MockBehavior.Strict);
            sources.SetupSequence(resolver => resolver.ResolveThingAsync(
                    SourceHref, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(first.ToJsonString())))
                .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(second.ToJsonString(
                    new JsonSerializerOptions { WriteIndented = true }))));
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(plan.ToJsonString()));
            var resolver = new WotProjectionResolver(sources.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.EqualTo(!changed), string.Join("; ", result.Diagnostics));
            if (changed)
            {
                Assert.That(result.Value, Is.Null);
                Assert.That(result.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotDiagnosticCode.ProjectionSourceUnresolved), Is.True);
            }
            else
            {
                Assert.That(view.Required().Properties, Has.Count.EqualTo(4));
                Assert.That(view.Properties["rightValue"].GetProperty("uav:unitProperty").GetString(),
                    Is.EqualTo("/properties/leftUnit"));
                Assert.That(view.Properties["leftUnit"].GetProperty("const").GetString(), Is.EqualTo("C"));
            }
            sources.Verify(source => source.ResolveThingAsync(
                SourceHref, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        /// <summary>
        /// Verifies that selected and supporting dependencies retain the original URI and pointer.
        /// </summary>
        /// <param name="selected">The selected flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SelectedAndSupportingDependenciesRetainTheOriginalProvenance(bool selected)
        {
            JsonObject source = Source("rpm");
            source["properties"]!["Unit"]!["wot:resolvedFrom"] =
                "./original.td.json?edition=2#/properties/line~1unit~0%25";
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };
            if (selected)
            {
                plan["properties"]!["selectedUnit"] = Select("/properties/Unit");
            }

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            string name = selected ? "selectedUnit" : "Unit";
            Assert.That(view.Required().Properties[name].GetProperty("wot:resolvedFrom").GetString(),
                Is.EqualTo("https://origin.test/original.td.json?edition=2#/properties/line~1unit~0%25"));
            Assert.That(view.Properties["speed"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/" + name));
        }

        /// <summary>
        /// Verifies that a nested projection preserves original provenance and keeps local definitions distinct.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task OriginalProvenanceSurvivesNestedSupportingImports(bool bulk)
        {
            const string innerHref = "https://plans.test/nested/inner.json";
            const string unitOrigin = "https://archive.test/edition.td.json#/properties/line~1unit";
            JsonObject source = Source("rpm");
            source["properties"]!["Unit"]!["wot:resolvedFrom"] = unitOrigin;
            source["properties"]!["Value"]!["tm:ref"] = "./models/measure.tm.json#/properties/baseValue";
            JsonObject inner = Plan();
            inner["properties"] = new JsonObject { ["innerSpeed"] = Select("/properties/Value") };
            JsonObject plan = Plan();
            plan["base"] = "https://publish.test/views/";
            JsonNode entry = plan["wot:projects"]![0]!;
            entry["href"] = innerHref;
            plan["properties"] = new JsonObject
            {
                ["Unit"] = Property("string", "local", "https://owner.test/unit")
            };
            if (bulk)
            {
                entry["wot:selectAll"] = true;
                entry["wot:namePrefix"] = "outer";
            }
            else
            {
                plan["properties"]!["speed"] = new JsonObject
                {
                    ["wot:ref"] = innerHref + "#/properties/innerSpeed"
                };
            }
            string original = source.ToJsonString();

            WotConversionResult<WotDocument> result = await ResolveAsync(
                plan, new Dictionary<string, JsonObject> { [SourceHref] = source, [innerHref] = inner })
                .ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            JsonElement speed = view.Required().Properties[bulk ? "outerInnerSpeed" : "speed"];
            string supportPointer = speed.GetProperty("uav:unitProperty").GetString()!;
            Assert.That(supportPointer, Does.StartWith("/properties/").And.Not.EqualTo("/properties/Unit"));
            string supportName = supportPointer["/properties/".Length..];
            Assert.That(speed.GetProperty("wot:resolvedFrom").GetString(),
                Is.EqualTo(SourceHref + "#/properties/Value"));
            Assert.That(speed.GetProperty("tm:ref").GetString(),
                Is.EqualTo("https://origin.test/models/measure.tm.json#/properties/baseValue"));
            Assert.That(view.Properties[supportName].GetProperty("wot:resolvedFrom").GetString(),
                Is.EqualTo(unitOrigin));
            Assert.That(view.IsSupportOnly(WotAffordanceKind.Property, supportName), Is.EqualTo(!bulk));
            Assert.That(view.Properties["Unit"].TryGetProperty("wot:resolvedFrom", out _), Is.False);
            Assert.That(source.ToJsonString(), Is.EqualTo(original));
        }

        /// <summary>
        /// Verifies that malformed original provenance cannot be replaced by a false origin.
        /// </summary>
        [TestCase("null")]
        [TestCase("42")]
        [TestCase("\"\"")]
        [TestCase("[]")]
        [TestCase("\"https://archive.test/edition.td.json\"")]
        [TestCase("\"https://archive.test/edition.td.json#not-a-pointer\"")]
        [TestCase("\"https://archive.test/edition.td.json#/properties/bad%0X\"")]
        [TestCase("\"https://archive.test/edition.td.json#/properties/bad~2\"")]
        public async Task MalformedOriginalProvenanceCannotBeReplacedByAFalseOrigin(string provenance)
        {
            JsonObject source = Source("rpm");
            source["properties"]!["Unit"]!["wot:resolvedFrom"] = JsonNode.Parse(provenance);
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionSourceUnresolved &&
                diagnostic.Severity == WotDiagnosticSeverity.Error), Is.True);
        }

        /// <summary>
        /// Verifies that finite recursive unit dependencies are carried once without reverse expansion.
        /// </summary>
        [Test]
        public async Task FiniteRecursiveUnitDependenciesAreCarriedOnceWithoutReverseExpansion()
        {
            JsonObject source = Source("rpm");
            source["properties"]!["Unit"]!["uav:unitProperty"] = "/properties/Other";
            source["properties"]!["Other"] = Property("string", "label", "Other");
            source["properties"]!["Other"]!["uav:unitProperty"] = "/properties/Unit";
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };

            WotConversionResult<WotDocument> result = await ResolveAsync(
                plan, source, new WotNodeSetConverterOptions { MaxNodeCount = 3 }).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties.Keys, Is.EquivalentTo(s_recursiveUnitMembers));
            Assert.That(view.Properties["Unit"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/Other"));
            Assert.That(view.Properties["Other"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/Unit"));
        }

        /// <summary>
        /// Verifies that opaque reference lookalikes are not dependencies or rewrite targets.
        /// </summary>
        [Test]
        public async Task OpaqueReferenceLookalikesAreNotDependenciesOrRewriteTargets()
        {
            JsonObject source = Source("rpm");
            source["properties"]!["Value"]!["uav:metadata"] = new JsonObject
            {
                ["uav:unitProperty"] = "/properties/Missing",
                ["uav:actsOn"] = "Missing"
            };
            source["properties"]!["Unit"]!["const"] = "/properties/Missing";
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties["speed"].GetProperty("uav:metadata")
                .GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo("/properties/Missing"));
            Assert.That(view.Properties["Unit"].GetProperty("const").GetString(), Is.EqualTo("/properties/Missing"));
            Assert.That(view.Properties, Has.Count.EqualTo(2));
            Assert.That(view.Events, Is.Empty);
        }

        /// <summary>
        /// Verifies that unit dependency pointers retain canonical escaping.
        /// </summary>
        [TestCase("unit/name", "/properties/unit~1name")]
        [TestCase("unit~name", "/properties/unit~0name")]
        public async Task UnitDependencyPointersRetainCanonicalEscaping(string name, string pointer)
        {
            JsonObject source = Source("rpm");
            source["properties"]![name] = source["properties"]!["Unit"]!.DeepClone();
            ((JsonObject)source["properties"]!).Remove("Unit");
            source["properties"]!["Value"]!["uav:unitProperty"] = pointer;
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties["speed"].GetProperty("uav:unitProperty").GetString(),
                Is.EqualTo(pointer));
            Assert.That(view.Properties[name].GetProperty("const").GetString(), Is.EqualTo("rpm"));
        }

        /// <summary>
        /// Verifies that invalid unit dependencies fail without a partial resolved result.
        /// </summary>
        [TestCase("null")]
        [TestCase("42")]
        [TestCase("\"/properties/Missing\"")]
        [TestCase("\"/properties/Value\"")]
        [TestCase("\"/properties/Unit/type\"")]
        [TestCase("\"/properties/unit~2\"")]
        public async Task InvalidUnitDependenciesFailWithoutAPartialResolvedResult(string pointer)
        {
            JsonObject source = Source("rpm");
            source["properties"]!["unit~2"] = Property("string", "bad canonical escape", "bad");
            source["properties"]!["Value"]!["uav:unitProperty"] = JsonNode.Parse(pointer);
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Code == WotDiagnosticCode.InvalidUnitPointer &&
                diagnostic.Severity == WotDiagnosticSeverity.Error), Is.True, string.Join("; ", result.Diagnostics));
        }

        /// <summary>
        /// Verifies that unit dependency must still be string valued.
        /// </summary>
        [Test]
        public async Task UnitDependencyMustStillBeStringValued()
        {
            JsonObject source = Source("rpm");
            source["properties"]!["Unit"]!["type"] = "number";
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Code == WotDiagnosticCode.InvalidUnitPointer),
                Is.True);
        }

        /// <summary>
        /// Verifies that selected condition action carries its own event without reverse expanding actions.
        /// </summary>
        /// <param name="selectEvent">The select-event flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task SelectedConditionActionCarriesItsOwnEventWithoutReverseExpandingActions(bool selectEvent)
        {
            JsonObject source = Source("rpm");
            source["events"] = new JsonObject
            {
                ["alarm"] = new JsonObject
                {
                    ["uav:conditionType"] = "ua:AlarmConditionType",
                    ["forms"] = Forms("alarm"),
                    ["data"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["EventId"] = new JsonObject { ["type"] = "string", ["contentEncoding"] = "base64" }
                        }
                    }
                }
            };
            source["actions"] = new JsonObject
            {
                ["enable"] = new JsonObject
                {
                    ["uav:conditionAction"] = "Enable",
                    ["uav:actsOn"] = "alarm",
                    ["forms"] = Forms("enable")
                },
                ["disable"] = new JsonObject
                {
                    ["uav:conditionAction"] = "Disable",
                    ["uav:actsOn"] = "alarm",
                    ["forms"] = Forms("disable")
                }
            };
            JsonObject plan = Plan();
            plan["actions"] = new JsonObject { ["enablePump"] = Select("/actions/enable") };
            if (selectEvent)
            {
                plan["events"] = new JsonObject { ["pumpAlarm"] = Select("/events/alarm") };
            }

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            string eventName = selectEvent ? "pumpAlarm" : "alarm";
            Assert.That(view.Required().Actions.Keys, Is.EquivalentTo(s_selectedActions));
            Assert.That(view.Events.Keys, Is.EquivalentTo([eventName]));
            Assert.That(view.Actions["enablePump"].GetProperty("uav:actsOn").GetString(), Is.EqualTo(eventName));
            Assert.That(view.Events[eventName].GetProperty("uav:conditionType").GetString(),
                Is.EqualTo("ua:AlarmConditionType"));
            Assert.That(view.Events[eventName].GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo("https://device.test/alarm"));
        }

        /// <summary>
        /// Verifies that invalid condition dependencies cannot produce a partial view.
        /// </summary>
        /// <param name="condition">The condition flag for this test case.</param>
        [TestCase("null", true)]
        [TestCase("42", true)]
        [TestCase("\"\"", true)]
        [TestCase("\"missing\"", true)]
        [TestCase("\"alarm\"", false)]
        public async Task InvalidConditionDependenciesCannotProduceAPartialView(string target, bool condition)
        {
            JsonObject source = Source("rpm");
            source["events"] = new JsonObject
            {
                ["alarm"] = new JsonObject { ["forms"] = Forms("alarm") }
            };
            if (condition)
            {
                source["events"]!["alarm"]!["uav:conditionType"] = "ua:AlarmConditionType";
            }
            source["actions"] = new JsonObject
            {
                ["enable"] = new JsonObject
                {
                    ["uav:conditionAction"] = "Enable",
                    ["uav:actsOn"] = JsonNode.Parse(target),
                    ["forms"] = Forms("enable")
                }
            };
            JsonObject plan = Plan();
            plan["actions"] = new JsonObject { ["enablePump"] = Select("/actions/enable") };

            WotConversionResult<WotDocument> result = await ResolveAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic => diagnostic.Code == WotDiagnosticCode.InvalidConditionTarget),
                Is.True);
        }

        /// <summary>
        /// Verifies that supporting affordances count against the configured node budget.
        /// </summary>
        /// <param name="success">The success flag for this test case.</param>
        [TestCase(1, false)]
        [TestCase(2, true)]
        [TestCase(3, true)]
        public async Task SupportingAffordancesCountAgainstTheConfiguredNodeBudget(int limit, bool success)
        {
            JsonObject plan = Plan();
            plan["properties"] = new JsonObject { ["speed"] = Select("/properties/Value") };

            WotConversionResult<WotDocument> result = await ResolveAsync(
                plan, Source("rpm"), new WotNodeSetConverterOptions { MaxNodeCount = limit }).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.EqualTo(success), string.Join("; ", result.Diagnostics));
            if (success)
            {
                Assert.That(view.Required().Properties, Has.Count.EqualTo(2));
            }
            else
            {
                Assert.That(result.Value, Is.Null);
                Assert.That(result.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotDiagnosticCode.TraversalBudgetExhausted), Is.True);
            }
        }

        private static Task<WotConversionResult<WotDocument>> ResolveAsync(
            JsonObject plan, JsonObject source, WotNodeSetConverterOptions? options = null)
        {
            return ResolveAsync(plan, new Dictionary<string, JsonObject> { [SourceHref] = source }, options);
        }

        private static async Task<WotConversionResult<WotDocument>> ResolveAsync(
            JsonObject plan, Dictionary<string, JsonObject> sources, WotNodeSetConverterOptions? options = null)
        {
            var documents = new Mock<IWotThingResolver>(MockBehavior.Strict);
            foreach (KeyValuePair<string, JsonObject> source in sources)
            {
                documents.Setup(resolver => resolver.ResolveThingAsync(
                        source.Key, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(source.Value.ToJsonString())));
            }
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(plan.ToJsonString()));
            var resolver = new WotProjectionResolver(documents.Object, options);
            return await resolver.ResolveAsync(document).ConfigureAwait(false);
        }

        private static JsonObject Plan()
        {
            return new JsonObject
            {
                ["@context"] = "https://www.w3.org/2022/wot/td/v1.1",
                ["@type"] = new JsonArray("Thing", "wot:projection"),
                ["id"] = "urn:projection:dependencies",
                ["title"] = "Projection",
                ["wot:scenario"] = "urn:scenario:dependencies",
                ["securityDefinitions"] = SecurityDefinitions(),
                ["security"] = "none",
                ["wot:projects"] = new JsonArray(new JsonObject
                {
                    ["wot:sourceName"] = "p",
                    ["href"] = SourceHref,
                    ["type"] = "application/td+json"
                })
            };
        }

        private static JsonObject Source(string unit)
        {
            return new JsonObject
            {
                ["@context"] = "https://www.w3.org/2022/wot/td/v1.1",
                ["@type"] = "Thing",
                ["title"] = "Source",
                ["id"] = SourceHref,
                ["base"] = "https://device.test/",
                ["securityDefinitions"] = SecurityDefinitions(),
                ["security"] = "none",
                ["properties"] = new JsonObject
                {
                    ["Value"] = new JsonObject
                    {
                        ["type"] = "number",
                        ["uav:unitProperty"] = "/properties/Unit",
                        ["forms"] = Forms("Value")
                    },
                    ["Unit"] = Property("string", unit, "Unit")
                }
            };
        }

        private static JsonObject Select(string pointer)
        {
            return new JsonObject { ["wot:ref"] = SourceHref + "#" + pointer };
        }

        private static JsonObject Property(string type, string value, string href)
        {
            return new JsonObject { ["type"] = type, ["const"] = value, ["forms"] = Forms(href) };
        }

        private static JsonArray Forms(string href)
        {
            return new JsonArray(new JsonObject { ["href"] = href });
        }

        private static JsonObject SecurityDefinitions()
        {
            return new JsonObject { ["none"] = new JsonObject { ["scheme"] = "nosec" } };
        }

        private const string SourceHref = "https://origin.test/source.td.json";
        private static readonly string[] s_selectedActions = ["enablePump"];
        private static readonly string[] s_recursiveUnitMembers = ["speed", "Unit", "Other"];
    }
}
