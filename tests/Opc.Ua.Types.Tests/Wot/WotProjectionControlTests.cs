// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// Contains tests for WoT projection control.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    public sealed class WotProjectionControlTests
    {
        /// <summary>
        /// Verifies that reviewed malformed semantic iris are rejected before downstream acquisition.
        /// </summary>
        /// <param name="nested">The nested flag for this test case.</param>
        [Test]
        public async Task ReviewedMalformedSemanticIrisAreRejectedBeforeDownstreamAcquisition(
            [Values("space", "scheme", "percent", "control")] string failure,
            [Values] bool nested)
        {
            string iri = failure switch
            {
                "space" => "urn:bad meaning",
                "scheme" => "\u00e9:meaning",
                "percent" => "urn:bad%GG",
                "control" => "urn:\u0001",
                _ => throw new ArgumentOutOfRangeException(nameof(failure))
            };
            JsonObject invalid = Projection();
            invalid["uav:projects"]![0]!["href"] = "urn:review:source";
            invalid["uav:projects"]![0]!["uav:select"] =
                new JsonArray(new JsonObject { ["uav:semanticId"] = iri });
            var documents = new Mock<IWotThingResolver>(MockBehavior.Strict);
            documents.Setup(value => value.ResolveThingAsync(
                    "urn:review:source", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(
                    /*lang=json,strict*/
                                         "{\"@type\":\"Thing\",\"title\":\"Source\",\"properties\":{}}")));
            JsonObject root = invalid;
            if (nested)
            {
                root = Projection();
                root["uav:projects"]![0]!["href"] = "urn:review:nested";
                root["uav:projects"]![0]!["type"] = "application/td+json";
                documents.Setup(value => value.ResolveThingAsync(
                        "urn:review:nested", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(invalid.ToJsonString())));
            }
            using WotDocument document = Parse(root);
            var resolver = new WotProjectionResolver(documents.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionSelectorInvalid &&
                diagnostic.Severity == WotDiagnosticSeverity.Error), Is.True);
            documents.Verify(value => value.ResolveThingAsync(
                "urn:review:source", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Never());
        }

        /// <summary>
        /// Verifies that numeric source digest is reported instead of discarding the pin.
        /// </summary>
        [Test]
        public void NumericSourceDigestIsReportedInsteadOfDiscardingThePin()
        {
            JsonObject projection = Projection();
            projection["uav:projects"]![0]!["uav:sourceDigest"] = 42;
            using WotDocument document = Parse(projection);
            var diagnostics = new List<WotDiagnostic>();

            var parsed = WotProjection.Parse(document, diagnostics);

            Assert.That(parsed, Is.Not.Null);
            Assert.That(diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionManifestInvalid &&
                diagnostic.Severity == WotDiagnosticSeverity.Error &&
                diagnostic.Message.Contains("uav:sourceDigest", StringComparison.Ordinal)), Is.True);
        }

        /// <summary>
        /// Verifies that present invalid text controls are not treated as omitted.
        /// </summary>
        [TestCase("uav:routing", "42")]
        [TestCase("uav:routing", "null")]
        [TestCase("uav:routing", "{}")]
        [TestCase("uav:routing", "[]")]
        [TestCase("uav:routing", "false")]
        [TestCase("uav:namePrefix", "42")]
        [TestCase("uav:namePrefix", "null")]
        [TestCase("uav:namePrefix", "{}")]
        [TestCase("uav:namePrefix", "[]")]
        [TestCase("uav:namePrefix", "false")]
        [TestCase("uav:namePrefix", "\"\"")]
        [TestCase("uav:sourceDigest", "null")]
        [TestCase("uav:sourceDigest", "{}")]
        [TestCase("uav:sourceDigest", "[]")]
        [TestCase("uav:sourceDigest", "false")]
        public void PresentInvalidTextControlsAreNotTreatedAsOmitted(string term, string value)
        {
            JsonObject projection = Projection();
            projection["uav:projects"]![0]![term] = JsonNode.Parse(value);
            using WotDocument document = Parse(projection);
            var diagnostics = new List<WotDiagnostic>();

            WotProjection.Parse(document, diagnostics);

            Assert.That(diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionManifestInvalid &&
                diagnostic.Severity == WotDiagnosticSeverity.Error &&
                diagnostic.Message.Contains(term, StringComparison.Ordinal)), Is.True);
        }

        /// <summary>
        /// Verifies that invalid type predicates cannot become unconstrained filters.
        /// </summary>
        [TestCase("42")]
        [TestCase("null")]
        [TestCase("true")]
        [TestCase("{}")]
        [TestCase("[]")]
        [TestCase("\"\"")]
        [TestCase("[\"urn:Sensor\",42]")]
        [TestCase("[\"urn:Sensor\",null]")]
        [TestCase("[\"urn:Sensor\",\"\"]")]
        [TestCase("[[\"urn:Sensor\"]]")]
        public void InvalidTypePredicatesCannotBecomeUnconstrainedFilters(string value)
        {
            JsonObject projection = Projection();
            projection["uav:projects"]![0]!["uav:select"] =
                new JsonArray(new JsonObject { ["@type"] = JsonNode.Parse(value) });
            using WotDocument document = Parse(projection);
            var diagnostics = new List<WotDiagnostic>();

            var parsed = WotProjection.Parse(document, diagnostics);

            Assert.That(diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionSelectorInvalid &&
                diagnostic.Severity == WotDiagnosticSeverity.Error), Is.True);
            Assert.That(parsed.Required().Sources[0].Filters.Count, Is.Zero);
        }

        /// <summary>
        /// Verifies that explicitly empty selectors cannot imply select all.
        /// </summary>
        [TestCase("[]")]
        [TestCase("[{}]")]
        public void ExplicitlyEmptySelectorsCannotImplySelectAll(string value)
        {
            JsonObject projection = Projection();
            projection["uav:projects"]![0]!["uav:select"] = JsonNode.Parse(value);
            using WotDocument document = Parse(projection);
            var diagnostics = new List<WotDiagnostic>();

            WotProjection.Parse(document, diagnostics);

            Assert.That(diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionSelectorInvalid &&
                diagnostic.Severity == WotDiagnosticSeverity.Error), Is.True);
        }

        /// <summary>
        /// Verifies that semantic predicates require an absolute identity.
        /// </summary>
        [TestCase("")]
        [TestCase("relative/meaning")]
        public void SemanticPredicatesRequireAnAbsoluteIdentity(string value)
        {
            JsonObject projection = Projection();
            projection["uav:projects"]![0]!["uav:select"] =
                new JsonArray(new JsonObject { ["uav:semanticId"] = value });
            using WotDocument document = Parse(projection);
            var diagnostics = new List<WotDiagnostic>();

            WotProjection.Parse(document, diagnostics);

            Assert.That(diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionSelectorInvalid &&
                diagnostic.Severity == WotDiagnosticSeverity.Error), Is.True);
        }

        /// <summary>
        /// Verifies that absent controls keep defaults and valid controls retain every predicate.
        /// </summary>
        [Test]
        public void AbsentControlsKeepDefaultsAndValidControlsRetainEveryPredicate()
        {
            JsonObject projection = Projection();
            using WotDocument unconfigured = Parse(projection);
            var diagnostics = new List<WotDiagnostic>();
            var defaults = WotProjection.Parse(unconfigured, diagnostics);
            Assert.That(diagnostics, Is.Empty);
            Assert.That(defaults.Required().Sources[0].Routing, Is.EqualTo(WotProjectionRouting.Source));
            Assert.That(defaults.Sources[0].SourceDigest, Is.Null);
            Assert.That(defaults.Sources[0].NamePrefix, Is.Null);
            Assert.That(defaults.Sources[0].Filters.Count, Is.Zero);

            JsonNode source = projection["uav:projects"]![0]!;
            const string digest = "sha-256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            source["uav:sourceDigest"] = digest;
            source["uav:routing"] = "projection";
            source["uav:namePrefix"] = "selected";
            source["uav:select"] = new JsonArray(new JsonObject
            {
                ["uav:affordanceKind"] = "property",
                ["uav:semanticId"] = "urn:meaning:temperature",
                ["@type"] = new JsonArray("urn:Sensor", "urn:Calibrated")
            });
            using WotDocument configured = Parse(projection);

            var parsed = WotProjection.Parse(configured, diagnostics);

            Assert.That(diagnostics, Is.Empty);
            WotProjectionManifestSource actual = parsed.Required().Sources[0];
            Assert.That(actual.SourceDigest, Is.EqualTo(digest));
            Assert.That(actual.Routing, Is.EqualTo(WotProjectionRouting.Projection));
            Assert.That(actual.NamePrefix, Is.EqualTo("selected"));
            Assert.That(actual.Filters.Count, Is.EqualTo(1));
            Assert.That(actual.Filters[0].AffordanceKind, Is.EqualTo(WotAffordanceKind.Property));
            Assert.That(actual.Filters[0].SemanticId, Is.EqualTo("urn:meaning:temperature"));
            Assert.That(actual.Filters[0].TypeTokens.ToArray(),
                Is.EqualTo(s_expectedTypes));
        }

        /// <summary>
        /// Verifies that invalid controls fail before source acquisition.
        /// </summary>
        [TestCase("uav:sourceDigest", "42")]
        [TestCase("uav:select", /*lang=json,strict*/ "[{\"@type\":42}]")]
        [TestCase("uav:namePrefix", "{}")]
        public async Task InvalidControlsFailBeforeSourceAcquisition(string term, string value)
        {
            JsonObject projection = Projection();
            projection["uav:projects"]![0]![term] = JsonNode.Parse(value);
            using WotDocument document = Parse(projection);
            var source = new Mock<IWotThingResolver>();
            source.Setup(resolver => resolver.ResolveThingAsync(
                    It.IsAny<string>(), It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.NotFound);
            var resolver = new WotProjectionResolver(source.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Severity == WotDiagnosticSeverity.Error), Is.True);
            source.Verify(sourceResolver => sourceResolver.ResolveThingAsync(
                It.IsAny<string>(), It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Verifies that invalid nested controls cannot acquire their unpinned source.
        /// </summary>
        [Test]
        public async Task InvalidNestedControlsCannotAcquireTheirUnpinnedSource()
        {
            JsonObject nested = Projection();
            nested["uav:projects"]![0]!["uav:sourceDigest"] = 42;
            JsonObject root = Projection();
            root["uav:projects"]![0]!["href"] = "urn:nested:projection";
            using WotDocument document = Parse(root);
            var source = new Mock<IWotThingResolver>();
            source.Setup(resolver => resolver.ResolveThingAsync(
                    It.IsAny<string>(), It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.NotFound);
            source.Setup(resolver => resolver.ResolveThingAsync(
                    "urn:nested:projection", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(nested.ToJsonString())));
            var resolver = new WotProjectionResolver(source.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionManifestInvalid), Is.True);
            source.Verify(sourceResolver => sourceResolver.ResolveThingAsync(
                "urn:nested:projection", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()),
                Times.Once);
            source.Verify(sourceResolver => sourceResolver.ResolveThingAsync(
                "urn:source:controls", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// Verifies frozen Unicode 15 first-code-point mapping on actual bulk selections.
        /// </summary>
        [TestCase("\U00010428MixedCase", "\U00010400MixedCase")]
        [TestCase("\u00DFeta", "SSeta")]
        [TestCase("\u019Btail", "\u019Btail")]
        [TestCase("\u1C8Apump", "\u1C8Apump")]
        [TestCase("e\u0301CO", "E\u0301CO")]
        [TestCase("istanbul", "Istanbul")]
        [SetCulture("tr-TR")]
        public async Task PrefixAppliesFrozenUnicodeUppercaseWithoutChangingTheRemainder(
            string sourceName, string expectedName)
        {
            JsonObject projection = Projection();
            projection["uav:projects"]![0]!["uav:selectAll"] = true;
            projection["uav:projects"]![0]!["uav:namePrefix"] = "selected";
            var sourceDocument = new JsonObject
            {
                ["@type"] = "Thing",
                ["properties"] = new JsonObject
                {
                    [sourceName] = new JsonObject { ["type"] = "integer" }
                }
            };
            var source = new Mock<IWotThingResolver>();
            source.Setup(resolver => resolver.ResolveThingAsync(
                    "urn:source:controls", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(sourceDocument.ToJsonString())));
            using WotDocument document = Parse(projection);
            var resolver = new WotProjectionResolver(source.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? resolved = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(resolved.Required().Properties.Keys.Single(), Is.EqualTo("selected" + expectedName));
        }

        /// <summary>
        /// Exercises the frozen source, selection-mode, and local precedence controls of ORDER-001.
        /// </summary>
        [Test]
        public async Task FrozenProjectionOrderKeepsTheWinningDefinitionAndReportsDrops()
        {
            const string firstUri = "urn:source:controls";
            const string secondUri = "urn:source:second";
            const string alternate = firstUri + "#/properties/alternate";
            const string laterReading = secondUri + "#/properties/reading";
            JsonObject first = BulkSource("reading", "alternate");
            first["properties"]!["alternate"]!["type"] = "boolean";
            JsonObject later = BulkSource("reading");
            later["properties"]!["reading"]!["type"] = "string";

            foreach ((string? selector, bool includeLater, bool laterBulk, string? winner, string type,
                string[] drops) in new (string?, bool, bool, string?, string, string[])[]
            {
                (null, true, true, null, "number", [firstUri, secondUri]),
                (alternate, true, true, alternate, "boolean", [firstUri, secondUri]),
                (alternate, false, false, alternate, "boolean", [firstUri]),
                (laterReading, true, false, firstUri + "#/properties/reading", "integer", [laterReading])
            })
            {
                JsonObject plan = BulkProjection("p");
                if (includeLater)
                {
                    ((JsonArray)plan["uav:projects"]!).Add(new JsonObject
                    {
                        ["uav:sourceName"] = "second",
                        ["href"] = secondUri,
                        ["type"] = "application/td+json",
                        ["uav:namePrefix"] = "p",
                        ["uav:selectAll"] = laterBulk
                    });
                }
                plan["properties"] = new JsonObject
                {
                    ["pReading"] = selector is null
                        ? new JsonObject { ["type"] = "number", ["const"] = 0 }
                        : new JsonObject { ["tm:ref"] = selector }
                };
                if (selector is null)
                {
                    plan["actions"] = new JsonObject
                    {
                        ["pReading"] = new JsonObject { ["title"] = "Local action", ["forms"] = Forms("invokeaction") }
                    };
                }

                WotConversionResult<WotDocument> result = await ResolveBulkAsync(
                    plan, first, includeLater ? later : null)
                    .ConfigureAwait(false);
                using WotDocument? resolved = result.Value;
                Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
                WotDocument view = resolved.Required();
                JsonElement reading = view.Properties["pReading"];
                Assert.That(reading.GetProperty("type").GetString(), Is.EqualTo(type));
                Assert.That(reading.TryGetProperty("uav:resolvedFrom", out JsonElement origin),
                    Is.EqualTo(winner is not null));
                if (winner is not null)
                {
                    Assert.That(origin.GetString(), Is.EqualTo(winner));
                }
                if (selector is null)
                {
                    JsonElement action = view.Actions["pReading"];
                    Assert.That(action.GetProperty("title").GetString(), Is.EqualTo("Local action"));
                    Assert.That(action.TryGetProperty("uav:resolvedFrom", out _), Is.False);
                }
                Assert.That(result.Diagnostics.All(IsDroppedSelection), Is.True);
                Assert.That(result.Diagnostics.Select(d => d.Location?.Reference), Is.EqualTo(drops));
            }
        }

        /// <summary>
        /// Observes Unicode scalar candidate order through collision diagnostics, not map enumeration.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task FrozenProjectionOrderComparesScalarsAndBreaksCasingTies(bool reverse)
        {
            const string sourceUri = "urn:source:controls";
            WotConversionResult<WotDocument> casing = await ResolveBulkAsync(
                BulkProjection("p"), reverse ? BulkSource("Serial", "serial") : BulkSource("serial", "Serial"))
                .ConfigureAwait(false);
            using WotDocument? serial = casing.Value;
            Assert.That(casing.Success, Is.True, string.Join("; ", casing.Diagnostics));
            Assert.That(serial.Required().Properties.Keys.Single(), Is.EqualTo("pSerial"));
            Assert.That(serial.Properties["pSerial"].GetProperty("uav:resolvedFrom").GetString(),
                Is.EqualTo(sourceUri + "#/properties/Serial"));
            Assert.That(IsDroppedSelection(casing.Diagnostics.Single()), Is.True);

            JsonObject source = reverse ? BulkSource("\uE000", "\U00010000") : BulkSource("\U00010000", "\uE000");
            JsonObject plan = BulkProjection("p");
            WotConversionResult<WotDocument> ordinary = await ResolveBulkAsync(plan, source).ConfigureAwait(false);
            using WotDocument? view = ordinary.Value;
            Assert.That(ordinary.Success, Is.True, string.Join("; ", ordinary.Diagnostics));
            Assert.That(ordinary.Diagnostics, Is.Empty);
            Assert.That(view.Required().Properties.Keys, Is.EquivalentTo(s_scalarOrderNames));
            Assert.That(view.Properties["p\uE000"].GetProperty("uav:resolvedFrom").GetString(),
                Is.EqualTo(sourceUri + "#/properties/%EE%80%80"));
            Assert.That(view.Properties["p\U00010000"].GetProperty("uav:resolvedFrom").GetString(),
                Is.EqualTo(sourceUri + "#/properties/%F0%90%80%80"));

            var locals = new JsonObject();
            foreach (string key in s_scalarOrderNames)
            {
                locals[key] = new JsonObject { ["type"] = "number", ["const"] = 0 };
            }
            plan["properties"] = locals;
            WotConversionResult<WotDocument> traced = await ResolveBulkAsync(plan, source).ConfigureAwait(false);
            using WotDocument? tracedView = traced.Value;
            Assert.That(traced.Success, Is.True, string.Join("; ", traced.Diagnostics));
            Assert.That(traced.Diagnostics.All(IsDroppedSelection), Is.True);
            Assert.That(traced.Diagnostics.Select(d => d.Message), Is.EqualTo(s_scalarOrderNames.Select(key =>
                $"The name '{key}' was already selected; the later bulk candidate is dropped.")));
        }

        /// <summary>
        /// Verifies the exact frozen source keys with and without a prefix in both authored locales.
        /// </summary>
        [TestCase("en-US", false)]
        [TestCase("en-US", true)]
        [TestCase("tr-TR", false)]
        [TestCase("tr-TR", true)]
        public async Task FrozenProjectionPrefixUsesTheSameExactKeysInBothLocales(string culture, bool prefixed)
        {
            CultureInfo previous = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            try
            {
                WotConversionResult<WotDocument> result = await ResolveBulkAsync(
                    BulkProjection(prefixed ? "p" : null), BulkSource(s_frozenTitleKeys)).ConfigureAwait(false);
                using WotDocument? view = result.Value;
                Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
                Assert.That(view.Required().Properties.Keys,
                    Is.EquivalentTo(prefixed ? s_frozenPrefixedTitleKeys : s_frozenTitleKeys));
                Assert.That(result.Diagnostics, Is.Empty);
            }
            finally
            {
                CultureInfo.CurrentCulture = previous;
            }
        }

        private static bool IsDroppedSelection(WotDiagnostic diagnostic)
        {
            return diagnostic.Severity == WotDiagnosticSeverity.Warning &&
                diagnostic.Code == WotDiagnosticCode.ProjectionSelectionDropped;
        }

        private static JsonObject BulkProjection(string? prefix)
        {
            JsonObject projection = Projection();
            JsonNode source = projection["uav:projects"]![0]!;
            source["uav:selectAll"] = true;
            if (prefix is not null)
            {
                source["uav:namePrefix"] = prefix;
            }
            return projection;
        }

        private static JsonObject BulkSource(params string[] names)
        {
            var properties = new JsonObject();
            foreach (string name in names)
            {
                properties.Add(name, new JsonObject { ["type"] = "integer", ["forms"] = Forms("readproperty") });
            }
            return new JsonObject { ["@type"] = "Thing", ["properties"] = properties };
        }

        private static JsonArray Forms(string operation)
        {
            return new JsonArray(new JsonObject { ["href"] = "https://sources.invalid/read", ["op"] = operation });
        }

        private static async Task<WotConversionResult<WotDocument>> ResolveBulkAsync(
            JsonObject projection,
            JsonObject first,
            JsonObject? second = null)
        {
            var source = new Mock<IWotThingResolver>(MockBehavior.Strict);
            source.Setup(resolver => resolver.ResolveThingAsync(
                    "urn:source:controls", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(first.ToJsonString())));
            if (second is not null)
            {
                source.Setup(resolver => resolver.ResolveThingAsync(
                        "urn:source:second", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(second.ToJsonString())));
            }
            using WotDocument document = Parse(projection);
            return await new WotProjectionResolver(source.Object).ResolveAsync(document).ConfigureAwait(false);
        }

        private static JsonObject Projection()
        {
            return new JsonObject
            {
                ["@type"] = new JsonArray("Thing", "uav:projection"),
                ["uav:scenario"] = "urn:scenario:controls",
                ["uav:projects"] = new JsonArray(new JsonObject
                {
                    ["uav:sourceName"] = "source",
                    ["href"] = "urn:source:controls",
                    ["type"] = "application/td+json"
                })
            };
        }

        private static WotDocument Parse(JsonObject document)
        {
            return WotDocument.Parse(Encoding.UTF8.GetBytes(document.ToJsonString()));
        }

        private static readonly string[] s_expectedTypes = ["urn:Sensor", "urn:Calibrated"];
        private static readonly string[] s_scalarOrderNames = ["p\uE000", "p\U00010000"];
        private static readonly string[] s_frozenTitleKeys = ["\u019Btail", "\u00DFeta", "e\u0301tat", "istanbul"];
        private static readonly string[] s_frozenPrefixedTitleKeys =
            ["p\u019Btail", "pSSeta", "pE\u0301tat", "pIstanbul"];
    }
}
