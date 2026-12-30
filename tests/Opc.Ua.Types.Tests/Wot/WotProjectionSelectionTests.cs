// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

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
    /// Contains tests for WoT projection selection.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    public sealed class WotProjectionSelectionTests
    {
        /// <summary>
        /// Verifies that only a direct same-kind affordance pointer is a projection selection.
        /// </summary>
        /// <param name="isProjectionSelection">Whether the reference is a projection selection.</param>
        [TestCase("properties", "/properties/value", true)]
        [TestCase("actions", "/actions/reset", true)]
        [TestCase("events", "/events/alarm", true)]
        [TestCase("properties", "/properties/a~1b~0c", true)]
        [TestCase("properties", "/properties/a%7E1b~0c", true)]
        [TestCase("properties", "/properties/a%2Fb", false)]
        [TestCase("properties", "/properties/bad~2", false)]
        [TestCase("properties", "/properties/bad~", false)]
        [TestCase("properties", "/properties/bad%GG", false)]
        [TestCase("properties", "/properties/bad%FF", false)]
        [TestCase("properties", "/properties/a#b", false)]
        [TestCase("properties", "/properties/", false)]
        [TestCase("properties", "/actions/reset", false)]
        [TestCase("properties", "/events/alarm", false)]
        [TestCase("actions", "/properties/value", false)]
        [TestCase("actions", "/events/alarm", false)]
        [TestCase("events", "/properties/value", false)]
        [TestCase("events", "/actions/reset", false)]
        [TestCase("properties", "", false)]
        [TestCase("properties", "/properties", false)]
        [TestCase("properties", "/properties/structure/properties/inner", false)]
        [TestCase("actions", "/actions/reset/input", false)]
        [TestCase("events", "/events/alarm/data", false)]
        public void EnumeratedReferenceClassificationFollowsAffordanceMapAndKind(
            string collection, string pointer, bool isProjectionSelection)
        {
            const string sourceId = "urn:source:selection";
            string reference = sourceId + "#" + pointer;
            var projection = new JsonObject
            {
                ["@type"] = new JsonArray("Thing", "wot:projection"),
                ["title"] = "Selection view",
                ["wot:scenario"] = "urn:scenario:selection",
                ["wot:projects"] = new JsonArray(new JsonObject
                {
                    ["wot:sourceName"] = "source",
                    ["href"] = sourceId,
                    ["type"] = "application/td+json"
                }),
                [collection] = new JsonObject
                {
                    ["selected"] = new JsonObject
                    {
                        ["wot:ref"] = reference,
                        ["forms"] = new JsonArray(new JsonObject
                        {
                            ["href"] = "opc.tcp://example.test/?id=i%3D1",
                            ["op"] = "readproperty"
                        })
                    }
                }
            };
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(projection.ToJsonString()));
            var diagnostics = new List<WotDiagnostic>();

            WotProjection parsed = WotProjection.Parse(document, diagnostics)!;

            Assert.That(parsed.LocalAffordances, Is.Empty);
            if (isProjectionSelection)
            {
                Assert.That(diagnostics, Is.Empty, string.Join("; ", diagnostics));
                Assert.That(parsed.References.Count, Is.EqualTo(1));
                Assert.That(parsed.References[0].AffordanceKind.ToString(), Is.EqualTo(
                    collection switch
                    {
                        "actions" => "Action",
                        "events" => "Event",
                        _ => "Property"
                    }));
                Assert.That(parsed.References[0].Reference, Is.EqualTo(reference));
            }
            else
            {
                Assert.That(parsed.References, Is.Empty);
                Assert.That(diagnostics.Any(d => d.Code == WotDiagnosticCode.ProjectionSelectorInvalid &&
                    d.Severity == WotDiagnosticSeverity.Error), Is.True);
            }
        }

        /// <summary>
        /// Even an otherwise complete local event cannot carry a malformed direct selector.
        /// </summary>
        [TestCase("\"./types.tm.jsonld\"")]
        [TestCase("\"#/events/alarm\"")]
        [TestCase("null")]
        [TestCase("42")]
        [TestCase("\"\"")]
        public async Task MalformedEventSelectorNeverBecomesLocal(string selector)
        {
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes($$$"""
                {
                  "@type":["Thing","wot:projection"], "wot:scenario":"urn:scenario:events",
                  "wot:projects":[{"wot:sourceName":"types","href":"./types.tm.jsonld","type":"application/tm+json"}],
                  "events":{"alarm":{"wot:ref":{{{selector}}}, "data":{"type":"string"},
                    "forms":[{"href":"https://host.test/alarm","op":"subscribeevent"}]}}
                }
                """));
            var diagnostics = new List<WotDiagnostic>();
            WotProjection parsed = WotProjection.Parse(document, diagnostics)!;
            Assert.That(parsed.References, Is.Empty);
            Assert.That(parsed.LocalAffordances, Is.Empty);
            Assert.That(diagnostics.Any(d => d.Code == WotDiagnosticCode.ProjectionSelectorInvalid), Is.True);
            var sources = new Mock<IWotThingResolver>(MockBehavior.Strict);
            using WotDocument? result = (await new WotProjectionResolver(sources.Object)
                .ResolveAsync(document).ConfigureAwait(false)).Value;
            Assert.That(result, Is.Null);
            sources.VerifyNoOtherCalls();
        }

        /// <summary>
        /// A direct TM reference remains an ordinary EventType reference even when the manifest names its document.
        /// </summary>
        [TestCase("./types.tm.jsonld#/events/alarm")]
        [TestCase("./other.tm.jsonld#/events/alarm")]
        [TestCase("./other.tm.jsonld#/properties/absent")]
        [TestCase("evt:alarm")]
        public void EventTypeReferenceIsNotASelector(string reference)
        {
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes($$$"""
                {
                  "@type":["Thing","wot:projection"], "wot:scenario":"urn:scenario:events",
                  "wot:projects":[{"wot:sourceName":"types","href":"./types.tm.jsonld","type":"application/tm+json"}],
                  "events":{"alarm":{"tm:ref":"{{{reference}}}","data":{"wot:ref":"./schema.td.json#/properties/x"},
                    "forms":[{"href":"https://host.test/alarm","op":"subscribeevent"}]}}
                }
                """));
            var diagnostics = new List<WotDiagnostic>();
            WotProjection parsed = WotProjection.Parse(document, diagnostics)!;

            Assert.That(diagnostics, Is.Empty);
            Assert.That(parsed.References, Is.Empty);
            Assert.That(parsed.LocalAffordances.Count, Is.EqualTo(1));
            Assert.That(parsed.LocalAffordances[0].Definition.GetProperty("tm:ref").GetString(), Is.EqualTo(reference));
        }

        /// <summary>
        /// A named EventType definition in a model's events map is not an importable event affordance.
        /// </summary>
        [Test]
        public async Task SelectorCannotImportEventTypeDefinition()
        {
            const string plan = """
                {
                  "@type":["tm:ThingModel","wot:projection"],"wot:scenario":"urn:scenario:events",
                  "wot:projects":[{"wot:sourceName":"types","href":"urn:types","type":"application/tm+json"}],
                  "events":{"alarm":{"wot:ref":"urn:types#/events/alarm"}}
                }
                """;
            const string model = """
                {"@type":"tm:ThingModel","events":{"alarm":{"@type":"uav:eventType","@id":"urn:alarm",
                  "uav:id":"nsu=urn:test;i=42","data":{"type":"object"}}}}
                """;
            var sources = new Mock<IWotThingResolver>(MockBehavior.Strict);
            sources.Setup(s => s.ResolveThingAsync(
                    "urn:types", It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(model), "application/tm+json"));
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(plan));
            WotConversionResult<WotDocument> result = await new WotProjectionResolver(sources.Object)
                .ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;
            Assert.That(view, Is.Null);
            Assert.That(result.Diagnostics.Any(d => d.Code == WotDiagnosticCode.ProjectionSourceUnresolved &&
                d.Location?.Reference == "urn:types#/events/alarm"), Is.True);
        }

        /// <summary>
        /// Verifies that a selector cannot silently become a local definition when its source is undeclared.
        /// </summary>
        [Test]
        public async Task ProjectionSelectionWithUndeclaredSourceFailsResolution()
        {
            const string sourceId = "urn:source:undeclared";
            const string projectionId = "urn:projection:undeclared";
            string projectionJson = $$"""
                {
                  "@type":["Thing","wot:projection"],
                  "base":"{{projectionId}}",
                  "title":"Selection view",
                  "wot:scenario":"urn:scenario:selection",
                  "wot:projects":[
                    {"wot:sourceName":"source","href":"urn:source:declared","type":"application/td+json"}
                  ],
                  "properties":{
                    "selected":{
                      "wot:ref":"{{sourceId}}#/properties/value"
                    }
                  }
                }
                """;
            var source = new Mock<IWotThingResolver>(MockBehavior.Strict);
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(projectionJson));
            var resolver = new WotProjectionResolver(source.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? resolved = result.Value;

            Assert.That(resolved, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionSourceUnresolved &&
                diagnostic.Severity == WotDiagnosticSeverity.Error), Is.True);
            source.VerifyNoOtherCalls();
        }

        /// <summary>
        /// Verifies that equivalent relative and absolute source URIs identify the same declared source.
        /// </summary>
        [TestCase("tm:ref")]
        [TestCase("wot:ref")]
        public async Task ProjectionSelectionMatchesResolvedSourceUri(string sourceReference)
        {
            const string sourceUri = "https://example.test/sources/pump.json";
            const string projectionJson = """
                {
                  "@context":"https://opcfoundation.org/UA/WoT/1.1/opc-wot-common.context.jsonld",
                  "@type":["Thing","http://opcfoundation.org/UA/WoT#projection"],
                  "base":"https://host.test/operations/",
                  "title":"Selection view",
                  "wot:scenario":"urn:scenario:selection",
                  "wot:projects":[
                    {
                      "wot:sourceName":"source",
                      "href":"../sources/./pump.json",
                      "type":"application/td+json"
                    }
                  ],
                  "properties":{
                    "selected":{
                      "wot:ref":"https://example.test/sources/pump.json#/properties/a%7E1b~0c"
                    }
                  }
                }
                """;
            JsonObject original = JsonNode.Parse(SourceJson)!.AsObject();
            original["properties"]!["a/b~c"]![sourceReference] = "./base.json#/properties/original";
            var source = new Mock<IWotThingResolver>();
            source.Setup(resolver => resolver.ResolveThingAsync(
                    sourceUri, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(original.ToJsonString())));
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(projectionJson));
            var resolver = new WotProjectionResolver(source.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAtAsync(
                document, "https://example.test/plans/view.json", null, CancellationToken.None).ConfigureAwait(false);
            using WotDocument? resolved = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(WotProjection.IsProjection(resolved!), Is.False);
            JsonElement selected = resolved!.Properties["selected"];
            Assert.That(selected.GetProperty("wot:resolvedFrom").GetString(),
                Is.EqualTo(sourceUri + "#/properties/a~1b~0c"));
            Assert.That(selected.GetProperty(sourceReference).GetString(),
                Is.EqualTo("https://example.test/sources/base.json#/properties/original"));
            if (sourceReference == "tm:ref")
            {
                Assert.That(selected.TryGetProperty("wot:ref", out _), Is.False);
            }
            source.Verify(resolverService => resolverService.ResolveThingAsync(
                sourceUri, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        private const string SourceJson = /*lang=json,strict*/ """
            {
              "@context":"https://www.w3.org/2022/wot/td/v1.1",
              "@type":["Thing","uav:object"],
              "id":"urn:source:selection",
              "title":"Source",
              "securityDefinitions":{"none":{"scheme":"nosec"}},
              "security":"none",
              "properties":{
                "value":{"type":"number","forms":[{"href":"https://example.test/value","op":"readproperty"}]},
                "a/b~c":{"type":"boolean","forms":[{"href":"https://example.test/flag","op":"readproperty"}]},
                "structure":{
                  "type":"object",
                  "properties":{"inner":{"type":"string"}},
                  "forms":[{"href":"https://example.test/structure","op":"readproperty"}]
                }
              },
              "actions":{
                "reset":{
                  "input":{"type":"integer"},
                  "forms":[{"href":"https://example.test/reset","op":"invokeaction"}]
                }
              },
              "events":{
                "alarm":{
                  "data":{"type":"integer"},
                  "forms":[{"href":"https://example.test/alarm","op":"subscribeevent"}]
                }
              }
            }
            """;
    }
}
