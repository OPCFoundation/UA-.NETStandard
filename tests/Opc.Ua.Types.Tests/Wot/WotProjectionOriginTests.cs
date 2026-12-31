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
    /// Contains tests for WoT projection origin.
    /// </summary>
    [TestFixture]
    [Category("WoT")]
    public sealed class WotProjectionOriginTests
    {
        /// <summary>
        /// Exercises frozen CTT-WOTP-MERGE-002 when the view is read at a third location.
        /// </summary>
        [Test]
        public async Task ResolvesFrozenProjectionProvenanceAtDistinctOutputLocation()
        {
            const string planLocation = "https://fixture.invalid/plans/inspection/wiring/projection.td.json";
            const string sourceLocation = "https://fixture.invalid/catalog/snapshots/line/device.td.json";
            const string outputLocation = "https://fixture.invalid/published/region/r42/view.td.json";
            const string originalLocation =
                "https://fixture.invalid/catalog/archive/equipment/origin.td.json?edition=2";
            const string originalPointer = "/properties/line~1unit~0#%";
            const string relativeOrigin = "../../archive/./equipment/origin.td.json?edition=2" +
                "#/properties/line~1unit~0%23%25";
            const string provenance = "wot:resolvedFrom";

            JsonObject source = Source("https://runtime.invalid/live/");
            JsonNode sourceProperty = source["properties"]!["value"]!;
            sourceProperty[provenance] = relativeOrigin;
            sourceProperty["minimum"] = 17;
            sourceProperty["unit"] = "rpm";
            JsonObject projection = Projection("../../../catalog/snapshots/line/device.td.json");
            projection["id"] = planLocation;
            projection["base"] = planLocation;
            projection["wot:projects"]![0]!.AsObject().Remove("wot:selectAll");
            projection["properties"] = new JsonObject
            {
                ["imported"] = new JsonObject { ["wot:ref"] = sourceLocation + "#/properties/value" },
                ["local"] = new JsonObject { ["type"] = "string", ["const"] = "local" }
            };
            byte[] sourceBytes = Encoding.UTF8.GetBytes(source.ToJsonString());
            var sources = new Mock<IWotThingResolver>(MockBehavior.Strict);
            sources.Setup(resolver => resolver.ResolveThingAsync(
                    sourceLocation, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(sourceBytes));
            using var plan = WotDocument.Parse(Encoding.UTF8.GetBytes(projection.ToJsonString()));

            WotConversionResult<WotDocument> result = await new WotProjectionResolver(sources.Object)
                .ResolveAsync(plan).ConfigureAwait(false);
            using WotDocument? resolved = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            using var published = WotDocument.Parse(resolved.Required().ToCanonicalUtf8());
            JsonElement imported = published.Properties["imported"];
            string emitted = imported.GetProperty(provenance).GetString()!;
            var identified = new Uri(new Uri(outputLocation), emitted);
            string pointer = Uri.UnescapeDataString(identified.Fragment[1..]);
            Assert.That(identified.GetLeftPart(UriPartial.Query), Is.EqualTo(originalLocation));
            Assert.That(pointer, Is.EqualTo(originalPointer));
            Assert.That(identified, Is.EqualTo(new Uri(new Uri(sourceLocation), relativeOrigin)));
            Assert.That(identified, Is.Not.EqualTo(new Uri(new Uri(planLocation), relativeOrigin)));
            Assert.That(identified, Is.Not.EqualTo(new Uri(new Uri(outputLocation), relativeOrigin)));
            using var original = WotDocument.Parse(Encoding.UTF8.GetBytes("""
                { "properties": { "line/unit~#%": { "type": "integer", "minimum": 17, "unit": "rpm" } } }
                """));
            Assert.That(original.TryEvaluatePointer(pointer, out JsonElement definition), Is.True);
            Assert.That(imported.GetProperty("type").GetString(),
                Is.EqualTo(definition.GetProperty("type").GetString()));
            Assert.That(imported.GetProperty("minimum").GetInt32(),
                Is.EqualTo(definition.GetProperty("minimum").GetInt32()));
            Assert.That(imported.GetProperty("unit").GetString(),
                Is.EqualTo(definition.GetProperty("unit").GetString()));
            Assert.That(imported.TryGetProperty("wot:ref", out _), Is.False);
            JsonElement local = published.Properties["local"];
            Assert.That(local.GetProperty("const").GetString(), Is.EqualTo("local"));
            Assert.That(local.TryGetProperty(provenance, out _), Is.False);
            sources.Verify(resolver => resolver.ResolveThingAsync(
                sourceLocation, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
            sources.VerifyNoOtherCalls();
        }

        /// <summary>
        /// Verifies that reviewed carried forms follow rfc 3986 reference examples.
        /// </summary>
        [TestCase("g:h", "g:h")]
        [TestCase("g", "http://a/b/c/g")]
        [TestCase("./g", "http://a/b/c/g")]
        [TestCase("g/", "http://a/b/c/g/")]
        [TestCase("/g", "http://a/g")]
        [TestCase("//g", "http://g")]
        [TestCase("?y", "http://a/b/c/d;p?y")]
        [TestCase("g?y", "http://a/b/c/g?y")]
        [TestCase("#s", "http://a/b/c/d;p?q#s")]
        [TestCase("g#s", "http://a/b/c/g#s")]
        [TestCase("g?y#s", "http://a/b/c/g?y#s")]
        [TestCase(";x", "http://a/b/c/;x")]
        [TestCase("g;x", "http://a/b/c/g;x")]
        [TestCase("g;x?y#s", "http://a/b/c/g;x?y#s")]
        [TestCase("", "http://a/b/c/d;p?q")]
        [TestCase(".", "http://a/b/c/")]
        [TestCase("./", "http://a/b/c/")]
        [TestCase("..", "http://a/b/")]
        [TestCase("../", "http://a/b/")]
        [TestCase("../g", "http://a/b/g")]
        [TestCase("../..", "http://a/")]
        [TestCase("../../", "http://a/")]
        [TestCase("../../g", "http://a/g")]
        [TestCase("../../../g", "http://a/g")]
        [TestCase("../../../../g", "http://a/g")]
        [TestCase("/./g", "http://a/g")]
        [TestCase("/../g", "http://a/g")]
        [TestCase("g.", "http://a/b/c/g.")]
        [TestCase(".g", "http://a/b/c/.g")]
        [TestCase("g..", "http://a/b/c/g..")]
        [TestCase("..g", "http://a/b/c/..g")]
        [TestCase("./../g", "http://a/b/g")]
        [TestCase("./g/.", "http://a/b/c/g/")]
        [TestCase("g/./h", "http://a/b/c/g/h")]
        [TestCase("g/../h", "http://a/b/c/h")]
        [TestCase("g;x=1/./y", "http://a/b/c/g;x=1/y")]
        [TestCase("g;x=1/../y", "http://a/b/c/y")]
        [TestCase("g?y/./x", "http://a/b/c/g?y/./x")]
        [TestCase("g?y/../x", "http://a/b/c/g?y/../x")]
        [TestCase("g#s/./x", "http://a/b/c/g#s/./x")]
        [TestCase("g#s/../x", "http://a/b/c/g#s/../x")]
        public async Task ReviewedCarriedFormsFollowRfc3986ReferenceExamples(string reference, string expected)
        {
            JsonObject source = Source("http://a/b/c/d;p?q");
            source["properties"]!["value"]!["forms"]![0]!["href"] = reference;
            Mock<IWotThingResolver> sources = Resolver(new Dictionary<string, JsonObject> { ["urn:source"] = source });
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(Projection("urn:source").ToJsonString()));
            var resolver = new WotProjectionResolver(sources.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties["value"].GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// Verifies that reviewed source URIs resolve path query and fragment as separate components.
        /// </summary>
        /// <param name="baseUri">The base URI used by this test case.</param>
        [TestCase("https://review.test/views/root.json?old=1", "?edition=2",
            "https://review.test/views/root.json?edition=2")]
        [TestCase("https://review.test/views/root.json?path=/wrong/route", "../device.json",
            "https://review.test/device.json")]
        [TestCase("https://review.test/views/root.json#old", "?edition=2",
            "https://review.test/views/root.json?edition=2")]
        [TestCase("https://review.test/views/root.json", "/assets/../device.json",
            "https://review.test/device.json")]
        public async Task ReviewedSourceUrisResolvePathQueryAndFragmentAsSeparateComponents(
            string baseUri, string reference, string expected)
        {
            JsonObject projection = Projection(reference);
            projection["base"] = baseUri;
            Mock<IWotThingResolver> sources = Resolver(new Dictionary<string, JsonObject>
            {
                [expected] = Source("https://device.test/api/")
            });
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(projection.ToJsonString()));
            var resolver = new WotProjectionResolver(sources.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties["value"].GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo("https://device.test/api/value"));
            sources.Verify(value => value.ResolveThingAsync(
                expected, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Once());
        }

        /// <summary>
        /// Verifies that reviewed query bearing organizes graph cannot hide its cycle.
        /// </summary>
        /// <param name="oldQuery">The old-query flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ReviewedQueryBearingOrganizesGraphCannotHideItsCycle(bool oldQuery)
        {
            JsonObject projection = Projection("https://review.test/source.json");
            projection["base"] = "https://review.test/views/root.json";
            projection["links"] = new JsonArray(Organizes("./group/a.json"));
            var first = new JsonObject
            {
                ["@type"] = "Thing",
                ["title"] = "First",
                ["base"] = "../collections/node.json" + (oldQuery ? "?old=1" : string.Empty),
                ["links"] = new JsonArray(Organizes("?next=2"))
            };
            var second = new JsonObject
            {
                ["@type"] = "Thing",
                ["title"] = "Second",
                ["links"] = new JsonArray(Organizes("../group/a.json"))
            };
            Mock<IWotThingResolver> sources = Resolver(new Dictionary<string, JsonObject>
            {
                ["https://review.test/source.json"] = Source("https://device.test/api/"),
                ["https://review.test/views/group/a.json"] = first,
                ["https://review.test/views/collections/node.json?next=2"] = second
            });
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(projection.ToJsonString()));
            var resolver = new WotProjectionResolver(sources.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.False);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Any(diagnostic =>
                diagnostic.Code == WotDiagnosticCode.ProjectionCycle), Is.True, string.Join("; ", result.Diagnostics));
            sources.Verify(value => value.ResolveThingAsync(
                "https://review.test/views/collections/node.json?next=2",
                It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Once());
        }

        /// <summary>
        /// Verifies that source retrieval and carried forms retain their original base.
        /// </summary>
        /// <param name="sourceBase">The source base used by this test case.</param>
        /// <param name="retrievalUri">The retrieval URI used by this test case.</param>
        /// <param name="formUri">The form URI used by this test case.</param>
        [TestCase("../device.json", null,
            "https://origin.test/device.json", "https://origin.test/value")]
        [TestCase("../device.json", "./runtime/",
            "https://origin.test/device.json", "https://origin.test/runtime/value")]
        [TestCase("https://device.test/device.json", "./runtime/",
            "https://device.test/device.json", "https://device.test/runtime/value")]
        [TestCase("https://device.test/device.json", "https://service.test/api/",
            "https://device.test/device.json", "https://service.test/api/value")]
        public async Task SourceRetrievalAndCarriedFormsRetainTheirOriginalBase(
            string href, string? sourceBase, string retrievalUri, string formUri)
        {
            JsonObject projection = Projection(href);
            projection["base"] = "https://origin.test/views/view.json";
            JsonObject sourceDocument = Source(sourceBase);
            byte[] sourceBytes = Encoding.UTF8.GetBytes(sourceDocument.ToJsonString());
            var sources = new Mock<IWotThingResolver>();
            sources.Setup(resolver => resolver.ResolveThingAsync(
                    It.IsAny<string>(), It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.NotFound);
            sources.Setup(resolver => resolver.ResolveThingAsync(
                    retrievalUri, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(WotResolverResult.FromBytes(sourceBytes));
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(projection.ToJsonString()));
            var diagnostics = new List<WotDiagnostic>();
            var parsed = WotProjection.Parse(document, diagnostics);
            var resolver = new WotProjectionResolver(sources.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties["value"].GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo(formUri));
            Assert.That(view.Properties["value"].GetProperty("wot:resolvedFrom").GetString(),
                Is.EqualTo(retrievalUri + "#/properties/value"));
            Assert.That(parsed.Required().Sources[0].Href, Is.EqualTo(href));
            Assert.That(sourceDocument.ToJsonString(), Is.EqualTo(Encoding.UTF8.GetString(sourceBytes)));
            sources.Verify(sourceResolver => sourceResolver.ResolveThingAsync(
                retrievalUri, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// Verifies that nested sources resolve against their owning document location.
        /// </summary>
        /// <param name="nestedBase">The nested base used by this test case.</param>
        /// <param name="leafHref">The leaf href used by this test case.</param>
        /// <param name="leafLocation">The leaf location used by this test case.</param>
        [TestCase(null, "../device.json", "https://origin.test/views/device.json")]
        [TestCase("../../assets/", "device.json", "https://origin.test/views/groups/device.json")]
        public async Task NestedSourcesResolveAgainstTheirOwningDocumentLocation(
            string? nestedBase, string leafHref, string leafLocation)
        {
            JsonObject root = Projection("./groups/view.json");
            root["base"] = "https://origin.test/views/root.json";
            root["wot:projects"]![0]!["type"] = "application/td+json";
            JsonObject nested = Projection(leafHref);
            if (nestedBase is not null)
            {
                nested["base"] = nestedBase;
            }
            var documents = new Dictionary<string, JsonObject>
            {
                ["https://origin.test/views/groups/view.json"] = nested,
                [leafLocation] = Source("https://device.test/api/")
            };
            Mock<IWotThingResolver> sources = Resolver(documents);
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(root.ToJsonString()));
            var resolver = new WotProjectionResolver(sources.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.True, string.Join("; ", result.Diagnostics));
            Assert.That(view.Required().Properties["value"].GetProperty("forms")[0].GetProperty("href").GetString(),
                Is.EqualTo("https://device.test/api/value"));
            sources.Verify(sourceResolver => sourceResolver.ResolveThingAsync(
                leafLocation, It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(nested["wot:projects"]![0]!["href"]!.GetValue<string>(), Is.EqualTo(leafHref));
        }

        /// <summary>
        /// Verifies that organizing traversal retains the origin at every hop.
        /// </summary>
        /// <param name="cycle">The cycle flag for this test case.</param>
        [TestCase(false)]
        [TestCase(true)]
        public async Task OrganizingTraversalRetainsTheOriginAtEveryHop(bool cycle)
        {
            JsonObject root = Projection("urn:source");
            root["base"] = "https://origin.test/views/root.json";
            root["links"] = new JsonArray(Organizes("./groups/a.json"));
            var first = new JsonObject
            {
                ["title"] = "First",
                ["links"] = new JsonArray(Organizes("../b.json"))
            };
            var second = new JsonObject { ["title"] = "Second" };
            if (cycle)
            {
                second["links"] = new JsonArray(Organizes("./groups/a.json"));
            }
            var documents = new Dictionary<string, JsonObject>
            {
                ["urn:source"] = Source("https://device.test/api/"),
                ["https://origin.test/views/groups/a.json"] = first,
                ["https://origin.test/views/b.json"] = second
            };
            Mock<IWotThingResolver> sources = Resolver(documents);
            using var document = WotDocument.Parse(Encoding.UTF8.GetBytes(root.ToJsonString()));
            var resolver = new WotProjectionResolver(sources.Object);

            WotConversionResult<WotDocument> result = await resolver.ResolveAsync(document).ConfigureAwait(false);
            using WotDocument? view = result.Value;

            Assert.That(result.Success, Is.EqualTo(!cycle), string.Join("; ", result.Diagnostics));
            sources.Verify(sourceResolver => sourceResolver.ResolveThingAsync(
                "https://origin.test/views/b.json",
                It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
            if (cycle)
            {
                Assert.That(result.Diagnostics.Any(diagnostic =>
                    diagnostic.Code == WotDiagnosticCode.ProjectionCycle), Is.True);
                Assert.That(view, Is.Null);
            }
        }

        private static JsonObject Organizes(string href)
        {
            return new JsonObject
            {
                ["rel"] = "ua:Organizes",
                ["href"] = href,
                ["type"] = "application/td+json",
                ["uav:refName"] = "Group"
            };
        }

        private static Mock<IWotThingResolver> Resolver(Dictionary<string, JsonObject> documents)
        {
            var resolver = new Mock<IWotThingResolver>();
            resolver.Setup(source => source.ResolveThingAsync(
                    It.IsAny<string>(), It.IsAny<WotResolutionContext>(), It.IsAny<CancellationToken>()))
                .Returns((string href, WotResolutionContext _, CancellationToken _) =>
                    new ValueTask<WotResolverResult>(documents.TryGetValue(href, out JsonObject? document)
                        ? WotResolverResult.FromBytes(Encoding.UTF8.GetBytes(document.ToJsonString()))
                        : WotResolverResult.NotFound));
            return resolver;
        }

        private static JsonObject Projection(string source)
        {
            return new JsonObject
            {
                ["@type"] = new JsonArray("Thing", "wot:projection"),
                ["title"] = "Origin view",
                ["wot:scenario"] = "urn:scenario:origin",
                ["wot:projects"] = new JsonArray(new JsonObject
                {
                    ["wot:sourceName"] = "source",
                    ["href"] = source,
                    ["type"] = "application/td+json",
                    ["wot:selectAll"] = true
                })
            };
        }

        private static JsonObject Source(string? sourceBase)
        {
            var source = new JsonObject
            {
                ["@context"] = "https://www.w3.org/2022/wot/td/v1.1",
                ["@type"] = new JsonArray("Thing", "uav:object"),
                ["title"] = "Source",
                ["id"] = "urn:source:origin",
                ["securityDefinitions"] = new JsonObject
                {
                    ["none"] = new JsonObject { ["scheme"] = "nosec" }
                },
                ["security"] = "none",
                ["properties"] = new JsonObject
                {
                    ["value"] = new JsonObject
                    {
                        ["type"] = "integer",
                        ["forms"] = new JsonArray(new JsonObject
                        {
                            ["href"] = "value",
                            ["op"] = "readproperty"
                        })
                    }
                }
            };
            if (sourceBase is not null)
            {
                source["base"] = sourceBase;
            }
            return source;
        }
    }
}
